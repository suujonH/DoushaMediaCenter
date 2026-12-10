using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace DoushaMediaCenter.Controls;

/// <summary>
/// Window with a self-drawn title bar and caption buttons (template in Themes/ChromeWindow.axaml).
/// Base class for every app window; put menus or tools in <see cref="TitleBarContent"/>.
/// </summary>
public class ChromeWindow : Window
{
    public static readonly StyledProperty<object?> TitleBarContentProperty =
        AvaloniaProperty.Register<ChromeWindow, object?>(nameof(TitleBarContent));

    public static readonly StyledProperty<IImage?> TitleBarIconProperty =
        AvaloniaProperty.Register<ChromeWindow, IImage?>(nameof(TitleBarIcon));

    private Button? _minimizeButton;
    private Button? _maximizeButton;
    private Button? _closeButton;

    protected override Type StyleKeyOverride => typeof(ChromeWindow);

    public object? TitleBarContent
    {
        get => GetValue(TitleBarContentProperty);
        set => SetValue(TitleBarContentProperty, value);
    }

    /// <summary>Icon drawn at the left of the title bar; also used for the taskbar when <see cref="Window.Icon"/> is unset.</summary>
    public IImage? TitleBarIcon
    {
        get => GetValue(TitleBarIconProperty);
        set => SetValue(TitleBarIconProperty, value);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        if (Icon == null && TitleBarIcon is { } image)
            Icon = new WindowIcon(Rasterize(image, 64));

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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
            PseudoClasses.Set(":maximized", WindowState == WindowState.Maximized);
    }

    private static Bitmap Rasterize(IImage image, int size)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size));
        using (var context = bitmap.CreateDrawingContext())
            image.Draw(context, new Rect(image.Size), new Rect(0, 0, size, size));
        return bitmap;
    }

    private void OnMinimize(object? sender, EventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object? sender, EventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object? sender, EventArgs e) => Close();
}
