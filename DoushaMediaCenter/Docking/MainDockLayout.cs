using Dock.Controls.DeferredContentControl;
using Dock.Model.Avalonia;
using Dock.Model.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Docking;

/// <summary>Builds the dock layout: the default one, or one restored from <see cref="LayoutSettings"/>, and changes one into another.</summary>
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
    public static IDockable CreatePanel(string id, string title, object content) => new PanelDocument
    {
        Id = id,
        Title = title,
        Content = content,
        CanClose = true,
    };

    // Dock fills new panels and groups a few frames later, which flickers when the layout changes: these are filled at once.
    private sealed class PanelDocument : Document, IDeferredContentPresentation
    {
        public bool DeferContentPresentation => false;
    }

    private sealed class PanelGroup : DocumentDock, IDeferredContentPresentation
    {
        public bool DeferContentPresentation => false;
    }

    private sealed class PanelSplit : ProportionalDock, IDeferredContentPresentation
    {
        public bool DeferContentPresentation => false;
    }

    /// <summary>The saved layout, else the default one: only the player.</summary>
    public static IRootDock Create(Factory factory, PanelLayout? saved, IReadOnlyDictionary<string, IDockable> panels)
    {
        var top = saved == null ? null : Build(factory, saved, panels, floating: [], docked: panels.Keys.ToHashSet());
        return CreateRoot(factory, top ?? CreateDocuments(factory, DocumentsId, [panels[PlayerId]], panels[PlayerId]));
    }

    /// <summary>Records the current arrangement of <paramref name="root"/>, including floating windows.</summary>
    public static PanelLayout Capture(IRootDock root) => new()
    {
        Root = root.VisibleDockables?.Count > 0 ? Capture(root.VisibleDockables[0]) : null,
        Floating = root.Windows?
            .Where(w => w.Layout?.VisibleDockables != null)
            .SelectMany(w => w.Layout!.VisibleDockables!.SelectMany(PanelIds))
            .ToList() ?? [],
    };

    /// <summary>
    /// Arranges the docked panels of <paramref name="root"/> like <paramref name="target"/>; the panels themselves stay the same
    /// and those in floating windows are left there. Returns false when they already were arranged like that.
    /// </summary>
    public static bool Apply(Factory factory, IRootDock root, PanelLayout target, IReadOnlyDictionary<string, IDockable> panels)
    {
        var now = Capture(root);
        var docked = root.VisibleDockables?.SelectMany(PanelIds).ToHashSet() ?? [];
        var top = Build(factory, target, panels, now.Floating, docked);
        if (Same(top == null ? null : Capture(top), now.Root))
            return false;

        // The old groups let go of the panels first: a control can only be in one place.
        foreach (var old in root.VisibleDockables?.ToList() ?? [])
            Empty(old);
        root.VisibleDockables = top == null ? factory.CreateList<IDockable>() : factory.CreateList(top);
        root.ActiveDockable = top;
        root.DefaultDockable = top;
        if (top != null)
            factory.InitDockable(top, root);
        return true;
    }

    private static void Empty(IDockable dockable)
    {
        if (dockable is not IDock dock)
            return;
        foreach (var child in dock.VisibleDockables?.ToList() ?? [])
            Empty(child);
        dock.ActiveDockable = null;
        dock.VisibleDockables?.Clear();
    }

    private static bool Same(LayoutNode? a, LayoutNode? b)
    {
        if (a == null || b == null)
            return a == b;
        // Laying out changes the last digits of a proportion.
        return a.Orientation == b.Orientation && a.Active == b.Active
            && (a.Proportion == b.Proportion || a.Proportion is { } x && b.Proportion is { } y && Math.Abs(x - y) < 0.001)
            && (a.Panels ?? []).SequenceEqual(b.Panels ?? [])
            && (a.Children ?? []).Count == (b.Children ?? []).Count
            && (a.Children ?? []).Zip(b.Children ?? []).All(p => Same(p.First, p.Second));
    }

    /// <summary>
    /// Builds the saved layout. Panels in <paramref name="floating"/> windows now are left out; one that floated when it was
    /// saved and is <paramref name="docked"/> now joins the first group, so it does not get lost. Null when nothing is left.
    /// </summary>
    private static IDockable? Build(Factory factory, PanelLayout saved, IReadOnlyDictionary<string, IDockable> panels,
        IReadOnlyCollection<string> floating, IReadOnlySet<string> docked)
    {
        var used = floating.ToHashSet();
        var top = saved.Root == null ? null : Build(factory, saved.Root, panels, used);
        var joining = saved.Floating.Where(id => panels.ContainsKey(id) && docked.Contains(id) && used.Add(id)).Select(id => panels[id]).ToList();
        if (joining.Count == 0)
            return top;
        if (top == null)
            return CreateDocuments(factory, DocumentsId, joining, joining[0]);
        var group = FirstGroup(top)!;
        foreach (var panel in joining)
            group.VisibleDockables!.Add(panel);
        return top;
    }

    private static IDocumentDock? FirstGroup(IDockable dockable) =>
        dockable as IDocumentDock ?? (dockable as IDock)?.VisibleDockables?.Select(FirstGroup).FirstOrDefault(g => g != null);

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

            var split = new PanelSplit();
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
        new PanelGroup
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
