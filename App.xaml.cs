using Microsoft.UI.Xaml;
using MicLauncher.Services;

namespace MicLauncher;

public partial class App : Application
{
    public static AppState State { get; private set; } = null!;
    public static MainWindow? Shell { get; private set; }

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

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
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

        Shell = new MainWindow();
        Shell.Activate();
    }
}
