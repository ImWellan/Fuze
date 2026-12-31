// Original Fuze contributions: Copyright © 2026 ImWeLLaN.
// GPL-3.0-or-later. See LICENSE.txt and ATTRIBUTION.txt for section 7 terms.
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FusePlayer.Services;

internal static class WindowsSetupTrust
{
    private static readonly Lazy<byte[]> PublicModulus = new(ReadPublicModulus);
    private static readonly Regex ReleaseVersion = new(@"^(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static byte[] ReadPublicModulus()
    {
        using var resource = typeof(WindowsSetupTrust).Assembly.GetManifestResourceStream("Fuze.Windows.ReleasePublicKey.v1")
            ?? throw new InvalidDataException("Missing Fuze release key.");
        using var reader = new StreamReader(resource);
        byte[] modulus = Convert.FromBase64String(reader.ReadToEnd());
        return modulus.Length == 384 ? modulus : throw new InvalidDataException("Invalid Fuze release key.");
    }

    private static Dictionary<string, JsonElement> ReadFields(JsonElement value, int count)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected update object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (fields.Count >= count || !fields.TryAdd(property.Name, property.Value))
                throw new InvalidDataException("Unexpected or duplicate update field.");
        if (fields.Count != count) throw new InvalidDataException("Incomplete update data.");
        return fields;
    }

    private static JsonElement Field(Dictionary<string, JsonElement> fields, string name, JsonValueKind kind) =>
        fields.TryGetValue(name, out var field) && field.ValueKind == kind
            ? field : throw new InvalidDataException("Missing or invalid update field.");

    internal static WindowsUpdateRelease ReadRelease(JsonElement envelope)
    {
        var wrapper = ReadFields(envelope, 2);
        if (!Field(wrapper, "payload", JsonValueKind.String).TryGetBytesFromBase64(out var payload) ||
            payload is null || payload.Length is 0 or > 4096 ||
            !Field(wrapper, "signature", JsonValueKind.String).TryGetBytesFromBase64(out var signature) ||
            signature is null || signature.Length != 384)
            throw new InvalidDataException("Invalid update signature envelope.");

        using var verifier = RSA.Create();
        verifier.ImportParameters(new RSAParameters { Modulus = PublicModulus.Value, Exponent = [1, 0, 1] });
        if (!verifier.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidDataException("Unauthenticated Fuze update metadata.");

        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 4 });
        var fields = ReadFields(document.RootElement, 8);
        string ReadText(string name) => Field(fields, name, JsonValueKind.String).GetString()!;
        if (ReadText("product") != "Fuze-Windows" || ReadText("channel") != "stable-v1")
            throw new InvalidDataException("Wrong Fuze product or channel.");
        var label = ReadText("version");
        if (label.Length > 17 || !ReleaseVersion.IsMatch(label) || !Version.TryParse(label, out var version) ||
            version.Major > 65534 || version.Minor > 65534 || version.Build > 65534)
            throw new InvalidDataException("Invalid Fuze release version.");

        var filename = $"Fuze-Setup-{label}-win-x64.exe";
        var digest = ReadText("sha256");
        if (ReadText("filename") != filename || digest.Length != 64 || !digest.All(Uri.IsHexDigit) ||
            !Field(fields, "size", JsonValueKind.Number).TryGetInt64(out var size) ||
            size is <= 0 or > WindowsUpdateService.MaxArchiveBytes)
            throw new InvalidDataException("Invalid Fuze installer metadata.");

        if (!Field(fields, "issuedUtc", JsonValueKind.String).TryGetDateTimeOffset(out var issued) ||
            !Field(fields, "expiresUtc", JsonValueKind.String).TryGetDateTimeOffset(out var expires) ||
            issued.Offset != TimeSpan.Zero || expires.Offset != TimeSpan.Zero ||
            issued > DateTimeOffset.UtcNow.AddMinutes(10) || expires <= DateTimeOffset.UtcNow ||
            expires <= issued || expires - issued > TimeSpan.FromDays(90))
            throw new InvalidDataException("Expired or invalid Fuze release metadata.");

        return new WindowsUpdateRelease(new Version(version.Major, version.Minor, version.Build, 0),
            label, new Uri(WindowsUpdateService.FeedBase + filename), filename, size, digest, expires);
    }

    internal static bool Verify(FileStream source, WindowsUpdateRelease release) =>
        !release.IsExpired && source.Length == release.Size &&
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(source), Convert.FromHexString(release.Sha256)) &&
        !release.IsExpired;
}
