using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 添加媒体: for 刮削 the search and choice of sources first (<see cref="ScrapeView"/>), then the steps 媒体 › 分组 › 视频 with the
/// files on the left. What is made is worked out by <see cref="AddPlan"/>.
/// </summary>
public sealed class AddMediaWindow : ChromeWindow
{
    private readonly AddPlan _plan;
    private readonly ScrapeView? _scrape;
    private readonly FilePane _files;
    private readonly ItemPane _pane;
    private readonly ItemPictures _pictures;
    private readonly CancellationTokenSource _closed = new();
    private readonly Control _stepsPage;
    private readonly StackPanel _stepBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly WrapPanel _groups = new() { ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(12, 10, 12, 2) };
    private readonly TextBlock _heading = new() { FontSize = 16, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 10, 12, 0) };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _back, _next, _finish;
    private AddStep _step;
    private AddNode? _node, _lastGroup, _lastVideo;
    private int _version;
    private bool _saving, _done;

    internal AddMediaWindow(LibraryService service, string? libraryId, string? parentId, bool scrape, IReadOnlyList<AddFile> files, IReadOnlyList<string> tags, ItemKind? add = null)
    {
        Title = "添加媒体";
        Width = 1320;
        Height = 780;
        MinWidth = 860;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _plan = new AddPlan(service, libraryId ?? service.Store.ListLibraries().FirstOrDefault(l => l.Id != LibraryStore.UnsortedId)?.Id ?? LibraryStore.UnsortedId,
            parentId, scrape, tags.FirstOrDefault() ?? "", add);
        _plan.AddFiles(files);
        _pictures = new ItemPictures(service, _closed.Token);
        _pane = new ItemPane(service, _pictures);
        _files = new FilePane(service, _plan, chooseTarget: libraryId == null);
        _files.Changing += Store;
        _files.Changed += () =>
        {
            SetStatus("");
            ShowSteps();
        };
        _files.Selected += node =>
        {
            if (_step == AddStep.Videos && node != _node)
                Go(AddStep.Videos, node);
        };
        _files.Reading += RefreshWhenRead;
        RefreshWhenRead(files);

        _back = Ui.Button("上一步", GoBack);
        _next = Ui.Button("下一步", GoNext);
        _finish = Ui.Button("完成", () => _ = FinishAsync());
        _stepsPage = new DockPanel
        {
            Children =
            {
                new Border { Padding = new Thickness(12, 8), BorderThickness = new Thickness(0, 0, 0, 1), [!Border.BorderBrushProperty] = Ui.Line, Child = _stepBar }.Top(),
                new DockPanel
                {
                    Margin = new Thickness(16, 10), HorizontalSpacing = 12, Children = { Ui.Row(Ui.Button("取消", Close), _back, _next, _finish).Right(), _status },
                }.Bottom(),
                new Border { Width = 340, BorderThickness = new Thickness(0, 0, 1, 0), [!Border.BorderBrushProperty] = Ui.Line, Child = _files }.Left(),
                new DockPanel { Children = { _heading.Top(), _groups.Top(), _pane } },
            },
        };

        if (scrape)
        {
            _scrape = new ScrapeView(service, tags, "下一步");
            _scrape.Canceled += Close;
            _scrape.Fetched += (sources, series, failures) =>
            {
                Store();
                _plan.SetSources(sources, series);
                Content = _stepsPage;
                _step = _plan.FirstStep;
                ShowSteps();
                SetStatus(string.Join("；", failures), problem: true);
            };
            Content = _scrape;
        }
        else
        {
            Content = _stepsPage;
            _step = _plan.FirstStep;
            ShowSteps();
        }

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                if (Content == _scrape)
                    _scrape!.Accept();
                else if (_next.IsVisible)
                    GoNext();
                else
                    _ = FinishAsync();
            }
            else if (e.Key == Key.Escape && (Content != _scrape || !_scrape!.Back()))
            {
                Close();
            }
        };
        Closing += OnClosing;
        Closed += (_, _) => _closed.Cancel();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_done)
            return;
        Store();
        e.Cancel = _saving || _plan.IsEdited;
        if (e.Cancel && !_saving && await new ConfirmDialog("添加媒体", "放弃填写的内容？", "放弃").ShowDialog<bool>(this))
        {
            _done = true;
            Close();
        }
    }

    /// <summary>Once a file is read, the pictures in it are known, and what it has in 未分类.</summary>
    private async void RefreshWhenRead(IReadOnlyList<AddFile> files)
    {
        foreach (var file in files.Where(f => !f.Recorded.IsCompleted))
        {
            await file.Recorded;
            if (_closed.IsCancellationRequested || _saving || !_plan.Files.Contains(file))
                continue;
            Store();
            _plan.Refresh();
            var same = _node?.File == file && _node.Version == _version;
            if (Content == _stepsPage)
                ShowSteps();
            if (same)
                LoadPane();
        }
    }

    // Steps

    /// <summary>Keeps what was entered for the item shown.</summary>
    private void Store()
    {
        if (_node == null)
            return;
        if (_pane.FieldsChanged)
            _node.SetFields(_pane.Fields);
        if (_pane.ImagesChanged)
            _node.SetImages(_pane.Images, _pane.Extras);
        if (_node == _plan.MediaNode)
            _plan.CarryDecisions();
    }

    private void Go(AddStep step, AddNode? node = null)
    {
        Store();
        SetStatus("");
        _step = step;
        if (step == AddStep.Groups)
            _lastGroup = node ?? _lastGroup;
        else if (step == AddStep.Videos)
            _lastVideo = node ?? _lastVideo;
        ShowSteps();
    }

    private void GoNext()
    {
        if (!_saving && Index + 1 < _plan.Steps.Count)
            Go(_plan.Steps[Index + 1]);
    }

    private void GoBack()
    {
        if (Index > 0)
        {
            Go(_plan.Steps[Index - 1]);
        }
        else if (_scrape != null)
        {
            Store();
            Content = _scrape;
        }
    }

    private int Index => Math.Max(0, _plan.Steps.ToList().IndexOf(_step));

    /// <summary>The page for the step as the plan is now; the form is only loaded again when its item is another or changed.</summary>
    private void ShowSteps()
    {
        if (!_plan.Steps.Contains(_step))
            _step = _plan.Steps.FirstOrDefault(s => s > _step, _plan.Steps[^1]);
        var node = _step switch
        {
            AddStep.Media => _plan.MediaNode,
            AddStep.Groups => _plan.Groups.Contains(_lastGroup!) ? _lastGroup
                : _lastGroup = _plan.Groups.FirstOrDefault(g => _plan.Files.Any(f => f.Kind == ItemKind.Video && f.Season == g.Season)) ?? _plan.Groups[0],
            _ => _plan.Videos.Contains(_lastVideo!) ? _lastVideo : _lastVideo = _plan.Videos.FirstOrDefault(),
        };

        _stepBar.Children.Clear();
        foreach (var step in _plan.Steps)
        {
            if (_stepBar.Children.Count > 0)
                _stepBar.Children.Add(Ui.Gray("›"));
            var button = new Button
            {
                Content = step switch { AddStep.Media => "媒体", AddStep.Groups => "分组", _ => "视频" }, Background = Brushes.Transparent, Padding = new Thickness(10, 4), FontSize = 15,
                FontWeight = step == _step ? FontWeight.SemiBold : FontWeight.Normal, [!ForegroundProperty] = step == _step ? Ui.Accent : ChoiceBox.Gray,
            };
            button.Click += (_, _) => Go(step);
            _stepBar.Children.Add(button);
        }
        ShowGroups();

        if (node != _node || node?.Version != _version)
        {
            _node = node;
            LoadPane();
        }
        ShowOtherConflicts();
        _pane.IsVisible = node != null;
        _heading.Text = node?.File?.Name ?? (node == null ? "" : _step == AddStep.Groups ? LibraryService.SeasonName(node.Season)
            : node.Episode is { } episode ? $"S{node.Season:00}E{episode:00}" : "");
        _heading.IsVisible = _heading.Text.Length > 0 && !_groups.IsVisible;
        _files.Sync(_step == AddStep.Videos ? node : null);

        var last = Index == _plan.Steps.Count - 1;
        _back.IsVisible = Index > 0 || _scrape != null;
        _next.IsVisible = !last;
        _next.Classes.Set("accent", !last);
        _finish.Classes.Set("accent", last);
    }

    private void ShowOtherConflicts()
    {
        var (step, nodes) = (_step, _step switch { AddStep.Groups => _plan.Groups, AddStep.Videos => _plan.Videos.Where(v => v.File != null), _ => [] });
        _pane.SetOthers(nodes.Where(n => n != _node).Select(n => (Node: n, n.Conflicts)).Where(n => n.Conflicts > 0).Select(n => ($"{NameOf(n.Node)} · {n.Conflicts}", (Action)(() =>
        {
            Go(step, n.Node);
            _pane.JumpToConflict();
        }))).ToList());

        string NameOf(AddNode node) => step == AddStep.Groups ? LibraryService.SeasonName(node.Season)
            : _plan.HasEpisodes ? $"S{node.Season:00}E{node.Episode:00}" : node.File!.Name;
    }

    private void ShowGroups()
    {
        _groups.Children.Clear();
        _groups.IsVisible = _step == AddStep.Groups && _plan.Groups.Count > 1;
        if (!_groups.IsVisible)
            return;
        foreach (var group in _plan.Groups)
        {
            var button = new ToggleButton
            {
                Content = LibraryService.SeasonName(group.Season), IsChecked = group == _lastGroup, FontSize = 12, Padding = new Thickness(12, 4), CornerRadius = new CornerRadius(14),
            };
            button.Click += (_, _) => Go(AddStep.Groups, group);
            _groups.Children.Add(button);
        }
    }

    private void LoadPane()
    {
        if (_node is not { } node)
            return;
        _version = node.Version;
        _pane.Load(node.Level, node.Sources, node.Fields,
            () => _pictures.Offer(node.Sources, node.WaitingId, node.File is { Kind: ItemKind.Video } file ? file.Sha256 : null, node.Extras), node.Images, node.Judged, node.Extras,
            node.Level != MetaLevel.Video ? ImageSizes.Poster : node.File?.Kind == ItemKind.Audio ? ImageSizes.Square : _plan.HasEpisodes ? ImageSizes.Episode : ImageSizes.Poster,
            node.ImagesChosen ? null : () => node.Suggest(_pane.Images));
    }

    private void SetStatus(string text, bool problem = false)
    {
        _status.Text = text;
        ToolTip.SetTip(_status, text.Length == 0 ? null : text);
        if (problem)
            _status.Foreground = Ui.Red;
        else
            _status[!TextBlock.ForegroundProperty] = ChoiceBox.Gray;
    }

    // Save

    private async Task FinishAsync()
    {
        if (_saving)
            return;
        Store();
        if (_plan.Problem is { } problem)
        {
            SetStatus(problem, problem: true);
            return;
        }
        if (_plan.WithoutTitle is { } unnamed)
        {
            Go(unnamed.Level switch { MetaLevel.Media => AddStep.Media, MetaLevel.Group => AddStep.Groups, _ => AddStep.Videos }, unnamed);
            SetStatus("请填写名称", problem: true);
            return;
        }
        _saving = true;
        _stepsPage.IsEnabled = false;
        SetStatus("正在保存…");
        var progress = new Progress<string>(text =>
        {
            if (_saving)
                SetStatus(text);
        });
        try
        {
            var result = await Task.Run(() => _plan.SaveAsync(progress, CancellationToken.None));
            foreach (var warning in result.Warnings)
                Log.Warning("Library", warning);
            Log.Info("Library", $"Added {result.Created.Count} item(s) under {result.Root.Name}");
            (_saving, _done) = (false, true);
            Close();
        }
        catch (Exception e)
        {
            Log.Error("Library", e.ToString());
            _saving = false;
            SetStatus("保存失败：" + e.Message, problem: true);
            _stepsPage.IsEnabled = true;
        }
    }
}
