using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MicLauncher.Models;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace MicLauncher.Services;

public static class LaunchWorkflow
{
    /// <summary>Java 缺失时用户的选择。</summary>
    private enum JavaChoice
    {
        Cancel,
        AutoInstall,
        Manual
    }

    private enum MicrosoftAuthRecoveryChoice
    {
        Cancel,
        Relogin,
        UpdateCredentials
    }

    public static async Task<bool> RunAsync(AppState state, MainWindow shell, InstalledVersion version,
        GameServer? server = null, ServerAddress? serverAddress = null)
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
                var choice = await PromptJavaMissingAsync(shell, java, resolved.JavaMajor);
                if (choice == JavaChoice.Cancel) return false;

                if (choice == JavaChoice.AutoInstall)
                {
                    if (!await InstallJavaWithTaskAsync(state, shell, resolved.JavaMajor)) return false;
                }
                else
                {
                    // 手动选择：已校验通过并写入 Settings.JavaPath，这里再确认一次能被选出来。
                    if (!await PickManualJavaAsync(state, shell, resolved.JavaMajor)) return false;
                    var picked = state.Java.ChooseBest(resolved.JavaMajor, state.Settings.JavaPath);
                    if (picked is null || picked.Major < resolved.JavaMajor)
                    {
                        await shell.ShowMessageAsync("仍没有可用的 Java",
                            $"没有找到满足 Java {resolved.JavaMajor}+ 的运行时，请重新选择或改为自动安装。");
                        return false;
                    }
                }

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
            Log.Error("启动前检查 Java 失败", ex);
            task.Fail($"无法检查 Java 运行时：{ex.Message}", () => RunAsync(state, shell, version, server, serverAddress));
            shell.Toast("启动失败", "可在「任务列表」里点继续重试。", ToastKind.Error);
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
            task.Fail($"游戏文件不完整：{ex.Message}", () => RunAsync(state, shell, version, server, serverAddress));
            shell.Toast("启动失败", "已下载的文件会保留，可在「任务列表」里点继续。", ToastKind.Error);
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
            var result = await state.Launcher.LaunchAsync(version, account, reporter, task.Token, serverAddress);
            state.MarkPlayed(version);
            if (server is not null && serverAddress is not null) state.MarkServerPlayed(server, serverAddress);

            // 游戏成功启动后拉起 WinUI 原生悬浮面板（同一个 exe 的 --overlay 模式，独立进程）。
            // 传入游戏 PID 让 Overlay 跟踪游戏窗口并在游戏退出时自动结束。
            var overlayStarted = false;
            if (state.Settings.OverlayEnabled)
            {
                overlayStarted = OverlayLauncher.TryStart(state, version, account, server, serverAddress, result, out var overlayError);
                if (!overlayStarted) Log.Warn("悬浮面板未启动：" + overlayError);
            }

            task.Complete("游戏已启动", $"日志：{result.LogPath}");
            var joinText = server is not null && serverAddress is not null
                ? $" · 正在进入 {server.Name}（{serverAddress.DisplayLabel}）"
                : "";
            var overlayText = overlayStarted ? $" · 游戏内按 {OverlayLauncher.HotkeyLabel} 打开悬浮面板" : "";
            shell.Toast("Minecraft 已启动", $"{version.DisplayName}{joinText}{overlayText} · {result.JavaPath}", ToastKind.Success);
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
        catch (AuthenticationExpiredException ex)
        {
            // 登录失效时不要直接把用户丢去重新登录：先弹窗让用户选择更新凭据 / 重新登录 / 取消。
            task.Hide();
            var choice = await PromptMicrosoftAuthRecoveryAsync(shell, account, ex.Message);
            if (choice == MicrosoftAuthRecoveryChoice.Relogin)
            {
                // 重新登录沿用该账户当时登录的应用 ID（ClientId）。
                if (!string.IsNullOrWhiteSpace(account.ClientId))
                {
                    state.Settings.MsaClientId = account.ClientId;
                    state.Config.Save();
                }
                await shell.NavigateToAsync("accounts");
                shell.Toast("请重新登录 Microsoft 账户", "已沿用该账户当时登录的应用 ID；请在「账户 → Minecraft 账户」中登录。", ToastKind.Info);
                return false;
            }
            if (choice != MicrosoftAuthRecoveryChoice.UpdateCredentials) return false;

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                await state.Auth.ForceRefreshAsync(account, cts.Token, () => { try { state.Config.Save(); } catch { } });
                state.Config.Save();
                shell.Toast("Microsoft 凭据已更新", "正在重新启动游戏…", ToastKind.Success);
                return await RunAsync(state, shell, version, server, serverAddress);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception refreshEx)
            {
                Log.Warn("更新 Microsoft 凭据失败", refreshEx);
                await shell.ShowMessageAsync("无法更新 Microsoft 凭据",
                    refreshEx.Message + "\n\n若凭据已被撤销、修改了密码，或没有原应用 ID 的记录，只能重新登录 Microsoft 账户。");
                return false;
            }
        }
        catch (Exception ex)
        {
            Log.Error("启动游戏失败", ex);
            task.Fail($"启动失败：{ex.Message}", () => RunAsync(state, shell, version, server, serverAddress));
            shell.Toast("启动失败", "可在「任务列表」里点继续重试。", ToastKind.Error);
            return false;
        }
    }

    /// <summary>登录失效弹窗：取消 / 重新登录 / 更新凭据（使用该账户当时的 ClientId 与已保存 Token 续期）。</summary>
    private static async Task<MicrosoftAuthRecoveryChoice> PromptMicrosoftAuthRecoveryAsync(MainWindow shell, Account account,
        string reason)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 470 };
        panel.Children.Add(new TextBlock
        {
            Text = $"使用「{account.Name}」启动时，Microsoft 登录凭据失效：\n{reason}",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        });
        panel.Children.Add(new TextBlock
        {
            Text = "不必立刻重新登录：可以先用该账户当时登录的应用 ID 与已保存的 Token 尝试更新凭据。\n" +
                   "如果凭据已被撤销、修改了密码或更新失败，再选择重新登录。",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        var dialog = new ContentDialog
        {
            XamlRoot = shell.XamlRoot,
            Title = "Microsoft 登录凭据失效",
            Content = panel,
            PrimaryButtonText = "更新凭据",
            SecondaryButtonText = "重新登录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => MicrosoftAuthRecoveryChoice.UpdateCredentials,
            ContentDialogResult.Secondary => MicrosoftAuthRecoveryChoice.Relogin,
            _ => MicrosoftAuthRecoveryChoice.Cancel
        };
    }

    /// <summary>Java 缺失或版本过低时，在「自动安装」与「手动选择已有 Java」之间让用户决定。</summary>
    private static async Task<JavaChoice> PromptJavaMissingAsync(MainWindow shell, JavaInfo? current, int required)
    {
        var currentText = current is null
            ? "当前没有检测到任何 Java 运行时"
            : $"当前检测到 {current.Display}，低于该版本需要的 Java {required}";

        var panel = new StackPanel { Spacing = 10, MinWidth = 470 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{currentText}。\r\n\r\n可以自动下载 Azul Zulu JRE（进度显示在右下角任务卡片，不会阻塞启动器）；" +
                   "也可以在启动器外手动安装 Java，再用下面的按钮选回它的 java.exe。",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        });

        var link = new HyperlinkButton
        {
            Content = "打开 Adoptium 下载页（手动安装）",
            Padding = new Thickness(0)
        };
        link.Click += (_, _) => OpenUrl("https://adoptium.net/temurin/releases/?os=windows&arch=x64&package=jre");
        panel.Children.Add(link);

        var dialog = new ContentDialog
        {
            XamlRoot = shell.XamlRoot,
            Title = $"未检测到 Java {required}",
            Content = panel,
            PrimaryButtonText = $"自动安装 Java {required}",
            SecondaryButtonText = "手动选择已安装的 Java…",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => JavaChoice.AutoInstall,
            ContentDialogResult.Secondary => JavaChoice.Manual,
            _ => JavaChoice.Cancel
        };
    }

    /// <summary>选择本机已有的 java.exe / javaw.exe，校验版本后写入设置并重新扫描。</summary>
    private static async Task<bool> PickManualJavaAsync(AppState state, MainWindow shell, int required)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add(".exe");
        try
        {
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(shell));
        }
        catch (Exception ex)
        {
            Log.Warn("打开 Java 选择器失败", ex);
            await shell.ShowMessageAsync("无法打开文件选择器", ex.Message);
            return false;
        }

        var file = await picker.PickSingleFileAsync();
        if (file is null) return false;

        var info = await JavaService.ProbeAsync(file.Path);
        if (info is null)
        {
            await shell.ShowMessageAsync("不是有效的 Java",
                "无法从该文件读取 Java 版本信息，请选择 java.exe 或 javaw.exe。\r\n\r\n" + file.Path);
            return false;
        }

        if (info.Major < required)
        {
            await shell.ShowMessageAsync("Java 版本过低",
                $"该 Java 是 {info.Display}，低于此版本需要的 Java {required} 或更高版本。");
            return false;
        }

        state.Settings.JavaPath = JavaService.NormalizeJavaPath(file.Path);
        state.Config.Save();
        await state.ScanJavaAsync();
        shell.Toast("已选用手动指定的 Java", info.Display, ToastKind.Success);
        return true;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("打开链接失败", ex);
        }
    }

    /// <summary>
    /// 下载并安装指定大版本的 Java（Azul Zulu JRE），进度进入「下载列表」页。
    /// 启动前的自动安装与设置页的手动下载都走这里。
    /// </summary>
    public static async Task<bool> InstallJavaWithTaskAsync(AppState state, MainWindow shell, int major)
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
            state.Java.CleanupPartialDownloads();
            shell.Toast("已取消 Java 安装", "已删除未完成的下载残片。", ToastKind.Info);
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
