using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Dock.Avalonia.Controls;

namespace DoushaMediaCenter.Controls;

/// <summary>
/// A floating dock window drawn like <see cref="ChromeWindow"/>: our own title bar and caption buttons instead of the
/// system frame (template in Themes/ChromeWindow.axaml). Moving it by the title bar still docks it back.
/// </summary>
public class ChromeHostWindow : HostWindow
{
    private Button? _minimizeButton;
    private Button? _maximizeButton;
    private Button? _closeButton;

    protected override Type StyleKeyOverride => typeof(ChromeHostWindow);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (_minimizeButton != null) _minimizeButton.Click -= OnMinimize;
        if (_maximizeButton != null) _maximizeButton.Click -= OnMaximize;
        if (_closeButton != null) _closeButton.Click -= OnClose;
        _minimizeButton = e.NameScope.Find<Button>("PART_MinimizeButton");
        _maximizeButton = e.NameScope.Find<Button>("PART_MaximizeButton");
        _closeButton = e.NameScope.Find<Button>("PART_CloseButton");
        if (_minimizeButton != null) _minimizeButton.Click += OnMinimize;
        if (_maximizeButton != null) _maximizeButton.Click += OnMaximize;
        if (_closeButton != null) _closeButton.Click += OnClose;
        PseudoClasses.Set(":maximized", WindowState == WindowState.Maximized);
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
            PseudoClasses.Set(":maximized", WindowState == WindowState.Maximized);
    }

    private void OnMinimize(object? sender, EventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object? sender, EventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object? sender, EventArgs e) => Close();
}
