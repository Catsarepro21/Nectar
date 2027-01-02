using System.Security.Cryptography;
using System.Text;

namespace Nectar.WinUI.Services;

/// <summary>
/// Pure-C# cryptographic signing, replay protection, and URL normalization
/// shared between ClipboardSyncService and unit tests.
/// </summary>
public static class ClipboardSyncProtocol
{
    public const int DefaultListenPort = 52917;
    public const int MaxPayloadBytes = 10 * 1024 * 1024;
    public const long MaxTimestampSkewSeconds = 90;

    // Pair only with a local address or a device on the configured private network.
    public static bool IsPrivatePeer(System.Net.IPAddress address)
    {
        if (System.Net.IPAddress.IsLoopback(address)) return true;
        byte[] ip = address.GetAddressBytes();
        if (ip.Length == 16) return ip[0] == 0xfd && ip[1] == 0x7a && ip[2] == 0x11
            && ip[3] == 0x5c && ip[4] == 0xa1 && ip[5] == 0xe0;
        return ip[0] == 10 || (ip[0] == 172 && ip[1] is >= 16 and <= 31)
            || (ip[0] == 192 && ip[1] == 168) || (ip[0] == 100 && ip[1] is >= 64 and <= 127);
    }

    public static string GenerateSharedSecret()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static string NormalizePeerUrl(string? url)
    {
        string s = (url ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            s = "http://" + s;
        }
        return s;
    }

    public static string ComputePayloadHash(byte[] payload)
    {
        byte[] hash = SHA256.HashData(payload);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeHmacSignature(string secret, string timestampSeconds, byte[] payload)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret);
        byte[] prefix = Encoding.UTF8.GetBytes(timestampSeconds + ".");
        byte[] message = new byte[prefix.Length + payload.Length];
        Buffer.BlockCopy(prefix, 0, message, 0, prefix.Length);
        Buffer.BlockCopy(payload, 0, message, prefix.Length, payload.Length);

        using var hmac = new HMACSHA256(keyBytes);
        return Convert.ToHexString(hmac.ComputeHash(message)).ToLowerInvariant();
    }

    public static bool VerifyHmacSignature(string secret, string? timestampHeader, string? signatureHeader, byte[] payload, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(timestampHeader) || string.IsNullOrWhiteSpace(signatureHeader))
        {
            return false;
        }

        if (!long.TryParse(timestampHeader.Trim(), out long ts))
        {
            return false;
        }

        long nowUnix = nowUtc.ToUnixTimeSeconds();
        if (ts < nowUnix - MaxTimestampSkewSeconds || ts > nowUnix + MaxTimestampSkewSeconds)
        {
            return false;
        }

        string expected = ComputeHmacSignature(secret, timestampHeader.Trim(), payload);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] actualBytes = Encoding.UTF8.GetBytes(signatureHeader.Trim().ToLowerInvariant());
        return expectedBytes.Length == actualBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
