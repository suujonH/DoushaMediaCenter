using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;

namespace DoushaMediaCenter.Mcp;

/// <summary>Read-only documents for agents: the shared design document and the resource.db schema.</summary>
[McpServerResourceType]
public sealed class McpResources(McpBackend backend)
{
    public const string ArchitectureUri = "doushamedia://architecture";
    public const string SchemaUri = "doushamedia://schema";

    [McpServerResource(UriTemplate = ArchitectureUri, Name = "architecture", MimeType = "text/markdown")]
    [Description("DoushaMedia 总体设计（ARCHITECTURE.md）。The DoushaMedia design document.")]
    public static string Architecture() => ArchitectureText();

    [McpServerResource(UriTemplate = SchemaUri, Name = "schema", MimeType = "application/sql")]
    [Description("resource.db 结构（来自 sqlite_master）。The resource.db schema, read from sqlite_master.")]
    public string Schema()
    {
        var rows = McpJson.Rows(backend.Database,
            "SELECT sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%' " +
            "ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 WHEN 'view' THEN 2 ELSE 3 END, name");
        return string.Join("\n\n", rows.Select(r => r["sql"]!.GetValue<string>().Trim() + ";")) + "\n";
    }

    /// <summary>ARCHITECTURE.md found in a folder above the executable (a checkout), else the copy built into the app.</summary>
    public static string ArchitectureText()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "ARCHITECTURE.md");
            if (File.Exists(candidate))
                return File.ReadAllText(candidate, Encoding.UTF8);
        }
        using var stream = typeof(McpResources).Assembly.GetManifestResourceStream("DoushaMediaCenter.Mcp.ARCHITECTURE.md");
        if (stream == null)
            return "# ARCHITECTURE.md not available\n";
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
