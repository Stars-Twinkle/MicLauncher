namespace MicLauncher.Services;

/// <summary>
/// 版本资源路径计算。
///
/// 这里刻意做成纯函数，因为「取消勾选只能删当前版本目录里的副本、绝不碰全局游戏目录」
/// 是一条安全不变量：所有删除操作都必须先经过 <see cref="ResolveInside"/> 校验，
/// 越界路径（<c>..</c>、绝对路径、其它盘符）一律返回 <c>null</c>。
/// </summary>
internal static class VersionResourcePaths
{
    /// <summary>
    /// 把资源相对路径解析为版本目录内的绝对路径；解析结果不在 <paramref name="versionRoot"/>
    /// 内部（或路径本身非法）时返回 <c>null</c>。
    /// </summary>
    public static string? ResolveInside(string versionRoot, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;

        string root;
        try
        {
            root = Path.GetFullPath(versionRoot);
        }
        catch
        {
            return null;
        }

        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        string path;
        try
        {
            // Path.Combine 遇到绝对路径会丢弃 root，这正是需要拦下的情况。
            path = Path.GetFullPath(Path.Combine(root, relative));
        }
        catch
        {
            return null;
        }

        if (!path.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)) return null;
        return path;
    }
}
