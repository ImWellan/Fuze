using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FusePlayer.Models;

/// <summary>Keep existing numeric session files compatible, without an Int32 ceiling.</summary>
internal sealed class NavigationRetentionDaysJsonConverter : JsonConverter<BigInteger>
{
    public NavigationRetentionDaysJsonConverter() { }

    public override BigInteger Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.Number) throw new JsonException("Expected integer retention days.");
        var text = reader.HasValueSequence ? Encoding.UTF8.GetString(reader.ValueSequence.ToArray())
            : Encoding.UTF8.GetString(reader.ValueSpan);
        if (!BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var days))
            throw new JsonException("Expected integer retention days.");
        return BigInteger.Max(BigInteger.Zero, days);
    }

    public override void Write(Utf8JsonWriter writer, BigInteger value, JsonSerializerOptions options) =>
        writer.WriteRawValue(BigInteger.Max(BigInteger.Zero, value).ToString(CultureInfo.InvariantCulture));
}
