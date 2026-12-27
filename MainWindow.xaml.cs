using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using MicLauncher.Models;
using MicLauncher.Services;
using MicLauncher.Views;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace MicLauncher;

public sealed partial class MainWindow : Window, IDialogService
{
    private readonly AppState _state = App.State;
    private readonly Dictionary<string, FrameworkElement> _pages = new();
    private bool _ready;
    private bool _navigating;
    private Account? _watchedAccount;
    private string _currentKey = "";
    private string? _pendingNavigation;
    private bool _syncingSelection;
    private bool _startupChecksStarted;
    private bool _startupPromptActive;
    // 每个页面实例的后台刷新去重：慢网络下页面 OnShown 可能耗时很久，绝不能阻塞导航。
    private readonly Dictionary<string, IRefreshablePage> _refreshingPages = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();
        TitleBarVersionText.Text = AppInfo.Version;
        PaneFooterVersionText.Text = $"MicLauncher {AppInfo.Version}";
        RootGrid.RequestedTheme = ElementTheme.Default;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        TryEnableMica();
        ConfigureWindow();
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            ThemeService.ReapplyForThemeChange();
            DispatcherQueue.TryEnqueue(UpdateNavSelectionIndicator);
            TryEnableMica();
            UpdateTitleBarTheme();
        };
        RootGrid.Loaded += MainWindow_Loaded;
        _state.PropertyChanged += State_PropertyChanged;
        _state.AccountsChanged += (_, _) => UpdatePaneAccount();
        // MicLauncher 账户（登录 / 退出 / 资料更新 / 会话失效）变化时刷新侧栏顶部账户区。
        // 认证服务可能从后台线程触发事件，这里统一切回 UI 线程。
        _state.MiclauncherAuthChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdatePaneAccount);
        // 有新任务（下载 / 安装 / 启动）开始时自动切到「任务列表」，让进度立即可见。
        _state.Tasks.TaskStarted += OnTaskStarted;
        // 固定任务列表的 UI 线程 Dispatcher，避免首个任务从后台线程建立时跨线程改集合。
        _state.Tasks.EnsureDispatcher(DispatcherQueue);
        // 从资源管理器手动删了版本目录、再切回启动器时，自动刷新版本页。
        Activated += MainWindow_Activated;
        // 关闭窗口时如果还有任务在跑，先取消并等回退，别把半成品留在磁盘上。
        AppWindow.Closing += MainWindow_Closing;
    }

    private async void OnTaskStarted(object? sender, EventArgs e)
    {
        try
        {
            // 用户自己刚点了导航时不要抢：排队中的导航优先。
            if (_pendingNavigation is not null) return;
            await NavigateToAsync("downloads");
        }
        catch (Exception ex)
        {
            Log.Warn("自动切换到任务列表失败", ex);
        }
    }

    private bool _shutdownConfirmed;

    private void MainWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownConfirmed || _state.Tasks.RunningCount == 0) return;

        // 还有任务在跑（例如 228 个资源正在删除/复制）：先拦下关闭，
        // 取消任务并等它们回退完成，避免 .mic-resource-backup 残留、版本内资源缺失。
        args.Cancel = true;
        _ = ShutdownAfterCancellingTasksAsync();
    }

    private async Task ShutdownAfterCancellingTasksAsync()
    {
        foreach (var item in _state.Tasks.Items.Where(x => x.IsRunning).ToList())
            _state.Tasks.Cancel(item);

        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (_state.Tasks.RunningCount > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(100);

        // 等太久就别再拦着用户关窗了；记录一下，便于排查残留。
        if (_state.Tasks.RunningCount > 0)
            Log.Warn("关闭窗口时仍有任务未结束，已强制退出（备份目录可能保留）。");

        _shutdownConfirmed = true;
        Close();
    }

    private DateTime _lastActivateRefresh = DateTime.MinValue;

    /// <summary>
    /// 窗口重新获得焦点时刷新「版本管理」页。
    ///
    /// 典型场景：用户在资源管理器里手动删掉 <c>versions/&lt;id&gt;</c>，
    /// 切回启动器后列表应当立刻反映磁盘状态，而不是继续显示已经不存在的版本。
    /// 加 1.5 秒防抖，避免频繁 alt-tab 反复扫描。
    /// </summary>
    private async void MainWindow_Activated(object? sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) return;
        if (!_ready || ContentFrame.Content is not VersionsPage versions) return;
        if ((DateTime.UtcNow - _lastActivateRefresh).TotalSeconds < 1.5) return;
        _lastActivateRefresh = DateTime.UtcNow;
        try
        {
            await versions.OnShownAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("窗口激活后刷新版本页失败", ex);
        }
    }

    public XamlRoot XamlRoot => RootGrid.XamlRoot;

    private void ConfigureWindow()
    {
        try
        {
            AppWindow.Title = "MicLauncher";
            AppWindow.Resize(new SizeInt32(1240, 800));
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            AppWindow.Move(new PointInt32(work.X + (work.Width - 1240) / 2, work.Y + (work.Height - 800) / 2));
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "mic.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
            if (AppWindow.TitleBar is not null)
            {
                AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
                AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                UpdateTitleBarTheme();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("窗口初始化失败", ex);
        }
    }

    public bool IsLightTheme =>
        RootGrid.ActualTheme == ElementTheme.Light ||
        (RootGrid.ActualTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Light);

    /// <summary>
    /// 应用 / 清除自定义背景图（来自已解密的加密外观包，dataURL）。
    /// 仅设置本进程主窗口 RootGrid 的 ImageBrush（半透明，保证文字可读），不修改系统壁纸或其它窗口。
    /// </summary>
    public void SetAppearanceBackground(string? dataUrl)
    {
        void Apply(string? url)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    RootGrid.Background = null;
                    return;
                }
                var comma = url.IndexOf(',');
                if (comma < 0) { RootGrid.Background = null; return; }
                var bytes = Convert.FromBase64String(url[(comma + 1)..]);
                var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bytes);
                    writer.StoreAsync().AsTask().GetAwaiter().GetResult();
                    writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                }
                stream.Seek(0);
                var bmp = new BitmapImage();
                bmp.SetSource(stream);
                RootGrid.Background = new ImageBrush
                {
                    ImageSource = bmp,
                    Stretch = Stretch.UniformToFill,
                    Opacity = 0.55
                };
            }
            catch (Exception ex)
            {
                Log.Warn("设置自定义背景图失败", ex);
                RootGrid.Background = null;
            }
        }

        if (DispatcherQueue.HasThreadAccess) Apply(dataUrl);
        else DispatcherQueue.TryEnqueue(() => Apply(dataUrl));
    }

    private void TryEnableMica()
    {
        var fallback = IsLightTheme
            ? ColorHelper.FromArgb(255, 243, 243, 243)
            : ColorHelper.FromArgb(255, 30, 30, 30);
        try
        {
            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
                RootGrid.Background = new SolidColorBrush(Colors.Transparent);
            }
            else
            {
                SystemBackdrop = null;
                RootGrid.Background = new SolidColorBrush(fallback);
            }
        }
        catch
        {
            SystemBackdrop = null;
            RootGrid.Background = new SolidColorBrush(fallback);
        }
    }

    private void UpdateTitleBarTheme()
    {
        if (AppWindow.TitleBar is null) return;
        var light = IsLightTheme;
        AppWindow.TitleBar.ButtonForegroundColor = light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonHoverForegroundColor = light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = light
            ? ColorHelper.FromArgb(0x18, 0x00, 0x00, 0x00)
            : ColorHelper.FromArgb(0x20, 0xFF, 0xFF, 0xFF);
        AppWindow.TitleBar.ButtonPressedForegroundColor = light ? Colors.Black : Colors.White;
        AppWindow.TitleBar.ButtonPressedBackgroundColor = light
            ? ColorHelper.FromArgb(0x24, 0x00, 0x00, 0x00)
            : ColorHelper.FromArgb(0x2A, 0xFF, 0xFF, 0xFF);
    }

    /// <summary>
    /// 重新着色左侧导航选中指示条：NavigationView 项的 SelectionIndicator 矩形在窗口创建时缓存了系统强调色画刷，
    /// 替换 App 主题资源后不会自动刷新（表现为图标/背景已变色但左侧竖条仍是系统蓝）。主题色变更或切换选中项后统一刷新。
    /// </summary>
    private void UpdateNavSelectionIndicator()
    {
        try
        {
            if (!Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var b) || b is not Brush brush)
                return;
            foreach (var rect in FindVisualChildren<Microsoft.UI.Xaml.Shapes.Rectangle>(NavView))
            {
                if (string.Equals(rect.Name, "SelectionIndicator", StringComparison.Ordinal))
                    rect.Fill = brush;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("刷新导航选中指示条颜色失败", ex);
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var d in FindVisualChildren<T>(child)) yield return d;
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdatePaneAccount();
        WatchAccount();
        try
        {
            await _state.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("启动器初始化失败", ex);
            Toast("初始化失败", ex.Message, ToastKind.Error);
        }

        if (!_state.Settings.GameDirectoryConfigured)
            await PromptGameDirectoryAsync();

        SplashOverlay.Visibility = Visibility.Collapsed;
        _ready = true;
        TryEnableMica();
        UpdateTitleBarTheme();
        UpdatePaneAccount();
        await NavigateAsync("home");
        // 许可证服务端校验 → 同步主题色解锁状态（仅已激活用户可解锁/应用主题色；失效则置灰并用系统强调色）。
        _ = SyncThemeAtStartupAsync();
        _ = RunStartupNoticesAndUpdatesAsync();
    }

    /// <summary>设置页重建后要恢复的子页 tag（仅主题色变更重建页面时使用；普通导航为空）。</summary>
    public string PendingSettingsSectionTag { get; set; } = "";

    /// <summary>
    /// 刷新许可证状态并同步主题色：有效 → 解锁（解密服务端加密主题包并应用已保存主题色）；
    /// 未激活 / 已撤销 / 已替换 / 已解绑失效 → 锁定（强制系统强调色，设置页「外观」置灰）。
    /// </summary>
    public async Task<bool> SyncThemeWithLicenseAsync()
    {
        try
        {
            var res = await LicenseService.RefreshAsync(_state);
            string? hash = res.Status != LicenseStatus.NotActivated && res.Local is not null
                ? res.Local.LicenseHash
                : null;
            return await ThemeService.SyncAsync(hash);
        }
        catch (Exception ex)
        {
            Log.Warn("同步主题色激活状态失败", ex);
            ThemeService.Lock();
            return false;
        }
    }

    private async Task SyncThemeAtStartupAsync()
    {
        try
        {
            var before = ThemeService.IsUnlocked;
            var now = await SyncThemeWithLicenseAsync();
            if (now != before)
            {
                // 主题色状态变化（首次解锁 / 失效锁定）：重建当前页与缓存，确保用新强调色绘制。
                DispatcherQueue.TryEnqueue(async () => await ReloadAfterThemeChangeAsync(""));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("启动时同步主题色失败", ex);
        }
    }

    /// <summary>启动时依次检查：服务器公告/协议更新 → 自动检查更新。均受设置里的默认开启开关控制，失败只记日志不打扰启动。</summary>
    private async Task RunStartupNoticesAndUpdatesAsync()
    {
        if (_startupChecksStarted) return;
        _startupChecksStarted = true;
        try
        {
            if (_state.Settings.ShowServerNotices) await CheckServerNoticesAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("启动时检查服务器公告失败", ex);
        }
        try
        {
            if (_state.Settings.AutoCheckUpdates) await CheckStartupUpdateAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("启动时自动检查更新失败", ex);
        }
    }

    private async Task CheckServerNoticesAsync()
    {
        if (!_state.MlAuth.IsSignedIn || _startupPromptActive) return;
        _startupPromptActive = true;
        try
        {
            var notices = await _state.Notices.GetPendingAsync();
            foreach (var notice in notices)
            {
                if (!_state.MlAuth.IsSignedIn) break;
                var isAgreement = notice.Type == "agreement";
                var content = new StackPanel { Spacing = 12, MaxWidth = 540 };
                var body = new TextBlock { Text = string.IsNullOrWhiteSpace(notice.Body) ? notice.Title : notice.Body, TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
                content.Children.Add(new ScrollViewer { Content = body, MaxHeight = 340, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
                if (isAgreement)
                {
                    var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    links.Children.Add(new HyperlinkButton { Content = "查看《用户服务协议》", NavigateUri = new Uri("https://www.miclauncher.cn/terms") });
                    links.Children.Add(new HyperlinkButton { Content = "查看《隐私政策》", NavigateUri = new Uri("https://www.miclauncher.cn/privacy") });
                    content.Children.Add(links);
                }
                var dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = string.IsNullOrWhiteSpace(notice.Title) ? (isAgreement ? "用户协议与隐私政策更新" : "MicLauncher 公告") : notice.Title,
                    Content = content,
                    DefaultButton = ContentDialogButton.Primary
                };
                if (isAgreement)
                {
                    dialog.PrimaryButtonText = "同意并继续";
                    dialog.CloseButtonText = "拒绝并退出账号";
                }
                else
                {
                    dialog.PrimaryButtonText = "我知道了";
                }
                var result = await dialog.ShowAsync();
                if (isAgreement)
                {
                    if (result == ContentDialogResult.Primary)
                    {
                        var ok = await _state.Notices.AgreeAsync(notice.Key);
                        if (!ok)
                        {
                            await ShowMessageAsync("暂时无法记录同意", "服务器暂时不可用，未能记录你对新版协议的同意。请检查网络后重新启动 MicLauncher 再试。", "知道了");
                            return;
                        }
                        Log.Info($"已同意协议更新：{notice.Key}（terms={notice.TermsVersion}, privacy={notice.PrivacyVersion}）");
                    }
                    else
                    {
                        await _state.Notices.RejectAsync(notice.Key);
                        await _state.MlAuth.LogoutAsync();
                        Log.Info($"用户拒绝协议更新并退出 MicLauncher 账号：{notice.Key}");
                        Toast("已退出 MicLauncher 账号", "你拒绝了更新后的协议，已退出当前账号登录。重新登录后需先同意新版协议。", ToastKind.Info);
                        return;
                    }
                }
                else
                {
                    if (!await _state.Notices.AcknowledgeAsync(notice.Key))
                        Log.Warn($"公告已读状态回传失败：{notice.Key}");
                }
            }
        }
        finally
        {
            _startupPromptActive = false;
        }
    }

    private async Task CheckStartupUpdateAsync()
    {
        if (_startupPromptActive) return;
        _startupPromptActive = true;
        try
        {
            var info = await _state.Updates.CheckAsync();
            if (info is null) return;
            var skipped = (_state.Settings.SkippedUpdateVersion ?? "").Trim().TrimStart('v', 'V');
            var available = info.Version.Trim().TrimStart('v', 'V');
            if (skipped.Length > 0 && string.Equals(skipped, available, StringComparison.OrdinalIgnoreCase)) return;
            var content = new StackPanel { Spacing = 10, MaxWidth = 560 };
            content.Children.Add(new TextBlock { Text = $"当前版本 v{AppInfo.Version}，发现新版本 v{available}。", TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(info.Notes))
            {
                content.Children.Add(new ScrollViewer
                {
                    Content = new TextBlock { Text = info.Notes.Trim(), TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
                    MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                });
            }
            content.Children.Add(new TextBlock
            {
                Text = "下载并安装：下载完成后关闭 MicLauncher 并运行安装程序。\r\n跳过该版本：以后不再提示这个版本（更新版本仍会提醒）。\r\n暂不安装：本次不更新，下次启动仍会检查。",
                TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Opacity = 0.78, LineHeight = 20
            });
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = $"发现新版本 v{available}",
                Content = content,
                PrimaryButtonText = "下载并安装",
                SecondaryButtonText = "跳过该版本",
                CloseButtonText = "暂不安装",
                DefaultButton = ContentDialogButton.Primary
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Secondary)
            {
                _state.Settings.SkippedUpdateVersion = available;
                _state.Config.Save();
                Log.Info($"用户跳过更新版本：{available}");
                Toast("已跳过该版本", $"v{available} 不再提示；以后发布更新版本时仍会提醒。", ToastKind.Info);
                return;
            }
            if (result == ContentDialogResult.Primary) await DownloadAndInstallUpdateAsync(info);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("启动时检查更新失败", ex);
        }
        finally
        {
            _startupPromptActive = false;
        }
    }

    private async Task DownloadAndInstallUpdateAsync(UpdateInfo info)
    {
        var task = ShowTaskProgress($"正在下载更新 {info.Version}", cancelable: true, "正在准备…");
        var progress = new Progress<InstallProgress>(p =>
        {
            var percent = Math.Clamp((int)Math.Round(p.Fraction * 100), 0, 100);
            task.Report(p.Stage, percent, p.Detail);
        });
        try
        {
            var path = await _state.Updates.DownloadInstallerAsync(info, progress, task.Token);
            task.Complete("更新已下载", Path.GetFileName(path));
            var confirmed = await ConfirmAsync("安装更新",
                $"安装包已下载：{Path.GetFileName(path)}\r\n\r\n继续后将关闭当前启动器并运行安装程序，安装位置会沿用上一次的选择。",
                "关闭并安装");
            if (!confirmed) return;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Log.Info($"已启动更新安装程序：{path}");
            Application.Current.Exit();
        }
        catch (OperationCanceledException)
        {
            task.Hide();
            _state.Updates.CleanupPartial();
            Toast("已取消更新", "已删除未完成的安装包。", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Log.Error("启动时下载更新失败", ex);
            task.Fail($"下载更新失败：{ex.Message}", async () =>
            {
                task.Hide();
                await DownloadAndInstallUpdateAsync(info);
            });
        }
    }

    /// <summary>
    /// 主题色变更后重建页面：清空页面缓存并重新创建当前页（设置页会按 keepSettingsSectionTag 回到「外观」子页）。
    /// 这样新创建的所有控件都会按新主题色资源绘制。
    /// </summary>
    public async Task ReloadAfterThemeChangeAsync(string keepSettingsSectionTag = "")
    {
        if (!_ready) return;
        try
        {
            var key = _currentKey;
            PendingSettingsSectionTag = key == "settings" ? (keepSettingsSectionTag ?? "") : "";
            _pages.Clear();
            ContentFrame.Content = null;
            await NavigateAsync(key);
            UpdateNavSelectionIndicator();
        }
        catch (Exception ex)
        {
            Log.Warn("主题色变更后重建页面失败", ex);
        }
    }

    private void State_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.SelectedAccount) or nameof(AppState.SelectedVersion)
            or nameof(AppState.CurrentJava))
        {
            UpdatePaneAccount();
            if (e.PropertyName == nameof(AppState.SelectedAccount)) WatchAccount();
        }
    }

    private void WatchAccount()
    {
        if (_watchedAccount is not null) _watchedAccount.PropertyChanged -= Account_PropertyChanged;
        _watchedAccount = _state.SelectedAccount;
        if (_watchedAccount is not null) _watchedAccount.PropertyChanged += Account_PropertyChanged;
    }

    private void Account_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        => UpdatePaneAccount();

    /// <summary>
    /// 侧栏最上方账户区：显示当前登录的 MicLauncher 账户（不再显示 MC 账户）。
    /// 已登录：名称 = DisplayName（非空）否则 Email；第二行 = Email；头像 = AvatarUrl（远程加载，失败回退 initials）。
    /// 未登录：名称「未登录」、第二行提示登录。点击仍进入账户页。
    /// </summary>
    private void UpdatePaneAccount()
    {
        try
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                DispatcherQueue.TryEnqueue(UpdatePaneAccount);
                return;
            }
            var auth = _state.MlAuth;
            if (auth.IsSignedIn)
            {
                var email = auth.Email;
                var display = !string.IsNullOrWhiteSpace(auth.DisplayName) ? auth.DisplayName.Trim() : email;
                PaneAccountName.Text = display;
                PaneAccountKind.Text = email;
                PaneAvatar.DisplayName = display;
                PaneAvatar.ProfilePicture = null;

                var raw = (auth.AvatarUrl ?? "").Trim();
                if (raw.Length > 0)
                {
                    var uriText = raw.StartsWith("//", StringComparison.Ordinal) ? "https:" + raw
                        : raw.StartsWith("/", StringComparison.Ordinal) ? "https://auth.miclauncher.cn" + raw
                        : raw;
                    if (Uri.TryCreate(uriText, UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    {
                        try
                        {
                            var bmp = new BitmapImage { UriSource = uri };
                            bmp.ImageFailed += (_, _) =>
                            {
                                if (ReferenceEquals(PaneAvatar.ProfilePicture, bmp))
                                {
                                    PaneAvatar.ProfilePicture = null;
                                    PaneAvatar.DisplayName = display;
                                }
                            };
                            PaneAvatar.ProfilePicture = bmp;
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("加载侧栏账户头像失败", ex);
                        }
                    }
                }
                ToolTipService.SetToolTip(AccountCardButton, "MicLauncher 账户：" + email);
            }
            else
            {
                PaneAccountName.Text = "未登录";
                PaneAccountKind.Text = "点击此处登录 MicLauncher 账户";
                PaneAvatar.DisplayName = "未登录";
                PaneAvatar.ProfilePicture = null;
                ToolTipService.SetToolTip(AccountCardButton, "登录 MicLauncher 账户");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("刷新侧栏账户信息失败", ex);
        }
    }

    public Task NavigateToAsync(string key)
    {
        // 外部跳转（例如启动流程要求先登录账户）也遵守"导航中排队"的规则。
        if (_navigating)
        {
            _pendingNavigation = key;
            return Task.CompletedTask;
        }
        return NavigateAsync(key);
    }

    private async Task NavigateAsync(string key)
    {
        if (!_ready) return;
        if (_currentKey == key && ContentFrame.Content is not null)
        {
            // 已经在目标页：用户排队的其它跳转不应该再被这条"原地"请求覆盖掉。
            _pendingNavigation = null;
            SyncNavSelection(key);
            // 重新点击当前页也刷新一次。页面是缓存复用的，否则外部改动
            //（例如在资源管理器里手删版本目录）永远看不到。
            if (ContentFrame.Content is IRefreshablePage current)
            {
                StartPageRefresh(key, current);
            }
            return;
        }

        IRefreshablePage? toRefresh = null;
        _navigating = true;
        try
        {
            if (!_pages.TryGetValue(key, out var page))
            {
                page = key switch
                {
                    "versions" => new VersionsPage(),
                    "servers" => new ServersPage(),
                    "download" => new DownloadPage(),
                    "downloads" => new TasksPage(),
                    "accounts" => new AccountsPage(),
                    "settings" => new SettingsPage(),
                    _ => new HomePage()
                };
                _pages[key] = page;
            }

            // 先把页面换上去，再做可能耗时较久的刷新。
            // 反过来的话，导航高亮已经移走、内容却还停在上一个页面——用户看到的就是“点了没反应”。
            if (!ReferenceEquals(ContentFrame.Content, page)) ContentFrame.Content = page;
            _currentKey = key;
            SyncNavSelection(key);
            toRefresh = page as IRefreshablePage;
        }
        finally
        {
            _navigating = false;
        }

        // 页面刷新（版本清单、服务器目录、激活校验等网络请求）放到后台进行，不阻塞切换页面：
        // 以前在这里 await OnShownAsync，慢网络时 _navigating 长时间为 true，用户点其它侧栏项只会排进
        // _pendingNavigation 而不切换 —— 表现为“卡死 / 切换无反应”。现在先完成切页，再异步刷新。
        if (toRefresh is not null) StartPageRefresh(key, toRefresh);

        // 刷新期间用户又点了别的导航项：等当前导航收尾后，再补上最后一次请求。
        var pending = _pendingNavigation;
        _pendingNavigation = null;
        if (!string.IsNullOrEmpty(pending) && pending != _currentKey)
            await NavigateAsync(pending);
    }

    /// <summary>
    /// 在后台启动页面的数据刷新（不阻塞导航）。同一页面实例已有刷新在进行时跳过，避免慢网络下重复请求；
    /// 主题色变更重建页面后是新实例，会照常刷新（旧实例的收尾不会误删新实例的刷新标记）。
    /// </summary>
    private void StartPageRefresh(string key, IRefreshablePage page)
    {
        if (_refreshingPages.TryGetValue(key, out var running) && ReferenceEquals(running, page)) return;
        _refreshingPages[key] = page;
        _ = RunPageRefreshAsync(key, page);
    }

    private async Task RunPageRefreshAsync(string key, IRefreshablePage page)
    {
        try
        {
            await page.OnShownAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"页面 {key} 刷新失败", ex);
            if (_currentKey == key && ReferenceEquals(ContentFrame.Content, page))
                Toast("页面加载失败", ex.Message, ToastKind.Error);
        }
        finally
        {
            if (_refreshingPages.TryGetValue(key, out var current) && ReferenceEquals(current, page))
                _refreshingPages.Remove(key);
        }
    }

    private void SyncNavSelection(string key)
    {
        if (NavView.SelectedItem is NavigationViewItem current && current.Tag as string == key) return;
        // 回写选中项会再次触发 SelectionChanged，这里标记一下，避免把它误当成用户点击
        // 而覆盖掉用户刚点的目标。
        _syncingSelection = true;
        try
        {
            foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
            {
                if (item.Tag as string == key)
                {
                    NavView.SelectedItem = item;
                    DispatcherQueue.TryEnqueue(UpdateNavSelectionIndicator);
                    return;
                }
            }
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private async void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_ready) return;
        if (args.SelectedItemContainer is not NavigationViewItem item || item.Tag is not string key) return;
        if (_syncingSelection || key == _currentKey) return;

        // 导航进行中时不要丢弃这次点击（否则高亮停在新项、内容留在上一页），
        // 记下来，等当前导航结束后切过去。
        if (_navigating)
        {
            _pendingNavigation = key;
            return;
        }

        await NavigateAsync(key);
    }

    private async void AccountCard_Click(object sender, RoutedEventArgs e)
    {
        await NavigateToAsync("accounts");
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
            Toast("无法打开日志目录", ex.Message, ToastKind.Error);
        }
    }

    public void MinimizeAfterLaunch()
    {
        if (!_state.Settings.HideAfterLaunch) return;
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
        }
        catch { }
    }

    // ---------------- 任务列表 ----------------
    // 下载 / 安装 / 启动任务统一进入 AppState.Tasks 的任务列表（显示在「下载游戏」页），
    // 不再是右下角那张全局唯一的任务卡：旧实现开新任务会取消旧任务，且旧任务的
    // Hide() 会把新卡片拆掉。现在任务彼此独立，可并发。
    public TaskProgressHandle ShowTaskProgress(string title, bool cancelable, string initialStatus)
        => _state.Tasks.Start(title, cancelable, initialStatus);

    // ---------------- Search ----------------
    private static readonly string[] PageNames = { "主页", "版本管理", "服务器", "下载游戏", "任务列表", "账户", "设置" };

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var query = sender.Text.Trim();
        if (query.Length == 0)
        {
            sender.ItemsSource = null;
            return;
        }

        var items = PageNames.Where(x => x.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        items.AddRange(_state.InstalledVersions
            .Where(x => x.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        x.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(5)
            .Select(x => x.DisplayName));
        sender.ItemsSource = items.Distinct().ToList();
    }

    private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (query.Length == 0) return;
        var version = _state.InstalledVersions.FirstOrDefault(x =>
            x.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            x.Id.Contains(query, StringComparison.OrdinalIgnoreCase));
        var page = query switch
        {
            "主页" => "home",
            "版本管理" => "versions",
            "服务器" => "servers",
            "下载游戏" => "download",
            "下载列表" => "downloads",
            "任务列表" => "downloads",
            "账户" => "accounts",
            "设置" => "settings",
            _ => version is not null ? "versions" : ""
        };
        if (page.Length == 0) return;
        sender.Text = "";
        await NavigateToAsync(page);
        if (version is not null && _pages.TryGetValue("versions", out var pageView) &&
            pageView is VersionsPage versionsPage)
            versionsPage.SelectVersion(version.Id);
    }

    private async Task PromptGameDirectoryAsync()
    {
        var defaultDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        var pathBox = new TextBox
        {
            Text = _state.Settings.GameDirectory,
            PlaceholderText = @"例如 C:\Users\你的名字\AppData\Roaming\.minecraft",
            FontSize = 12
        };
        var error = new TextBlock
        {
            Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var browse = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
        var pathRow = new Grid { ColumnSpacing = 8 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.Children.Add(pathBox);
        Grid.SetColumn(browse, 1);
        pathRow.Children.Add(browse);

        var panel = new StackPanel { Spacing = 10, MinWidth = 470 };
        panel.Children.Add(new TextBlock
        {
            Text = "MicLauncher 需要一个文件夹来存放游戏版本、资源与存档。你可以选择现有的 .minecraft 目录，或创建一个新的目录。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(pathRow);
        panel.Children.Add(error);
        panel.Children.Add(new TextBlock
        {
            Text = "此设置之后可以随时在“设置 → 游戏目录”中修改。",
            FontSize = 10.5,
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
        });

        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) pathBox.Text = folder.Path;
            }
            catch (Exception ex)
            {
                error.Text = "无法打开文件夹选择器：" + ex.Message;
                error.Visibility = Visibility.Visible;
            }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "选择游戏目录",
            Content = panel,
            PrimaryButtonText = "使用此目录",
            SecondaryButtonText = "使用默认目录",
            CloseButtonText = "稍后设置",
            DefaultButton = ContentDialogButton.Primary
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var path = pathBox.Text.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(path))
            {
                error.Text = "请选择一个有效的文件夹。";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            try
            {
                Directory.CreateDirectory(path);
                _state.Settings.GameDirectory = path;
            }
            catch (Exception ex)
            {
                error.Text = "无法使用该目录：" + ex.Message;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };
        dialog.SecondaryButtonClick += (_, _) =>
        {
            _state.Settings.GameDirectory = defaultDir;
            try { Directory.CreateDirectory(defaultDir); } catch { }
        };

        await dialog.ShowAsync();
        _state.Settings.GameDirectoryConfigured = true;
        _state.Config.Save();
        await _state.RefreshVersionsAsync();
    }

    // ---------------- Dialogs ----------------
    public async Task<bool> ConfirmAsync(string title, string message, string primaryText = "确定", bool danger = false)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
            PrimaryButtonText = primaryText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message, string buttonText = "知道了")
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
            CloseButtonText = buttonText,
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowAsync();
    }

    public void Toast(string title, string message, ToastKind kind = ToastKind.Info)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => Toast(title, message, kind));
            return;
        }

        var bar = new InfoBar
        {
            Severity = kind switch
            {
                ToastKind.Success => InfoBarSeverity.Success,
                ToastKind.Error => InfoBarSeverity.Error,
                _ => InfoBarSeverity.Informational
            },
            Title = title,
            Message = message,
            IsOpen = true,
            IsClosable = true,
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        ToastPanel.Children.Add(bar);
        bar.CloseButtonClick += (_, _) => ToastPanel.Children.Remove(bar);
        _ = DismissToastAsync(bar);
    }

    private async Task DismissToastAsync(InfoBar bar)
    {
        await Task.Delay(4500);
        if (!ToastPanel.Children.Contains(bar)) return;
        if (DispatcherQueue.HasThreadAccess)
        {
            bar.IsOpen = false;
            ToastPanel.Children.Remove(bar);
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                bar.IsOpen = false;
                ToastPanel.Children.Remove(bar);
            });
        }
    }
}
