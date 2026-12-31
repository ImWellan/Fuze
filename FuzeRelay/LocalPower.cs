using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FusePlayer.Services;
using Microsoft.Data.Sqlite;

/// <summary>Local, owner-only lifecycle control. No shell, arguments or paths from the network.</summary>
internal static class LocalPower
{
    private static readonly string DataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fuze");
    private static readonly string ApplicationPath = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "Fuze.exe"));
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly Dictionary<string, long> Nonces = new(StringComparer.Ordinal);
    private static long _lastChange = long.MinValue / 2;

    internal static bool TryEnter() => Gate.Wait(0);
    internal static void Exit() => Gate.Release();

    internal static byte[]? Handle(byte[] envelope, CancellationToken cancellation)
    {
        if (envelope.Length is < 285 or > 2048) return null;
        byte[]? key = null;
        var clear = new byte[envelope.Length - 284];
        try
        {
            using var certificate = ReadCertificate();
            using var rsa = certificate?.GetRSAPrivateKey();
            if (rsa is null || rsa.KeySize != 2048) return null;
            key = rsa.Decrypt(envelope.AsSpan(0, 256).ToArray(), RSAEncryptionPadding.OaepSHA256);
            if (key.Length != 32) return null;
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(envelope.AsSpan(256, 12), envelope.AsSpan(268, clear.Length),
                envelope.AsSpan(268 + clear.Length, 16), clear, [0]);
            using var json = JsonDocument.Parse(clear);
            var request = json.RootElement;
            if (request.GetProperty("path").GetString() != "/api/v1/app/power") return null;
            var stamp = request.GetProperty("t").GetInt64();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (stamp < now - 12_000 || stamp > now + 12_000) return null;
            foreach (var entry in Nonces.Where(entry => entry.Value < now).ToArray()) Nonces.Remove(entry.Key);
            if (Nonces.Count >= 128 ||
                !Nonces.TryAdd(Convert.ToHexString(SHA256.HashData(envelope.AsSpan(0, 268))), stamp + 12_001))
                return null;

            var bearer = request.GetProperty("bearer").GetString();
            var method = request.GetProperty("method").GetString();
            if (method is not ("GET" or "POST") || bearer is not { Length: 64 } ||
                bearer.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F'))) return null;
            if (ReadConfiguration() is not { } database) return Seal(aes, 503);
            if (!OwnerAuthorized(database, bearer)) return Seal(aes, 403);
            cancellation.ThrowIfCancellationRequested();

            using var running = FindFuze();
            var instance = running?.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (method == "GET") return Seal(aes, 200, new { running = running is not null, instance });
            var body = request.GetProperty("body");
            var enabled = body.GetProperty("enabled").GetBoolean();
            if (enabled == (running is not null)) return Seal(aes, 200, new { accepted = true });
            if (Environment.TickCount64 - _lastChange < 3000) return Seal(aes, 409);
            if (enabled)
            {
                using var started = Process.Start(new ProcessStartInfo(ApplicationPath)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(ApplicationPath)!
                });
                if (started is null) return Seal(aes, 503);
            }
            else if (body.GetProperty("instance").GetString() != instance || !running!.CloseMainWindow())
                return Seal(aes, 409);
            _lastChange = Environment.TickCount64;
            return Seal(aes, 200, new { accepted = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or CryptographicException or JsonException or InvalidOperationException or KeyNotFoundException
            or FormatException or SqliteException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private static X509Certificate2? ReadCertificate()
    {
        if (!File.Exists(ApplicationPath)) return null;
        var file = new FileInfo(Path.Combine(DataRoot, "mobile-lan-tls.dat"));
        if (!file.Exists || file.Length is <= 0 or > 24_000) return null;
        var decoded = ProtectedData.Unprotect(File.ReadAllBytes(file.FullName),
            "Fuze.Mobile.Lan.Tls.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        try { return X509CertificateLoader.LoadPkcs12(decoded, null, X509KeyStorageFlags.EphemeralKeySet); }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }

    private static string? ReadConfiguration()
    {
        var file = new FileInfo(Path.Combine(DataRoot, "mobile-power.json"));
        if (!file.Exists || file.Length is <= 0 or > 24_000 ||
            File.Exists(DataRoot + ".storage-migration.pending.json")) return null;
        using var json = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
        var config = json.RootElement;
        if (!string.Equals(config.GetProperty("executable").GetString(), ApplicationPath, StringComparison.OrdinalIgnoreCase) ||
            config.GetProperty("storageStamp").GetInt64() != File.GetLastWriteTimeUtc(Path.Combine(DataRoot, "storage-location.json")).Ticks ||
            config.GetProperty("portableStamp").GetInt64() != File.GetLastWriteTimeUtc(
                Path.Combine(Path.GetDirectoryName(ApplicationPath)!, "fuse-portable.json")).Ticks)
            return null;
        var database = config.GetProperty("database").GetString();
        var access = config.GetProperty("access").GetString();
        if (database is null || access is null || !Path.IsPathFullyQualified(database) || !Path.IsPathFullyQualified(access) ||
            !File.Exists(database) || File.Exists(database + ".migration-pending") ||
            !File.Exists(access) || File.ReadAllText(access).Trim() != "on")
            return null;
        return database;
    }

    private static bool OwnerAuthorized(string database, string bearer)
    {
        var raw = Convert.FromHexString(bearer);
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $$"""
                SELECT 1 FROM fuze_device_sessions s JOIN fuze_accounts a ON a.id=s.account_id
                WHERE s.token_hash=$hash AND s.revoked_utc IS NULL AND {{PairedDeviceLifetime.ActiveSql}}
                  AND s.expires_utc-s.created_utc=$lifetime AND a.is_owner=1 AND a.role=1 AND a.enabled=1;
                """;
            command.Parameters.AddWithValue("$hash", SHA256.HashData(raw));
            command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            command.Parameters.AddWithValue("$lifetime", PairedDeviceLifetime.LegacyTicks);
            command.Parameters.AddWithValue("$permanent", PairedDeviceLifetime.PermanentPrefix);
            return command.ExecuteScalar() is not null;
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static Process? FindFuze()
    {
        using var self = Process.GetCurrentProcess();
        Process? selected = null;
        var candidates = Process.GetProcessesByName("Fuze");
        var completed = false;
        try
        {
            foreach (var candidate in candidates)
            {
                if (candidate.HasExited || candidate.SessionId != self.SessionId) continue;
                if (!string.Equals(candidate.MainModule?.FileName, ApplicationPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (selected is not null) throw new InvalidOperationException();
                selected = candidate;
            }
            completed = true;
            return selected;
        }
        finally
        {
            foreach (var candidate in candidates)
                if (!completed || !ReferenceEquals(candidate, selected)) candidate.Dispose();
        }
    }

    private static byte[] Seal(AesGcm aes, ushort status, object? body = null)
    {
        var payload = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body);
        var plain = new byte[2 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plain, status);
        payload.CopyTo(plain, 2);
        var result = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(12, plain.Length), result.AsSpan(12 + plain.Length), [1]);
        return result;
    }
}
