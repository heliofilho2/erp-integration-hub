using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ErpHub;

/// <summary>HMAC-SHA256 over "timestamp.body". The timestamp is signed too, so an old request cannot be sent again later.</summary>
public static class WebhookSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static string Sign(string secret, long timestamp, ReadOnlySpan<byte> body) =>
        Convert.ToHexStringLower(Compute(secret, timestamp, body));

    public static bool IsValid(string secret, string? timestamp, string? signature, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var sentAt)) return false;
        if (Math.Abs((decimal)now.ToUnixTimeSeconds() - sentAt) > (decimal)Tolerance.TotalSeconds) return false;
        if (signature is not { Length: 64 } || !signature.All(char.IsAsciiHexDigit)) return false;
        return CryptographicOperations.FixedTimeEquals(Compute(secret, sentAt, body), Convert.FromHexString(signature));
    }

    private static byte[] Compute(string secret, long timestamp, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.ASCII.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + "."));
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }
}
