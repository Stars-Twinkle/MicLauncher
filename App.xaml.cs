using Microsoft.UI.Xaml;
using MicLauncher.Services;

namespace MicLauncher;

public partial class App : Application
{
    public static AppState State { get; private set; } = null!;
    public static MainWindow? Shell { get; private set; }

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
        Shell = new MainWindow();
        Shell.Activate();
    }
}
