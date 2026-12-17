using Dock.Model.Avalonia;
using Dock.Model.Core;
using DoushaMediaCenter.Docking;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Tests;

public sealed class LayoutTests
{
    private readonly Factory _factory = new();
    private readonly Dictionary<string, IDockable> _panels = new[] { MainDockLayout.PlayerId, MainDockLayout.LibraryId, MainDockLayout.TranscodeId, MainDockLayout.LogId }
        .ToDictionary(id => id, id => MainDockLayout.CreatePanel(id, id, new object()));

    private static LayoutNode Group(params string[] panels) => new() { Id = "Documents", Panels = [.. panels], Active = panels[0] };

    private static LayoutNode Split(params LayoutNode[] children) => new() { Id = "", Orientation = Orientation.Horizontal, Children = [.. children] };

    private LayoutSwitcher Open(LayoutSettings settings, LayoutKind start = LayoutKind.Unsorted)
    {
        var layouts = new LayoutSwitcher(_factory, settings, _panels, start);
        _factory.InitLayout(layouts.Root);
        return layouts;
    }

    private static string Text(LayoutNode? node) => node == null ? "-"
        : node.Children != null ? $"({string.Join(" | ", node.Children.Select(Text))})" : string.Join(",", node.Panels!);

    private static string Shown(LayoutSwitcher layouts) => Text(MainDockLayout.Capture(layouts.Root).Root);

    private IDockable Find(LayoutSwitcher layouts, string id) => _factory.FindDockable(layouts.Root, d => d.Id == id)!;

    [Fact]
    public void The_one_layout_of_before_is_the_start_of_all_three()
    {
        var settings = new LayoutSettings { Root = Split(Group("Library"), Group("Player", "Log")), Floating = ["Transcode"] };
        var layouts = Open(settings);
        Assert.Equal("(Library,Transcode | Player,Log)", Shown(layouts));
        foreach (var kind in Enum.GetValues<LayoutKind>())
        {
            layouts.Switch(kind);
            Assert.Equal("(Library,Transcode | Player,Log)", Shown(layouts));
        }
        layouts.Store();
        Assert.Null(settings.Root);
        Assert.Equal(3, settings.Layouts.Count);

        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        Assert.Equal(3, System.Text.Json.JsonSerializer.Deserialize<LayoutSettings>(json)!.Layouts.Count);
    }

    [Fact]
    public void Each_kind_keeps_its_own_arrangement_of_the_same_panels()
    {
        var layouts = Open(new LayoutSettings
        {
            Layouts =
            {
                [LayoutKind.Unsorted] = new() { Root = Split(Group("Library"), Group("Transcode")) },
                [LayoutKind.Media] = new() { Root = Group("Library", "Log") },
            },
        });
        var library = Find(layouts, "Library");
        layouts.Switch(LayoutKind.Media);
        Assert.Equal("Library,Log", Shown(layouts));
        Assert.Same(library, Find(layouts, "Library"));
        Assert.Same(library, _panels["Library"]);

        _factory.CloseDockable(_panels["Log"]);
        // Never shown before: starts as the one it is reached from.
        layouts.Switch(LayoutKind.Video);
        Assert.Equal("Library", Shown(layouts));
        layouts.Switch(LayoutKind.Unsorted);
        Assert.Equal("(Library | Transcode)", Shown(layouts));
        layouts.Switch(LayoutKind.Media);
        Assert.Equal("Library", Shown(layouts));
    }

    [Fact]
    public void Another_choice_of_the_same_kind_changes_nothing()
    {
        var layouts = Open(new LayoutSettings { Root = Split(Group("Library"), Group("Player")) });
        var top = layouts.Root.VisibleDockables![0];
        layouts.Switch(LayoutKind.Unsorted);
        layouts.Switch(LayoutKind.Video);  // another kind, but arranged the same
        Assert.Same(top, layouts.Root.VisibleDockables![0]);
    }

    [Fact]
    public void A_layout_without_any_panel_can_be_left_and_refilled()
    {
        var layouts = Open(new LayoutSettings { Root = Group("Library") });
        layouts.Switch(LayoutKind.Media);
        _factory.CloseDockable(_panels["Library"]);
        Assert.DoesNotContain("Library", Shown(layouts));
        var menu = new LayoutController(_factory, layouts.Root);
        layouts.Switch(LayoutKind.Video);
        Assert.Equal("Library", Shown(layouts));
        layouts.Switch(LayoutKind.Media);
        Assert.False(menu.IsOpen(_panels["Library"]));
        menu.Toggle(_panels["Library"]);
        Assert.True(menu.IsOpen(_panels["Library"]));
        layouts.Switch(LayoutKind.Video);
        layouts.Switch(LayoutKind.Media);
        Assert.Equal("Library", Shown(layouts));
    }
}
