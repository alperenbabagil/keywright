using System.Security.Cryptography;
using System.Text;

namespace Keywright.Core;

public static class BearerToken
{
    /// 32 random bytes as URL-safe base64 without padding.
    public static string Generate() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// Constant-time check of an Authorization header against the token.
    public static bool Matches(string? header, string token)
    {
        if (header == null || token.Length == 0) return false;
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var given = Encoding.UTF8.GetBytes(header[prefix.Length..].Trim());
        var want = Encoding.UTF8.GetBytes(token);
        return CryptographicOperations.FixedTimeEquals(given, want);
    }
}
