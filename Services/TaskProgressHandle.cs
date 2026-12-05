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

    internal TaskProgressHandle(CancellationToken token, Action<string, double, string> report,
        Action<string, string> complete, Action hide)
    {
        Token = token;
        _report = report;
        _complete = complete;
        _hide = hide;
    }

    public CancellationToken Token { get; }

    public void Report(string status, double fraction = -1, string detail = "")
        => _report(status, fraction, detail);

    public void Complete(string status, string detail = "")
        => _complete(status, detail);

    public void Hide() => _hide();
}
