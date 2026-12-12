using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace DoushaMediaCenter.Settings;

/// <summary>
/// DPAPI (current Windows user) protection of secret strings, stored as "dpapi:&lt;base64&gt;". Values without the
/// prefix (e.g. typed in by hand) are treated as plain text and protected on the next write.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Secrets
{
    private const string Prefix = "dpapi:";
    // Must stay unchanged: existing stored values were encrypted with this entropy.
    private static readonly byte[] Entropy = "DoushaMediaCenter.Settings"u8.ToArray();

    public static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain))
            return plain;
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(data);
    }

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(Prefix, StringComparison.Ordinal))
            return stored;
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(stored[Prefix.Length..]), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            // Protected by another user or machine: the secret has to be entered again.
            Logging.Log.Warning("Settings", "A protected setting could not be decrypted and was cleared");
            return null;
        }
    }
}
