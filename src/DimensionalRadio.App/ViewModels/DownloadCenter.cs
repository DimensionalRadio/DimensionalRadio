using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DimensionalRadio.App.ViewModels;

/// <summary>一个下载任务。多任务并排时各自一条进度条，不用抢同一行文字。</summary>
public sealed partial class DownloadTask : ObservableObject
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _finished;
    private bool _disposed;

    public DownloadTask(string title, bool cancellable = true)
    {
        Title = title;
        Token = _cts.Token;
        CanCancel = cancellable;
    }

    public string Title { get; }

    /// <summary>任务自己的取消令牌，实际下载流程拿它中断网络读取和排队等待。</summary>
    public CancellationToken Token { get; }

    public bool IsFinished
    {
        get
        {
            lock (_gate) return _finished;
        }
    }

    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "准备中…";
    [ObservableProperty] private bool _failed;
    [ObservableProperty] private bool _cancelled;
    [ObservableProperty] private bool _canCancel;

    /// <summary>行尾那一小段文字：平时是百分比，失败写"失败"，主动取消写"已取消"。</summary>
    public string TailText => Cancelled ? "已取消" : Failed ? "失败" : $"{Progress:P0}";

    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(TailText));
    partial void OnFailedChanged(bool value) => OnPropertyChanged(nameof(TailText));
    partial void OnCancelledChanged(bool value) => OnPropertyChanged(nameof(TailText));

    [RelayCommand]
    private void Cancel()
    {
        CancellationTokenSource source;
        lock (_gate)
        {
            if (_finished || !CanCancel) return;
            CanCancel = false;
            Status = "正在取消…";
            source = _cts;
        }

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 任务刚好结束，忽略即可。
        }
    }

    internal bool TryFinish()
    {
        lock (_gate)
        {
            if (_finished) return false;
            _finished = true;
            CanCancel = false;
            return true;
        }
    }

    internal void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _cts.Dispose();
    }
}

/// <summary>
/// 全局下载队列。插件安装、更新、壁纸、主程序更新与场景视频下载都从这里走。
///
/// 进度不塞回卡片：卡片高度是固定的，文字一长就把排版顶变形。
/// 浮窗只留最近几条，完成的任务停三秒再自己撤掉；仍在下载的任务不挤掉，保证取消按钮找得到。
/// </summary>
public sealed partial class DownloadCenter : ObservableObject
{
    private const int MaxVisible = 3;
    private static readonly TimeSpan LingerTime = TimeSpan.FromSeconds(3);

    public ObservableCollection<DownloadTask> Tasks { get; } = [];

    [ObservableProperty] private bool _hasTasks;

    public DownloadTask Begin(string title, bool cancellable = true)
    {
        var task = new DownloadTask(title, cancellable);

        Tasks.Add(task);
        Trim();
        HasTasks = Tasks.Count > 0;

        return task;
    }

    public void Finish(DownloadTask task, string status, bool failed = false, bool cancelled = false)
    {
        if (!task.TryFinish()) return;

        task.Status = status;
        task.Failed = failed;
        task.Cancelled = cancelled;
        if (!failed && !cancelled) task.Progress = 1;

        _ = RemoveAfterLingerAsync(this, task);
    }

    private static async Task RemoveAfterLingerAsync(DownloadCenter center, DownloadTask task)
    {
        await Task.Delay(LingerTime);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        await dispatcher.InvokeAsync(() =>
        {
            center.Tasks.Remove(task);
            center.HasTasks = center.Tasks.Count > 0;
            task.Dispose();
        });
    }

    private void Trim()
    {
        // 只裁已经结束的任务，正在下载/正在取消的都要留在浮窗里给用户点取消。
        while (Tasks.Count > MaxVisible)
        {
            var finished = Tasks.FirstOrDefault(task => task.IsFinished);
            if (finished is null) break;

            Tasks.Remove(finished);
            finished.Dispose();
        }
    }
}
