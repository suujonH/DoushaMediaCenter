using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace DoushaMediaCenter.Docking;

/// <summary>
/// Knows every panel that can be shown in the dock layout, opens/closes them, and fills the title-bar
/// Layout menu (Category › Panel, with a check mark in front of open panels).
/// </summary>
public sealed class LayoutController(IFactory factory, IRootDock root)
{
    private static readonly Geometry CheckGeometry = Geometry.Parse("M1.5,6.5 L4.5,9.5 L10.5,2.5");

    private readonly List<(IDockable Dockable, string Category, string Name)> _panels = [];

    public event Action<IDockable>? PanelClosed;

    /// <param name="name">Menu text; fixed, unlike the dockable title which may show the current file.</param>
    public void Register(IDockable dockable, string category, string name) => _panels.Add((dockable, category, name));

    /// <summary>True while the panel is anywhere in the layout, docked or floating.</summary>
    public bool IsOpen(IDockable dockable) =>
        factory.FindDockable(root, d => d == dockable) != null ||
        (root.Windows?.Any(w => w.Layout != null && factory.FindDockable(w.Layout, d => d == dockable) != null) ?? false);

    public void Toggle(IDockable dockable)
    {
        if (IsOpen(dockable))
        {
            factory.CloseDockable(dockable);
            return;
        }
        var target = MainDockLayout.TargetDock(factory, root);
        factory.AddDockable(target, dockable);
        factory.SetActiveDockable(dockable);
        factory.SetFocusedDockable(target, dockable);
    }

    /// <summary>Wires closing events; call once after the layout is initialised.</summary>
    public void Attach()
    {
        // A panel can disappear by its own close button or with a floating window; report both.
        factory.DockableClosed += (_, e) => ReportClosed(e.Dockable);
        factory.WindowClosed += (_, _) => _panels.ForEach(p => ReportClosed(p.Dockable));
    }

    public void Populate(MenuItem layoutMenu)
    {
        foreach (var group in _panels.GroupBy(p => p.Category))
        {
            var category = new MenuItem { Header = group.Key };
            foreach (var (dockable, _, name) in group)
            {
                var item = new MenuItem { Header = name, Tag = dockable };
                item.Click += (_, _) => Toggle(dockable);
                category.Items.Add(item);
            }
            layoutMenu.Items.Add(category);
        }
        // Refresh check marks whenever any level of the menu opens.
        layoutMenu.SubmenuOpened += (_, _) => RefreshChecks(layoutMenu);
    }

    private void ReportClosed(IDockable? dockable)
    {
        if (dockable != null && _panels.Any(p => p.Dockable == dockable) && !IsOpen(dockable))
            PanelClosed?.Invoke(dockable);
    }

    private void RefreshChecks(MenuItem menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag is IDockable dockable)
                // An empty box keeps the check column when unchecked, so item text stays aligned.
                item.Icon = IsOpen(dockable) ? CreateCheck(item) : new Border { Width = 12, Height = 12 };
            else
                RefreshChecks(item);
        }
    }

    private static Control CreateCheck(MenuItem owner)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = CheckGeometry,
            Width = 12,
            Height = 12,
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        path[!Avalonia.Controls.Shapes.Shape.StrokeProperty] = owner[!TemplatedControl.ForegroundProperty];
        return path;
    }
}
