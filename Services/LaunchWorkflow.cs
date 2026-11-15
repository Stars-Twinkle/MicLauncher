using MicLauncher.Models;

namespace MicLauncher.Services;

public static class LaunchWorkflow
{
    public static async Task<bool> RunAsync(AppState state, MainWindow shell, InstalledVersion version)
    {
        var account = state.SelectedAccount;
        if (account is null)
        {
            shell.Toast("还没有账户", "请先登录 Microsoft 账户，或创建一个离线账户。", ToastKind.Info);
            await shell.NavigateToAsync("accounts");
            return false;
        }

        state.SelectedVersion = version;

        Log.Info($"开始启动流程：{version.Id}");
        var task = shell.ShowTaskProgress("正在准备启动 " + version.DisplayName, cancelable: true,
            "正在检查 Java 与游戏文件…");
        try
        {
            var resolved = await state.Versions.ResolveAsync(version.Id, task.Token);
            var java = state.Java.ChooseBest(resolved.JavaMajor, state.Settings.JavaPath);
            if (java is null || java.Major < resolved.JavaMajor)
            {
                task.Hide();
                var current = java is null ? "当前没有检测到 Java" : $"当前检测到 {java.Display}";
                var ok = await shell.ConfirmAsync($"需要 Java {resolved.JavaMajor}",
                    $"{current}，但该版本需要 Java {resolved.JavaMajor} 或更高版本。\r\n\r\n" +
                    "是否现在下载并安装 Azul Zulu JRE？下载会显示在右下角任务卡片中，不会阻塞启动器。",
                    "自动安装", danger: false);
                if (!ok) return false;
                if (!await InstallJavaAsync(state, shell, resolved.JavaMajor)) return false;
                task = shell.ShowTaskProgress("正在准备启动 " + version.DisplayName, cancelable: true,
                    "正在检查游戏文件…");
            }
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            return false;
        }
        catch (Exception ex)
        {
            task.Hide();
            await shell.ShowMessageAsync("无法检查 Java 运行时", ex.Message);
            return false;
        }
        if (task.Token.IsCancellationRequested)
        {
            task.Hide();
            return false;
        }

        try
        {
            var verifyReporter = new Progress<InstallProgress>(p =>
            {
                var size = p.BytesTotal > 0
                    ? $"{p.BytesDone / 1024d / 1024:0.0} / {p.BytesTotal / 1024d / 1024:0.0} MB"
                    : "";
                var speed = p.BytesPerSecond > 0 ? $"  ·  {p.BytesPerSecond / 1024d / 1024:0.0} MB/s" : "";
                var detail = string.Join("   ", new[] { p.Detail, size, speed }.Where(x => !string.IsNullOrWhiteSpace(x)));
                task.Report(p.Stage, 5 + p.Fraction * 65, detail);
            });
            await state.Versions.EnsureFilesAsync(version, verifyReporter, task.Token);
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            return false;
        }
        catch (Exception ex) when (task.Token.IsCancellationRequested)
        {
            Log.Info($"启动前检查已取消：{ex.GetType().Name}");
            task.Hide();
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("启动前补全游戏文件失败", ex);
            task.Hide();
            await shell.ShowMessageAsync("游戏文件不完整", ex.Message);
            return false;
        }

        task.Report("正在启动 Minecraft…", 72, version.DisplayName);
        var progressValue = 72d;
        var reporter = new Progress<string>(text =>
        {
            progressValue = text switch
            {
                var t when t.Contains("登录") => 76,
                var t when t.Contains("解析") => 80,
                var t when t.Contains("Java") => 84,
                var t when t.Contains("本地库") => 88,
                var t when t.Contains("启动 Minecraft") => 94,
                var t when t.Contains("已启动") => 100,
                _ => Math.Min(98, progressValue + 3)
            };
            task.Report(text, progressValue, version.DisplayName);
        });

        try
        {
            var result = await state.Launcher.LaunchAsync(version, account, reporter, task.Token);
            state.MarkPlayed(version);
            task.Complete("游戏已启动", $"日志：{result.LogPath}");
            shell.Toast("Minecraft 已启动", $"{version.DisplayName} · {result.JavaPath}", ToastKind.Success);
            shell.MinimizeAfterLaunch();
            return true;
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            return false;
        }
        catch (Exception ex) when (task.Token.IsCancellationRequested)
        {
            Log.Info($"启动已取消：{ex.GetType().Name}");
            task.Hide();
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("启动游戏失败", ex);
            task.Hide();
            await shell.ShowMessageAsync("启动失败", ex.Message);
            return false;
        }
    }

    private static async Task<bool> InstallJavaAsync(AppState state, MainWindow shell, int major)
    {
        var task = shell.ShowTaskProgress($"正在安装 Java {major}", cancelable: true, "正在准备下载…");
        var reporter = new Progress<JavaInstallProgress>(p =>
        {
            var size = p.BytesTotal > 0
                ? $"{p.BytesDone / 1024d / 1024:0.0} / {p.BytesTotal / 1024d / 1024:0.0} MB"
                : p.BytesDone > 0 ? $"{p.BytesDone / 1024d / 1024:0.0} MB" : "";
            var speed = p.BytesPerSecond > 0 ? $"  ·  {p.BytesPerSecond / 1024d / 1024:0.0} MB/s" : "";
            var detail = string.Join("   ", new[] { p.Detail, size, speed }.Where(x => !string.IsNullOrWhiteSpace(x)));
            task.Report(p.Stage, p.Fraction * 100, detail);
        });

        try
        {
            var info = await state.Java.InstallJavaRuntimeAsync(major, reporter, task.Token);
            await state.ScanJavaAsync();
            task.Complete("Java 安装完成", info.Display);
            shell.Toast("Java 安装完成", info.Display, ToastKind.Success);
            return true;
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            shell.Toast("已取消 Java 安装", "可以继续使用启动器，稍后再安装。", ToastKind.Info);
            return false;
        }
        catch (Exception ex) when (task.Token.IsCancellationRequested)
        {
            Log.Info($"Java 安装取消：{ex.GetType().Name}");
            task.Hide();
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("自动安装 Java 失败", ex);
            task.Hide();
            await shell.ShowMessageAsync("Java 安装失败", ex.Message);
            return false;
        }
    }
}
