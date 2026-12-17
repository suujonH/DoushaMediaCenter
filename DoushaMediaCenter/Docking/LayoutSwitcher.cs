using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Model.Avalonia;
using Dock.Model.Controls;
using Dock.Model.Core;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Docking;

/// <summary>Shows the layout of what is chosen in 媒体库; the one left is kept as the user arranged it.</summary>
public sealed class LayoutSwitcher
{
    private readonly Factory _factory;
    private readonly LayoutSettings _settings;
    private readonly IReadOnlyDictionary<string, IDockable> _panels;
    private Window? _window;
    private LayoutKind? _wanted;
    private bool _pressed;
    private int _openMenus;

    public LayoutSwitcher(Factory factory, LayoutSettings settings, IReadOnlyDictionary<string, IDockable> panels, LayoutKind start)
    {
        (_factory, _settings, _panels, Current) = (factory, settings, panels, start);
        if (settings.Root is { } old)
            foreach (var kind in Enum.GetValues<LayoutKind>())
                settings.Layouts.TryAdd(kind, new PanelLayout { Root = old, Floating = settings.Floating ?? [] });
        (settings.Root, settings.Floating) = (null, null);
        Root = MainDockLayout.Create(factory, settings.Layouts.GetValueOrDefault(start), panels);
    }

    public IRootDock Root { get; }

    public LayoutKind Current { get; private set; }

    /// <summary>Records the layout that is shown; the caller saves the settings.</summary>
    public void Store() => _settings.Layouts[Current] = MainDockLayout.Capture(Root);

    public void Switch(LayoutKind kind)
    {
        if (kind == Current)
            return;
        Store();
        Current = kind;
        if (_settings.Layouts.TryGetValue(kind, out var target))
            MainDockLayout.Apply(_factory, Root, target, _panels);
    }

    /// <summary>Follows the pointer in the window, see <see cref="Request"/>.</summary>
    public void Attach(Window window)
    {
        _window = window;
        const RoutingStrategies tunnel = RoutingStrategies.Tunnel;
        window.AddHandler(InputElement.PointerPressedEvent, (_, _) => _pressed = true, tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Released(), tunnel, handledEventsToo: true);
        // The release that ends a drag and drop is not reported.
        window.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            var p = e.GetCurrentPoint(window).Properties;
            if (_pressed && !p.IsLeftButtonPressed && !p.IsRightButtonPressed && !p.IsMiddleButtonPressed)
                Released();
        }, tunnel, handledEventsToo: true);
        MenuBase.IsOpenProperty.Changed.AddClassHandler<ContextMenu>((_, e) =>
        {
            _openMenus += e.NewValue is true ? 1 : -1;
            PostSwitch();
        });
    }

    /// <summary>
    /// Switches as soon as no mouse button is down and no context menu is open: moving the panels under either would end a
    /// drag or close the menu.
    /// </summary>
    public void Request(LayoutKind kind)
    {
        _wanted = kind;
        PostSwitch();
    }

    private void Released()
    {
        _pressed = false;
        PostSwitch();
    }

    // After the event that is going on: the release of a button may still open a menu.
    private void PostSwitch()
    {
        if (_wanted != null)
            Dispatcher.UIThread.Post(SwitchToWanted, DispatcherPriority.Background);
    }

    private void SwitchToWanted()
    {
        if (_wanted is not { } kind || _pressed || _openMenus > 0)
            return;
        _wanted = null;
        var focused = _window?.FocusManager?.GetFocusedElement() as Control;
        Switch(kind);
        // Moving a panel takes the keyboard focus from it.
        _window?.UpdateLayout();
        if (focused is { IsFocused: false } && focused.IsAttachedToVisualTree())
            focused.Focus();
    }
}
