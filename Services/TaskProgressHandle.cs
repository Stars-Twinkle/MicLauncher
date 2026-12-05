namespace MicLauncher.Services;

/// <summary>
/// 一次任务的句柄。由 <see cref="TaskCenter"/> 创建，内部把 Report / Complete / Hide
/// 映射到「下载游戏」页任务列表中的一行，调用方因此不必关心 UI 线程与控件。
/// </summary>
public sealed class TaskProgressHandle
{
    private readonly Action<string, double, string> _report;
    private readonly Action<string, string> _complete;
    private readonly Action _hide;
    private readonly Action<string, Func<Task>?> _fail;

    internal TaskProgressHandle(CancellationToken token, Action<string, double, string> report,
        Action<string, string> complete, Action hide, Action<string, Func<Task>?> fail)
    {
        Token = token;
        _report = report;
        _complete = complete;
        _hide = hide;
        _fail = fail;
    }

    public CancellationToken Token { get; }

    public void Report(string status, double fraction = -1, string detail = "")
        => _report(status, fraction, detail);

    public void Complete(string status, string detail = "")
        => _complete(status, detail);

    /// <summary>
    /// 标记任务失败并把原因留在任务列表里；<paramref name="retry"/> 不为 null 时，
    /// 列表会显示「继续」按钮，点击后重新执行该动作（已下载的文件会被保留）。
    /// </summary>
    public void Fail(string message, Func<Task>? retry = null) => _fail(message, retry);

    public void Hide() => _hide();
}
