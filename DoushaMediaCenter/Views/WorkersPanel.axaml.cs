using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>Workers that joined: online state, slots, host, current jobs and last contact.</summary>
public partial class WorkersPanel : UserControl
{
    /// <summary>Heartbeats come every 15 s; a worker silent for longer than this counts as offline.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(45);

    private readonly TranscodeService _service;
    private readonly WorkerStore _workers;

    public WorkersPanel() : this(App.Current.Transcode)
    {
    }

    public WorkersPanel(TranscodeService service) : this(service, App.Current.Workers)
    {
    }

    public WorkersPanel(TranscodeService service, WorkerStore workers)
    {
        InitializeComponent();
        _service = service;
        _workers = workers;
        service.Store.Changed += () => Dispatcher.UIThread.Post(Reload);
        workers.Changed += () => Dispatcher.UIThread.Post(Reload);
        new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => Reload()).Start();
        App.Current.DispatchStatusChanged += () => Dispatcher.UIThread.Post(Reload);

        JoinButton.Click += (_, _) => (TopLevel.GetTopLevel(this) as MainWindow)?.ShowSettings("分发 Worker");
        RemoveItem.Click += (_, _) =>
        {
            if (Workers.SelectedItem is WorkerRow row)
                workers.DeleteWorker(row.Id);
        };
        Reload();
    }

    private void Reload()
    {
        try
        {
            var jobs = _service.Store.List().Where(j => j.State == JobState.Running && j.WorkerId != null)
                .ToLookup(j => j.WorkerId!);
            var selected = (Workers.SelectedItem as WorkerRow)?.Id;
            var rows = _workers.ListWorkers().Select(w => new WorkerRow(w, jobs[w.Id].ToList())).ToList();
            Workers.ItemsSource = rows;
            Workers.SelectedItem = rows.FirstOrDefault(r => r.Id == selected);
            EmptyText.IsVisible = rows.Count == 0;
            Status.Text = $"{rows.Count(r => r.Online)} 在线 / {rows.Count} 台 · 分发服务{App.Current.DispatchStatus}";
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Status.Text = "读取失败：" + e.Message;
        }
    }
}

public sealed class WorkerRow(WorkerRecord worker, IReadOnlyList<TranscodeJobRecord> jobs)
{
    private static readonly IBrush OnlineBrush = new SolidColorBrush(Color.Parse("#30A46C"));
    private static readonly IBrush OfflineBrush = new SolidColorBrush(Color.Parse("#8A8A8A"));

    public string Id => worker.Id;
    public string Name => worker.Name;
    public bool Online => DateTimeOffset.UtcNow - worker.LastSeen < WorkersPanel.OnlineWindow;
    public IBrush DotBrush => Online ? OnlineBrush : OfflineBrush;

    public string StatusText => Online
        ? $"在线 · {jobs.Count}/{Math.Max(worker.Slots, jobs.Count)} 槽位"
        : $"离线 · 最后联系 {Ago(worker.LastSeen)}";

    public string Detail => string.Join(" · ", new[] { HostText(worker.Host), worker.Version is { } v ? "v" + v : null }
        .Where(s => !string.IsNullOrEmpty(s)));

    public string Jobs => string.Join("\n", jobs.Select(j =>
        $"▶ {j.FileName}" + (j.Phase is { } phase ? $" · {phase} {j.Progress ?? 0:0.#}%" : "")));

    private static string Ago(DateTimeOffset time)
    {
        var span = DateTimeOffset.UtcNow - time;
        return span.TotalMinutes < 1 ? $"{span.TotalSeconds:0} 秒前"
            : span.TotalHours < 1 ? $"{span.TotalMinutes:0} 分钟前"
            : span.TotalDays < 1 ? $"{span.TotalHours:0} 小时前"
            : time.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    /// <summary>"hostname · os · cpu (cores) · memory · gpu" from the host JSON the worker reports.</summary>
    private static string? HostText(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            string? Get(string name) => root.TryGetProperty(name, out var value) ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            } : null;
            var memory = root.TryGetProperty("memory", out var m) && m.TryGetInt64(out var bytes) && bytes > 0
                ? Library.Size.Format(bytes) : Get("memory");
            var cpu = Get("cpu") is { } c ? c + (Get("cores") is { } cores ? $" ({cores} 核)" : "") : null;
            return string.Join(" · ", new[] { Get("hostname"), Get("os"), cpu, memory, Get("gpu") }.Where(s => !string.IsNullOrEmpty(s)));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
