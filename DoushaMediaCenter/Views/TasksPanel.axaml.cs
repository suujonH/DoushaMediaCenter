using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Views;

/// <summary>Lists the rows of a <see cref="TaskBoard"/>, one per media: progress, live message, start/end times, and its stages.</summary>
public partial class TasksPanel : UserControl
{
    public static readonly IValueConverter StateText = new FuncValueConverter<TaskState, string>(state => state switch
    {
        TaskState.Queued => "排队中",
        TaskState.Running => "进行中",
        TaskState.Completed => "已完成",
        TaskState.Failed => "失败",
        TaskState.Canceled => "已取消",
        TaskState.Skipped => "已跳过",
        _ => state.ToString(),
    });

    public static readonly IValueConverter KindText = new FuncValueConverter<TaskKind, string>(kind => kind switch
    {
        TaskKind.Metadata => "元数据",
        TaskKind.Hash => "SHA-256",
        TaskKind.Probe => "流信息",
        TaskKind.Analyze => "分析",
        TaskKind.Extract => "提取",
        TaskKind.Save => "保存",
        TaskKind.Upload => "上传",
        TaskKind.Scrape => "刮削",
        TaskKind.Download => "下载",
        TaskKind.Transcode => "转码",
        TaskKind.Encode => "编码",
        _ => kind.ToString(),
    });

    public static readonly IValueConverter IsRunning = new FuncValueConverter<TaskState, bool>(state => state == TaskState.Running);

    public static readonly IValueConverter DurationText = new FuncValueConverter<TimeSpan?, string>(d =>
        d is { } span ? $"用时 {FormatDuration(span)}" : "");

    /// <summary>Values: CreatedAt, StartedAt, EndedAt.</summary>
    public static readonly IMultiValueConverter TimeText = new FuncMultiValueConverter<object?, string>(values =>
    {
        var times = values.Select(v => v as DateTimeOffset?).ToArray();
        if (times.Length < 3 || times[0] is not { } created)
            return "";
        var text = $"创建 {created:HH:mm:ss}";
        if (times[1] is { } started)
            text += $" · 开始 {started:HH:mm:ss}";
        if (times[2] is { } ended)
            text += $" · 结束 {ended:HH:mm:ss}";
        return text;
    });

    private static string FormatDuration(TimeSpan d) =>
        d.TotalSeconds < 60 ? $"{d.TotalSeconds:0.0} 秒" : d.TotalHours < 1 ? $"{d:mm\\:ss}" : $"{(int)d.TotalHours}:{d:mm\\:ss}";

    public TasksPanel() : this(new TaskCenter())
    {
    }

    public TasksPanel(TaskCenter center)
    {
        InitializeComponent();
        DataContext = center.Board;
        CancelCommand = new RelayCommand(p =>
        {
            (p as TaskRow)?.Cancel();
            (p as TrackedTask)?.Cancel();
        });
        ClearButton.Click += (_, _) => center.ClearFinished();
        center.Board.Rows.CollectionChanged += (_, _) => UpdateEmpty(center);
        UpdateEmpty(center);
    }

    public ICommand CancelCommand { get; }

    private void UpdateEmpty(TaskCenter center) => EmptyText.IsVisible = center.Board.Rows.Count == 0;

    private sealed class RelayCommand(Action<object?> execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => execute(parameter);
    }
}
