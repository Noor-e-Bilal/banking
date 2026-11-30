using System.Security.Cryptography;
using System.Text;

namespace Banking.Infrastructure.Security;

/// <summary>
/// HMAC-SHA256 signing/verification for rail webhook callbacks.
/// The rail signs the raw JSON request body with the shared <c>RailWebhookSecret</c>
/// and sends the lowercase hex digest in the <c>X-Rail-Signature</c> header
/// (an optional <c>sha256=</c> prefix is tolerated).
/// </summary>
public static class RailWebhookSignature
{
    public const string HeaderName = "X-Rail-Signature";

    private const string Prefix = "sha256=";

    public static string Compute(string rawBody, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody))).ToLowerInvariant();
    }

    public static bool Verify(string rawBody, string? providedSignature, string? secret)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(providedSignature))
            return false;

        var provided = providedSignature.Trim();
        if (provided.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            provided = provided[Prefix.Length..];

        var expected = Compute(rawBody, secret);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(provided.ToLowerInvariant()));
    }
}
