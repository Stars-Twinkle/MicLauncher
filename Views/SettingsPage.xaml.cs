using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MicLauncher.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace MicLauncher.Views;

public sealed partial class SettingsPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;
    private bool _loading;

    public SettingsPage()
    {
        InitializeComponent();
    }

    public Task OnShownAsync()
    {
        LoadValues();
        return Task.CompletedTask;
    }

    private void LoadValues()
    {
        _loading = true;
        try
        {
            var s = _state.Settings;
            GameDirBox.Text = s.GameDirectory;
            JavaPathBox.Text = s.JavaPath;
            JvmBox.Text = s.JvmArguments;
            ClientIdBox.Text = string.IsNullOrWhiteSpace(s.MsaClientId)
                ? MicrosoftAuthService.DefaultClientId
                : s.MsaClientId;
            MemoryBox.Value = Math.Clamp(s.MemoryMb, 1024, 65536);
            ThreadsBox.Value = Math.Clamp(s.DownloadThreads, 4, 64);
            SourceCombo.SelectedIndex = s.DownloadSource == "BMCLAPI" ? 1 : 0;
            HideAfterLaunchToggle.IsOn = s.HideAfterLaunch;
            UpdateJavaDescription();
            SaveStatus.Text = "所有设置均保存在本机，修改后立即生效。";
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateJavaDescription()
    {
        var java = _state.CurrentJava;
        JavaDesc.Text = java is null
            ? "未检测到 Java。安装 Java 21 后点击右侧刷新，或手动指定 java.exe。"
            : $"检测到 {java.Display}  ·  启动时按版本自动选择  ·  {java.Path}";
    }

    private void Save(string message = "已保存")
    {
        _state.Config.Save();
        SaveStatus.Text = message + "  ·  " + DateTime.Now.ToString("HH:mm:ss");
    }

    private void GameDir_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var value = GameDirBox.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(value))
        {
            GameDirBox.Text = _state.Settings.GameDirectory;
            return;
        }
        if (value == _state.Settings.GameDirectory) return;
        try
        {
            Directory.CreateDirectory(value);
            _state.Settings.GameDirectory = value;
            Save("游戏目录已更新");
            _ = _state.RefreshVersionsAsync();
        }
        catch (Exception ex)
        {
            _shell.Toast("游戏目录无效", ex.Message, ToastKind.Error);
            GameDirBox.Text = _state.Settings.GameDirectory;
        }
    }

    private async void JavaPath_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var value = JavaPathBox.Text.Trim().Trim('"');
        if (value == _state.Settings.JavaPath) return;
        _state.Settings.JavaPath = value;
        Save("Java 路径已更新，正在重新检测…");
        await _state.ScanJavaAsync();
        UpdateJavaDescription();
        SaveStatus.Text = _state.CurrentJava is null ? "未检测到可用 Java" : "Java 运行时已更新";
    }

    private void Jvm_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.JvmArguments = JvmBox.Text.Trim();
        Save();
    }

    private void ClientId_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var value = ClientIdBox.Text.Trim();
        if (value == MicrosoftAuthService.LegacyCommunityClientId)
        {
            ClientIdBox.Text = "";
            _state.Settings.MsaClientId = "";
            Save("旧公共客户端 ID 已拒绝，请填写自己的 Azure 应用 ID");
            _shell.Toast("请使用自己的 Azure 应用",
                "公共测试 ID 会在 Microsoft 页面显示其他启动器的名称，已停止使用。", ToastKind.Info);
            return;
        }
        if (value.Length > 0 && !Guid.TryParse(value, out _))
        {
            _shell.Toast("客户端 ID 格式不正确", "Azure 应用 ID 应该是标准 GUID，例如 xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx。",
                ToastKind.Error);
            return;
        }
        var stored = value == MicrosoftAuthService.DefaultClientId ? "" : value;
        if (stored == _state.Settings.MsaClientId) return;
        _state.Settings.MsaClientId = stored;
        Save(value == MicrosoftAuthService.DefaultClientId
            ? "正在使用 MicLauncher 默认 Azure 应用"
            : "客户端 ID 已保存");
    }

    private void MemoryBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue)) return;
        _state.Settings.MemoryMb = (int)Math.Clamp(args.NewValue, 1024, 65536);
        Save("内存分配已更新");
    }

    private void ThreadsBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue)) return;
        _state.Settings.DownloadThreads = (int)Math.Clamp(args.NewValue, 4, 64);
        Save("并发下载数已更新");
    }

    private void SourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var tag = (SourceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Official";
        _state.Settings.DownloadSource = tag;
        Save(tag == "BMCLAPI" ? "已切换到 BMCLAPI 镜像" : "已切换到 Mojang 官方源");
    }

    private void HideAfterLaunch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.HideAfterLaunch = HideAfterLaunchToggle.IsOn;
        Save("启动行为已更新");
    }

    private void ResetClientId_Click(object sender, RoutedEventArgs e)
    {
        _state.Settings.MsaClientId = "";
        ClientIdBox.Text = MicrosoftAuthService.DefaultClientId;
        Save("已恢复 MicLauncher 默认 Azure 应用");
    }

    private async void BrowseGameDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_shell));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            GameDirBox.Text = folder.Path;
            GameDir_LostFocus(sender, e);
        }
        catch (Exception ex)
        {
            _shell.Toast("无法选择文件夹", ex.Message, ToastKind.Error);
        }
    }

    private async void BrowseJava_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".exe");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_shell));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            JavaPathBox.Text = file.Path;
            JavaPath_LostFocus(sender, e);
        }
        catch (Exception ex)
        {
            _shell.Toast("无法选择文件", ex.Message, ToastKind.Error);
        }
    }

    private async void RescanJava_Click(object sender, RoutedEventArgs e)
    {
        RescanJavaButton.IsEnabled = false;
        JavaDesc.Text = "正在扫描 Java 运行时…";
        try
        {
            await _state.ScanJavaAsync();
            UpdateJavaDescription();
            SaveStatus.Text = _state.CurrentJava is null ? "未检测到 Java，请安装后再试。" : "Java 检测完成。";
        }
        finally
        {
            RescanJavaButton.IsEnabled = true;
        }
    }

    private void OpenGameDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_state.Settings.GameDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _state.Settings.GameDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.Toast("无法打开目录", ex.Message, ToastKind.Error);
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ConfigService.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", ConfigService.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.Toast("无法打开日志目录", ex.Message, ToastKind.Error);
        }
    }

    private void OpenConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ConfigService.RootDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", ConfigService.RootDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.Toast("无法打开配置目录", ex.Message, ToastKind.Error);
        }
    }

    private void OpenJavaSite_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://adoptium.net/zh-CN/temurin/releases/");

    private void OpenClientIdGuide_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://learn.microsoft.com/zh-cn/entra/identity-platform/quickstart-register-app");

    private void OpenAzureFree_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://azure.microsoft.com/free/");

    private void OpenAzurePortal_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade");

    private void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { _shell.Toast("无法打开网页", ex.Message, ToastKind.Error); }
    }
}
