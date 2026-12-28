using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.FirstAdded;

public static class WebhookCredential
{
    public static bool Matches(string? authorization, string? hash)
    {
        if (hash?.Length != 64 || authorization is null || authorization.Length > 256
            || !AuthenticationHeaderValue.TryParse(authorization, out var header)
            || !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is null) return false;
        try
        {
            var credential = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
            const string prefix = "first-added:";
            if (!credential.StartsWith(prefix, StringComparison.Ordinal) || credential.Length != prefix.Length + 64)
                return false;
            return CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(credential[prefix.Length..])), Convert.FromHexString(hash));
        }
        catch (FormatException) { return false; }
    }
}
