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
        if (factory.FindDockable(root, d => d.Id == DocumentsId) is not IDock documents)
            return null;

        foreach (var id in saved.Floating)
        {
            if (panels.TryGetValue(id, out var panel) && used.Add(id))
                documents.VisibleDockables!.Add(panel);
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
            if (children.Count == 1 && node.Id != DocumentsId)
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
            // The main documents area always exists, even empty; other empty groups are dropped.
            if (items.Count == 0 && node.Id != DocumentsId)
                return null;
            var active = items.FirstOrDefault(d => d.Id == node.Active) ?? items.FirstOrDefault();
            result = CreateDocuments(factory, node.Id ?? "", items, active);
        }
        if (node.Proportion is { } proportion)
            result.Proportion = proportion;
        return result;
    }

    private static IDocumentDock CreateDocuments(Factory factory, string id, IList<IDockable> items, IDockable? active) =>
        new DocumentDock
        {
            Id = id,
            // The main area stays even when empty, so the Layout menu always has somewhere to open panels.
            IsCollapsable = id != DocumentsId,
            CanCreateDocument = false,
            VisibleDockables = factory.CreateList(items.ToArray()),
            ActiveDockable = active,
        };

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
