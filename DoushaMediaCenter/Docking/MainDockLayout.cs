using Dock.Model.Avalonia;
using Dock.Model.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Docking;

/// <summary>Builds the dock layout: the default one, or one restored from <see cref="LayoutSettings"/>.</summary>
public static class MainDockLayout
{
    public const string PlayerId = "Player";
    public const string DocumentsId = "Documents";
    public const string TasksId = "Tasks";
    public const string LogId = "Log";
    public const string MetadataId = "Metadata";
    public const string TranscodeId = "Transcode";
    public const string WorkersId = "Workers";
    public const string LibraryId = "Library";
    public const string BitrateId = "Bitrate";

    /// <summary>A closable panel; the Layout menu can bring it back.</summary>
    public static IDockable CreatePanel(string id, string title, object content) => new Document
    {
        Id = id,
        Title = title,
        Content = content,
        CanClose = true,
    };

    /// <summary>Default layout: only the player.</summary>
    public static IRootDock CreateDefault(Factory factory, IDockable player) =>
        CreateRoot(factory, CreateDocuments(factory, DocumentsId, [player], player));

    /// <summary>Rebuilds a saved layout. Returns null if it is unusable, e.g. the main documents area is missing.</summary>
    public static IRootDock? Restore(Factory factory, LayoutSettings saved, IReadOnlyDictionary<string, IDockable> panels)
    {
        if (saved.Root == null)
            return null;
        var used = new HashSet<string>();
        var top = Build(factory, saved.Root, panels, used);
        if (top == null)
            return null;
        var root = CreateRoot(factory, top);
        var floating = saved.Floating.Where(id => panels.ContainsKey(id) && used.Add(id)).ToList();
        if (floating.Count > 0)
        {
            if (factory.FindDockable(root, d => d is IDocumentDock) is not IDock documents)
                return null;
            foreach (var id in floating)
                documents.VisibleDockables!.Add(panels[id]);
        }
        return root;
    }

    /// <summary>Records the current arrangement of <paramref name="root"/>, including floating windows.</summary>
    public static void Capture(IRootDock root, LayoutSettings settings)
    {
        settings.Root = root.VisibleDockables?.Count > 0 ? Capture(root.VisibleDockables[0]) : null;
        settings.Floating = root.Windows?
            .Where(w => w.Layout?.VisibleDockables != null)
            .SelectMany(w => w.Layout!.VisibleDockables!.SelectMany(PanelIds))
            .ToList() ?? [];
    }

    private static LayoutNode? Capture(IDockable dockable) => dockable switch
    {
        IProportionalDock split => new LayoutNode
        {
            Id = split.Id,
            Proportion = Proportion(split),
            Orientation = split.Orientation,
            Children = split.VisibleDockables?.Where(d => d is not IProportionalDockSplitter)
                .Select(Capture).OfType<LayoutNode>().ToList(),
        },
        IDocumentDock group => new LayoutNode
        {
            Id = group.Id,
            Proportion = Proportion(group),
            Panels = group.VisibleDockables?.Select(d => d.Id).ToList() ?? [],
            Active = group.ActiveDockable?.Id,
        },
        _ => null,
    };

    private static IEnumerable<string> PanelIds(IDockable dockable) => dockable is IDock dock
        ? dock.VisibleDockables?.SelectMany(PanelIds) ?? []
        : dockable is IProportionalDockSplitter ? [] : [dockable.Id];

    private static double? Proportion(IDockable d) => double.IsNaN(d.Proportion) ? null : d.Proportion;

    private static IDockable? Build(Factory factory, LayoutNode node, IReadOnlyDictionary<string, IDockable> panels,
        HashSet<string> used)
    {
        IDockable? result;
        if (node.Children != null)
        {
            var children = node.Children.Select(c => Build(factory, c, panels, used)).OfType<IDockable>().ToList();
            if (children.Count == 0)
                return null;
            if (children.Count == 1)
                return children[0];

            var split = factory.CreateProportionalDock();
            split.Id = node.Id ?? "";
            split.Orientation = node.Orientation ?? Orientation.Horizontal;
            var list = factory.CreateList<IDockable>();
            foreach (var child in children)
            {
                if (list.Count > 0)
                    list.Add(factory.CreateProportionalDockSplitter());
                list.Add(child);
            }
            split.VisibleDockables = list;
            split.ActiveDockable = children[0];
            result = split;
        }
        else
        {
            // Unknown or duplicate panel ids (e.g. a panel removed in a newer build) are skipped.
            var items = (node.Panels ?? []).Where(id => panels.ContainsKey(id) && used.Add(id)).Select(id => panels[id]).ToList();
            // Empty groups are dropped, like the layout does when their last panel leaves.
            if (items.Count == 0)
                return null;
            var active = items.FirstOrDefault(d => d.Id == node.Active) ?? items.FirstOrDefault();
            result = CreateDocuments(factory, node.Id ?? "", items, active);
        }
        if (node.Proportion is { } proportion)
            result.Proportion = proportion;
        return result;
    }

    private static IDocumentDock CreateDocuments(IFactory factory, string id, IList<IDockable> items, IDockable? active) =>
        new DocumentDock
        {
            Id = id,
            // Any group disappears once its last panel is closed or dragged away.
            IsCollapsable = true,
            CanCreateDocument = false,
            VisibleDockables = factory.CreateList(items.ToArray()),
            ActiveDockable = active,
        };

    /// <summary>
    /// Where the Layout menu opens a panel: the first panel group in the layout, or a new one when every group has
    /// gone (all panels closed or floating).
    /// </summary>
    public static IDock TargetDock(IFactory factory, IRootDock root)
    {
        if (factory.FindDockable(root, d => d is IDocumentDock) is IDock existing)
            return existing;
        var documents = CreateDocuments(factory, DocumentsId, [], null);
        factory.AddDockable(root, documents);
        root.ActiveDockable = documents;
        root.DefaultDockable = documents;
        return documents;
    }

    private static IRootDock CreateRoot(Factory factory, IDockable top)
    {
        var root = factory.CreateRootDock();
        root.Id = "Root";
        root.IsCollapsable = false;
        root.VisibleDockables = factory.CreateList(top);
        root.ActiveDockable = top;
        root.DefaultDockable = top;
        return root;
    }
}
