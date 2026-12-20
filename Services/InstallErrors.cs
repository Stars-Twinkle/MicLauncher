namespace MicLauncher.Services;

/// <summary>同一版本已有安装任务在进行：不启动下载，直接提示用户。</summary>
public sealed class InstallInProgressException : InvalidOperationException
{
    public InstallInProgressException(string versionDisplay)
        : base($"版本 {versionDisplay} 正在安装中，请等待当前任务完成后再试（本次未启动下载）。") { }
}

/// <summary>目标文件正被另一个任务/程序占用：明确说明占用，不当作网络错误。</summary>
public sealed class FileInUseException : IOException
{
    public FileInUseException(string message, Exception? inner = null) : base(message, inner) { }
}

public static class InstallErrors
{
    /// <summary>错误链里是否有「同一版本正在安装」（会展开 AggregateException / InnerException）。</summary>
    public static bool IsDuplicate(Exception? ex) => Contains<InstallInProgressException>(ex);

    /// <summary>错误链里是否有「文件被占用」。</summary>
    public static bool IsFileBusy(Exception? ex) => Contains<FileInUseException>(ex);

    private static bool Contains<T>(Exception? ex) where T : Exception
    {
        if (ex is null) return false;
        if (ex is T) return true;
        if (ex is AggregateException agg) return agg.InnerExceptions.Any(x => Contains<T>(x));
        return Contains<T>(ex.InnerException);
    }
}
