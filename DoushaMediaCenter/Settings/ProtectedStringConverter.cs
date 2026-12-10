using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DoushaMediaCenter.Settings;

/// <summary>
/// Stores a secret string DPAPI-protected (current Windows user) as "dpapi:&lt;base64&gt;". Plain values found in the
/// file (e.g. typed in by hand) are read as is and protected on the next save.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProtectedStringConverter : JsonConverter<string>
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = "DoushaMediaCenter.Settings"u8.ToArray();

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        if (string.IsNullOrEmpty(text) || !text.StartsWith(Prefix, StringComparison.Ordinal))
            return text;
        try
        {
            var data = ProtectedData.Unprotect(Convert.FromBase64String(text[Prefix.Length..]), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            // Protected by another user or machine: the secret has to be entered again.
            Logging.Log.Warning("Settings", "A protected setting could not be decrypted and was cleared");
            return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (string.IsNullOrEmpty(value))
        {
            writer.WriteStringValue(value);
            return;
        }
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser);
        writer.WriteStringValue(Prefix + Convert.ToBase64String(data));
    }
}
