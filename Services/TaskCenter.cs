using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MicLauncher.Services;

/// <summary>
/// 「下载游戏」页任务列表里的一行。属性变更统一由 <see cref="TaskCenter"/> 在 UI 线程触发，
/// 因此这里只做赋值，不关心线程。
/// </summary>
public sealed class TaskItem : INotifyPropertyChanged
{
    private string _status = "";
    private string _detail = "";
    private double _progress;
    private bool _isIndeterminate;
    private bool _isRunning = true;
    private bool _isFinished;

    internal TaskItem(string id, string title, bool cancelable, CancellationTokenSource cancellation)
    {
        Id = id;
        Title = title;
        CanCancel = cancelable;
        Cancellation = cancellation;
    }

    public string Id { get; }
    public string Title { get; }
    public bool CanCancel { get; }

    internal CancellationTokenSource Cancellation { get; }

    public string Status
    {
        get => _status;
        internal set => Set(ref _status, value);
    }

    public string Detail
    {
        get => _detail;
        internal set => Set(ref _detail, value);
    }

    public double Progress
    {
        get => _progress;
        internal set => Set(ref _progress, value);
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        internal set => Set(ref _isIndeterminate, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        internal set => Set(ref _isRunning, value);
    }

    public bool IsFinished
    {
        get => _isFinished;
        internal set => Set(ref _isFinished, value);
    }

    // 直接暴露 Visibility，避免为一个布尔到可见性的转换引入 Converter。
    public Visibility CancelVisibility => IsRunning && CanCancel ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CloseVisibility => IsFinished ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressVisibility => IsIndeterminate ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SpinnerVisibility => IsIndeterminate && IsRunning ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CancelVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CloseVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SpinnerVisibility)));
    }
}

/// <summary>
/// 下载 / 安装 / 启动任务的集中管理。
///
/// 与旧实现（全局只有一张任务卡，开新任务会取消旧任务）的关键区别：
/// 任务进入一个可并发的列表，彼此独立，不再互相取消。
/// </summary>
public sealed class TaskCenter
{
    private DispatcherQueue? _dispatcher;

    /// <summary>按开始时间倒序排列的任务，绑定到「下载游戏」页的列表。</summary>
    public ObservableCollection<TaskItem> Items { get; } = new();

    /// <summary>列表内容变化（新增 / 移除 / 完成）时触发，用于控制列表区域的显示与计数。</summary>
    public event EventHandler? Changed;

    public int RunningCount => Items.Count(x => x.IsRunning);

    public TaskProgressHandle Start(string title, bool cancelable, string initialStatus)
    {
        _dispatcher ??= DispatcherQueue.GetForCurrentThread();

        var cancellation = new CancellationTokenSource();
        var item = new TaskItem(Guid.NewGuid().ToString("N"), title, cancelable, cancellation)
        {
            Status = initialStatus
        };

        OnUi(() =>
        {
            Items.Insert(0, item);
            Changed?.Invoke(this, EventArgs.Empty);
        });

        return new TaskProgressHandle(
            cancellation.Token,
            (status, fraction, detail) => OnUi(() => Report(item, status, fraction, detail)),
            (status, detail) => OnUi(() =>
            {
                Complete(item, status, detail);
                Changed?.Invoke(this, EventArgs.Empty);
            }),
            () => OnUi(() => RemoveItem(item)));
    }

    public void Cancel(TaskItem item)
    {
        item.Cancellation.Cancel();
        OnUi(() =>
        {
            item.Status = "正在取消…";
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>移除单条（关闭按钮 / 取消后的 Hide 调用）。</summary>
    public void RemoveItem(TaskItem item)
    {
        OnUi(() =>
        {
            if (!Items.Remove(item)) return;
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    public void ClearFinished()
    {
        OnUi(() =>
        {
            foreach (var item in Items.Where(x => x.IsFinished).ToList()) Items.Remove(item);
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    private static void Report(TaskItem item, string status, double fraction, string detail)
    {
        if (!string.IsNullOrWhiteSpace(status)) item.Status = status;
        if (!string.IsNullOrWhiteSpace(detail)) item.Detail = detail;
        if (fraction >= 0)
        {
            item.IsIndeterminate = false;
            item.Progress = Math.Clamp(fraction, 0, 100);
        }
        else if (item.IsRunning)
        {
            item.IsIndeterminate = true;
        }
    }

    private static void Complete(TaskItem item, string status, string detail)
    {
        item.IsRunning = false;
        item.IsFinished = true;
        item.IsIndeterminate = false;
        item.Progress = 100;
        item.Status = status;
        if (!string.IsNullOrWhiteSpace(detail)) item.Detail = detail;
    }

    private void OnUi(Action action)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }
        if (dispatcher.HasThreadAccess) action();
        else dispatcher.TryEnqueue(() => action());
    }
}
