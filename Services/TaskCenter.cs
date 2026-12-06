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
    private string _errorMessage = "";
    private double _progress;
    private bool _isIndeterminate;
    private bool _isRunning = true;
    private bool _isFinished;
    private bool _isFailed;
    private Func<Task>? _retry;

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

    public bool IsFailed
    {
        get => _isFailed;
        internal set => Set(ref _isFailed, value);
    }

    /// <summary>失败原因，显示在任务列表里。</summary>
    public string ErrorMessage
    {
        get => _errorMessage;
        internal set => Set(ref _errorMessage, value);
    }

    /// <summary>失败后的「继续」动作；为 null 表示该任务不可续。</summary>
    internal Func<Task>? Retry
    {
        get => _retry;
        set => Set(ref _retry, value);
    }

    // 直接暴露 Visibility，避免为一个布尔到可见性的转换引入 Converter。
    public Visibility CancelVisibility => IsRunning && CanCancel ? Visibility.Visible : Visibility.Collapsed;
    // × 始终可见：运行中点它就是"取消"（调用方会走取消清理，例如回退未完成的资源改动）。
    public Visibility CloseVisibility => Visibility.Visible;
    public Visibility ProgressVisibility => IsIndeterminate ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SpinnerVisibility => IsIndeterminate && IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorVisibility => IsFailed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => IsFailed && Retry is not null ? Visibility.Visible : Visibility.Collapsed;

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
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ErrorVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RetryVisibility)));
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

    /// <summary>有新任务开始（用于自动切换到「任务列表」页）。</summary>
    public event EventHandler? TaskStarted;

    public int RunningCount => Items.Count(x => x.IsRunning);

    /// <summary>
    /// 固定 UI 线程的 Dispatcher（在窗口构造时调用）。首次 <see cref="Start"/> 若发生在
    /// 后台线程，<c>_dispatcher</c> 会是 null，之后集合操作就可能跨线程。
    /// </summary>
    public void EnsureDispatcher(DispatcherQueue dispatcher) => _dispatcher ??= dispatcher;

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
            TaskStarted?.Invoke(this, EventArgs.Empty);
        });

        return new TaskProgressHandle(
            cancellation.Token,
            (status, fraction, detail) => OnUi(() => Report(item, status, fraction, detail)),
            (status, detail) => OnUi(() =>
            {
                Complete(item, status, detail);
                Changed?.Invoke(this, EventArgs.Empty);
            }),
            () => OnUi(() => RemoveItem(item)),
            (message, retry) => OnUi(() =>
            {
                Fail(item, message, retry);
                Changed?.Invoke(this, EventArgs.Empty);
            }));
    }

    /// <summary>
    /// 重跑失败任务的续传动作。
    ///
    /// 不预先移除旧项：重试闭包可能因为页面守卫（例如 `_installing`）直接返回，
    /// 那样任务会无声消失。这里先执行闭包，闭包成功后通常会自己建立新任务，
    /// 旧项保留在列表里由用户点 × 清除。
    /// </summary>
    public void Retry(TaskItem item)
    {
        var work = item.Retry;
        if (work is null) return;
        item.Retry = null;          // 防止重复点击
        item.Status = "正在重试…";
        _ = RunRetryAsync(item, work);
    }

    private async Task RunRetryAsync(TaskItem item, Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn("重试任务失败", ex);
            OnUi(() =>
            {
                item.Status = "重试失败";
                item.ErrorMessage = ex.Message;
            });
        }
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

    /// <summary>移除单条。运行中的任务先取消（调用方会执行取消清理），再移除记录。</summary>
    public void RemoveItem(TaskItem item)
    {
        OnUi(() =>
        {
            if (item.IsRunning)
            {
                // 运行中点 ×：取消任务，让调用方回退未完成的改动。
                item.Cancellation.Cancel();
            }
            else
            {
                // 已完成的任务：只清掉记录。
                try { item.Cancellation.Dispose(); } catch { }
            }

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
        // 任务已结束，取消令牌不再需要，尽早释放句柄。
        try { item.Cancellation.Dispose(); } catch { }
    }

    private static void Fail(TaskItem item, string message, Func<Task>? retry)
    {
        item.IsRunning = false;
        item.IsFinished = true;
        item.IsFailed = true;
        item.IsIndeterminate = false;
        item.ErrorMessage = message;
        item.Retry = retry;
        item.Status = "已失败";
        try { item.Cancellation.Dispose(); } catch { }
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
