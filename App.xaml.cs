using Microsoft.UI.Xaml;
using MicLauncher.Services;
using MicLauncher.Views;

namespace MicLauncher;

public partial class App : Application
{
    public static AppState State { get; private set; } = null!;
    public static MainWindow? Shell { get; private set; }
    public static OverlayWindow? OverlayShell { get; private set; }

    /// <summary>
    /// 单实例锁。两个实例同时运行会各自全量写 <c>data/config.json</c>，
    /// 后保存的那个会覆盖掉另一个新增的账户或令牌。
    /// 静态字段持有引用，避免 Mutex 被回收。
    /// </summary>
    private static Mutex? _instanceMutex;

    public App()
    {
        InitializeComponent();
        ClientIdCatalog.Load();
        State = new AppState();
        UnhandledException += (_, e) =>
        {
            Log.Error("WinUI 未处理异常", e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Log.Error("后台未处理异常", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("未观察的异步异常", e.Exception);
            e.SetObserved();
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 伴生悬浮面板：同一个 MicLauncher.exe，只有游戏成功启动后由 OverlayLauncher 以 --overlay --game-pid 拉起。
        // 必须在单实例锁之前分流：主启动器通常还在运行（最小化），两个进程职责不同、不共享 config 写入。
        // 缺少有效游戏 PID 时直接退出，确保不启动游戏就不会有悬浮面板进程/热键/窗口。
        var commandLine = Environment.GetCommandLineArgs();
        if (OverlayLaunchContext.HasOverlayFlag(commandLine))
        {
            var overlayContext = OverlayLaunchContext.TryParse(commandLine);
            if (overlayContext is null)
            {
                Log.Warn("悬浮面板必须随游戏启动（缺少有效 --game-pid），本次 --overlay 启动已退出。");
                Exit();
                return;
            }
            try
            {
                OverlayShell = new OverlayWindow(overlayContext);
                OverlayShell.Activate();
            }
            catch (Exception ex)
            {
                Log.Error("启动悬浮面板失败", ex);
                Exit();
            }
            return;
        }

        var uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        // 已经有一个实例在跑：直接退出，避免两个进程互相覆盖 config.json。
        // Debug 构建使用独立锁名：开发时可与已安装的正式版同时运行（各自使用各自的 data 目录），互不干扰。
#if DEBUG
        _instanceMutex = new Mutex(true, @"Local\MicLauncher.SingleInstance.Debug", out var createdNew);
#else
        _instanceMutex = new Mutex(true, @"Local\MicLauncher.SingleInstance", out var createdNew);
#endif
        if (!createdNew)
        {
            Log.Info("检测到已有实例在运行，本次启动退出。");
            Exit();
            return;
        }

        // 主题色仅向已激活用户开放：启动时先锁定为系统强调色；许可证服务端校验通过后由主窗口解锁。
        // 预校验会读写配置（加密主题包缓存 / 已保存主题色），必须先加载 config.json，避免用默认设置覆盖用户配置。
        try { State.Config.Load(); } catch (Exception ex) { Log.Warn("启动前加载配置失败", ex); }
        ThemeService.InitializeLocked();
        // 启动即恢复：本地有效许可证 + 加密主题包缓存 → 在创建主窗口前应用主题色，
        // 让所有控件（含导航选中指示条）一创建就是主题色；后续由主窗口后台校验许可证是否仍有效。
        try { ThemeService.TryUnlockFromLocalCache(); } catch { }
        // 创建主窗口之前与服务端校验许可证状态：优先本机许可证 → api 校验；已登录且本机无有效许可证 → auth 取绑定账户许可证 → api 校验。
        // 校验通过 → 解锁并应用主题色；未激活/失效 → 恢复系统强调色。随后才创建主窗口，使所有控件一创建即为主题色。
        await VerifyLicenseAndThemeBeforeWindowAsync();
        // 网络校验的 await 可能切到后台线程：必须确保在 UI 线程创建窗口。
        void CreateShell()
        {
            Shell = new MainWindow();
            Shell.Activate();
        }
        if (uiQueue is not null && !uiQueue.HasThreadAccess)
        {
            uiQueue.TryEnqueue(CreateShell);
        }
        else
        {
            CreateShell();
        }
    }

    /// <summary>
    /// 创建主窗口前校验许可证与主题色状态（超时/离线时回退本地缓存状态，不阻塞启动过久）：
    ///  · 本机 license.json → api /api/license/verify.php（优先；未绑定账户的本地许可证）；
    ///  · 本机无有效许可证且已登录 MicLauncher 账户 → auth /api/license/info.php 取绑定账户许可证 → api 校验；
    ///  · 有效 → 解密主题包（本地密文缓存 / api 下发）并应用已保存主题色；无效 → 锁定为系统强调色。
    /// </summary>
    private static async Task VerifyLicenseAndThemeBeforeWindowAsync()
    {
        // 在任何 await 之前捕获 UI 线程的 DispatcherQueue（后续可能切到后台线程完成网络校验）。
        var uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var res = await LicenseService.RefreshAsync(State, cts.Token).ConfigureAwait(false);
            var hash = res.Status != LicenseStatus.NotActivated && res.Local is not null
                ? res.Local.LicenseHash
                : null;
            await ThemeService.SyncAsync(hash, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log.Warn("启动前校验许可证超时，按本地缓存状态启动");
        }
        catch (Exception ex)
        {
            Log.Warn("启动前校验许可证/主题色失败，按本地缓存状态启动", ex);
        }
        // ThemeService 在后台线程完成网络校验后会通过 DispatcherQueue 排队写 UI 资源；等这些写入完成后再创建主窗口。
        try
        {
            var dq = uiQueue;
            if (dq is not null && !dq.HasThreadAccess)
            {
                var tcs = new TaskCompletionSource<bool>();
                if (dq.TryEnqueue(() => tcs.TrySetResult(true)))
                {
                    await Task.WhenAny(tcs.Task, Task.Delay(1500)).ConfigureAwait(false);
                }
            }
            else
            {
                // 在 UI 线程上：给排队的资源写入一点完成时间（通常立即完成）。
                await Task.Delay(60).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }
}
