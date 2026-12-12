using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DoushaMediaCenter.Settings;

/// <summary>
/// Stores a secret string DPAPI-protected (current Windows user) as "dpapi:&lt;base64&gt;" via <see cref="Secrets"/>.
/// Plain values found in the file (e.g. typed in by hand) are read as is and protected on the next save.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProtectedStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => Secrets.Unprotect(reader.GetString());

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(Secrets.Protect(value));
}
