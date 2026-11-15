namespace MicLauncher.Services;

/// <summary>
/// Handle to the non-modal task card in MainWindow. UI updates are marshalled by
/// the Progress objects used by the callers, so this type stays UI-framework free.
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
