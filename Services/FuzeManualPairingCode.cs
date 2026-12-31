using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace FusePlayer.Services;

internal static class FuzeManualPairingCode
{
    internal const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    internal const int SecretBytes = 12;

    internal static string Encode(IPAddress address, ReadOnlySpan<byte> secret)
    {
        Span<byte> payload = stackalloc byte[16];
        if (!address.TryWriteBytes(payload[..4], out var written) || written != 4 || secret.Length != SecretBytes)
            throw new ArgumentException("Invalid local pairing address or grant.");
        secret.CopyTo(payload[4..]);
        try
        {
            Span<char> code = stackalloc char[26];
            int bits = 0, buffer = 0, offset = 0;
            foreach (var value in payload)
            {
                buffer = (buffer << 8) | value;
                bits += 8;
                while (bits >= 5)
                {
                    bits -= 5;
                    code[offset++] = Alphabet[(buffer >> bits) & 31];
                }
                buffer &= (1 << bits) - 1;
            }
            code[offset] = Alphabet[(buffer << (5 - bits)) & 31];
            var raw = new string(code);
            return string.Join("-", Enumerable.Range(0, 6).Select(i => raw.Substring(i * 4, 4)).Append(raw[24..]));
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    internal static byte[] DeriveProofKey(ReadOnlySpan<byte> secret) =>
        HMACSHA256.HashData(secret, "Fuze pairing proof key v1"u8);

    internal static byte[] DeriveAuthorization(ReadOnlySpan<byte> secret) =>
        HMACSHA256.HashData(secret, "Fuze pairing authorization v1"u8);

    internal static string Prove(ReadOnlySpan<byte> key, string nonce, string fingerprint) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("Fuze pairing identity v1:" + nonce + fingerprint)));
}
