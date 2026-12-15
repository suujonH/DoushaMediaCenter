using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>存储: the archive and streaming storages (local folder, NAS, S3).</summary>
public sealed class StorageSettingsView : UserControl
{
    private readonly StorageStore _storages = App.Current.Storages;
    private readonly StackPanel _rows = new() { Spacing = 4 };
    private readonly TextBlock _warning = new() { Foreground = new SolidColorBrush(Color.Parse("#E5484D")), Text = "未设置归档存储，无法添加媒体" };
    private readonly ComboBox _streaming = new() { MinWidth = 220 };
    private readonly TextBlock _streamingTip = new() { FontSize = 12, Opacity = 0.6, Text = "先在 外部访问 中开启", VerticalAlignment = VerticalAlignment.Center };
    private bool _refreshing;

    public StorageSettingsView()
    {
        var add = new Button { Content = "添加", Padding = new Thickness(16, 5), Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += async (_, _) => await AddAsync();
        _streaming.SelectionChanged += (_, _) => OnStreamingChanged();

        var pipeline = App.Current.Pipeline;
        var form = new SettingsForm(() =>
        {
            pipeline.Save();
            App.Current.SettingsChanged();
        });
        form.Panel.Children.Add(add);
        form.Panel.Children.Add(_warning);
        form.Panel.Children.Add(_rows);
        form.Row("默认流媒体", SettingsForm.Horizontal(_streaming, _streamingTip));
        Content = form.Panel;

        Refresh();
        void OnChanged() => Dispatcher.UIThread.Post(Refresh);
        // The page is kept while another one is shown: catch up on what changed meanwhile.
        AttachedToVisualTree += (_, _) =>
        {
            _storages.Changed += OnChanged;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) => _storages.Changed -= OnChanged;
    }

    private Window? Owner => TopLevel.GetTopLevel(this) as Window;

    private async Task AddAsync()
    {
        if (Owner is not { } owner)
            return;
        var record = await new AddStorageWindow().ShowDialog<StorageRecord?>(owner);
        if (record == null)
            return;
        _storages.Add(record);
        App.Current.SettingsChanged();
    }

    private void Refresh()
    {
        var list = _storages.List();
        _warning.IsVisible = list.All(s => !s.IsArchive);

        _rows.Children.Clear();
        foreach (var storage in list)
            _rows.Children.Add(BuildRow(storage));

        _refreshing = true;
        var streamable = list.Where(s => s.CanStream).ToList();
        var items = new List<StreamingChoice> { new(null, "无") };
        items.AddRange(streamable.Select(s => new StreamingChoice(s.Id, s.Name)));
        _streaming.ItemsSource = items;
        var current = list.FirstOrDefault(s => s.IsDefaultStreaming && s.CanStream);
        _streaming.SelectedItem = items.FirstOrDefault(i => i.Id == current?.Id) ?? items[0];
        _streaming.IsEnabled = streamable.Count > 0;
        _streamingTip.IsVisible = streamable.Count == 0;
        _refreshing = false;
    }

    private void OnStreamingChanged()
    {
        if (_refreshing || _streaming.SelectedItem is not StreamingChoice choice)
            return;
        try
        {
            _storages.SetDefaultStreaming(choice.Id);
        }
        catch (InvalidOperationException e)
        {
            Log.Warning("Storage", e.Message);
        }
        App.Current.SettingsChanged();
    }

    private Control BuildRow(StorageRecord storage)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("160,110,*,Auto,Auto,Auto,Auto"), ColumnSpacing = 10, Margin = new Thickness(8, 6) };
        void Place(Control control, int column)
        {
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }
        Place(new TextBlock { Text = storage.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }, 0);
        Place(new TextBlock { Text = storage.KindText, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center }, 1);
        var location = new TextBlock { Text = storage.Location, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(location, storage.Location);
        Place(location, 2);

        var tags = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (storage.IsArchive)
            tags.Children.Add(Tag("归档"));
        if (storage.IsDefaultStreaming && storage.CanStream)
            tags.Children.Add(Tag("默认流媒体"));
        Place(tags, 3);

        if (!storage.IsArchive)
        {
            var setArchive = new Button { Content = "设为归档", Padding = new Thickness(10, 4) };
            setArchive.Click += (_, _) =>
            {
                _storages.SetArchive(storage.Id);
                App.Current.SettingsChanged();
            };
            Place(setArchive, 4);
        }
        var edit = new Button { Content = "编辑", Padding = new Thickness(10, 4) };
        edit.Click += async (_, _) => await EditAsync(storage);
        Place(edit, 5);
        var delete = new Button { Content = "删除", Padding = new Thickness(10, 4) };
        delete.Click += async (_, _) => await DeleteAsync(storage);
        Place(delete, 6);

        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Colors.Gray, 0.1),
            Child = grid,
        };
    }

    private static Control Tag(string text) => new Border
    {
        CornerRadius = new CornerRadius(3),
        Padding = new Thickness(6, 1),
        Background = new SolidColorBrush(Color.Parse("#2D7FF9"), 0.25),
        Child = new TextBlock { Text = text, FontSize = 11 },
    };

    private async Task EditAsync(StorageRecord storage)
    {
        if (Owner is not { } owner)
            return;
        var dialog = new NamePromptDialog("编辑存储", storage.Name);
        if (!await dialog.ShowDialog<bool>(owner) || dialog.NameText == storage.Name)
            return;
        _storages.Rename(storage.Id, dialog.NameText);
        App.Current.SettingsChanged();
    }

    private async Task DeleteAsync(StorageRecord storage)
    {
        if (Owner is not { } owner)
            return;
        bool? empty;
        try
        {
            using var client = StorageClients.Create(storage);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            empty = await client.IsEmptyAsync(timeout.Token);
        }
        catch (Exception)
        {
            empty = null;
        }

        if (empty == false)
        {
            await new ConfirmDialog("无法删除", "目录不为空，请先迁移资源。", "确定").ShowDialog<bool>(owner);
            return;
        }
        var dialog = empty == true
            ? new ConfirmDialog("删除存储", $"删除存储「{storage.Name}」？", "删除")
            : new ConfirmDialog("删除存储", $"无法连接「{storage.Name}」，仍要删除？", "删除");
        if (!await dialog.ShowDialog<bool>(owner))
            return;
        _storages.Delete(storage.Id);
        new FileStore(App.Current.Database).ClearArchiveOf(storage.Id);
        App.Current.SettingsChanged();
    }

    private sealed record StreamingChoice(string? Id, string Name)
    {
        public override string ToString() => Name;
    }
}
