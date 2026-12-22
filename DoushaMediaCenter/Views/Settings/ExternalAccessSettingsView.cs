using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>外部访问: one row per storage with a cloud button that opens <see cref="ExternalAccessDialog"/>.</summary>
public sealed class ExternalAccessSettingsView : UserControl
{
    private readonly StackPanel _rows = new() { Spacing = 6 };

    public ExternalAccessSettingsView()
    {
        Content = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 4),
            Children =
            {
                new WorkerSection(),
                new Separator(),
                new UsersSection(),
                new Separator(),
                new TextBlock { Text = "存储", FontWeight = Avalonia.Media.FontWeight.SemiBold },
                _rows,
            },
        };
        var storages = App.Current.Storages;
        void OnChanged() => Dispatcher.UIThread.Post(Rebuild);
        // The page is kept while another one is shown: catch up on what changed meanwhile.
        AttachedToVisualTree += (_, _) =>
        {
            storages.Changed += OnChanged;
            Rebuild();
        };
        DetachedFromVisualTree += (_, _) => storages.Changed -= OnChanged;
        Rebuild();
    }

    private void Rebuild()
    {
        _rows.Children.Clear();
        var list = App.Current.Storages.List();
        if (list.Count == 0)
            _rows.Children.Add(new TextBlock { Text = "还没有存储", Opacity = 0.6 });
        foreach (var storage in list)
        {
            var cloud = new Button
            {
                Content = Controls.Icons.Of(Material.Icons.MaterialIconKind.CloudOutline, 18),
                FontSize = 16,
                Padding = new Thickness(10, 2),
                Opacity = storage.AccessMode == AccessMode.None ? 0.35 : 1,
            };
            if (storage.Kind == StorageKind.Local)
            {
                cloud.IsEnabled = false;
                ToolTip.SetTip(cloud, "本地目录只能用于归档");
            }
            else
            {
                var current = storage;
                cloud.Click += async (_, _) =>
                {
                    if (TopLevel.GetTopLevel(this) is Window owner)
                        await new ExternalAccessDialog(current).ShowDialog<bool>(owner);
                };
            }
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            grid.Children.Add(new TextBlock
            {
                Text = storage.Name,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(cloud, 1);
            grid.Children.Add(cloud);
            _rows.Children.Add(grid);
        }
    }
}
