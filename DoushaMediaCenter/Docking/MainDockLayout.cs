using Dock.Model.Avalonia;
using Dock.Model.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace DoushaMediaCenter.Docking;

/// <summary>Builds the default dock layout. New panels are added here as documents or tools.</summary>
public static class MainDockLayout
{
    public const string PlayerId = "Player";
    public const string DocumentsId = "Documents";
    public const string TasksId = "Tasks";
    public const string LogId = "Log";
    public const string MetadataId = "Metadata";

    public static IRootDock Create(Factory factory, object playerContent)
    {
        var player = new Document
        {
            Id = PlayerId,
            Title = "播放器",
            Content = playerContent,
            // Closable: the Layout menu can bring it back.
            CanClose = true,
        };

        var documents = new DocumentDock
        {
            Id = DocumentsId,
            IsCollapsable = false,
            CanCreateDocument = false,
            VisibleDockables = factory.CreateList<IDockable>(player),
            ActiveDockable = player,
        };

        var root = factory.CreateRootDock();
        root.Id = "Root";
        root.IsCollapsable = false;
        root.VisibleDockables = factory.CreateList<IDockable>(documents);
        root.ActiveDockable = documents;
        root.DefaultDockable = documents;
        return root;
    }

    /// <summary>Metadata of the current video; opened from the Layout menu.</summary>
    public static IDockable CreateMetadata(object content) => new Document
    {
        Id = MetadataId,
        Title = "元数据",
        Content = content,
        CanClose = true,
    };

    /// <summary>The log panel; opened from the Layout menu.</summary>
    public static IDockable CreateLog(object content) => new Document
    {
        Id = LogId,
        Title = "Log",
        Content = content,
        CanClose = true,
    };

    /// <summary>The task center panel; not part of the default layout, opened from the Layout menu.</summary>
    public static IDockable CreateTasks(object content) => new Document
    {
        Id = TasksId,
        Title = "任务中心",
        Content = content,
        CanClose = true,
    };
}
