using System.Text.Json.Serialization;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Mcp;

/// <summary>The MCP server for AI agents, stored in mcp.json next to the executable. Listens on 127.0.0.1 only.</summary>
public sealed class McpSettings
{
    public const string FileName = "mcp.json";

    public const int DefaultPort = 8781;

    public bool Enabled { get; set; } = true;

    public int Port { get; set; } = DefaultPort;

    /// <summary>Optional bearer token clients must send; empty = no token (still localhost only).</summary>
    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? Token { get; set; }
}
