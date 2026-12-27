using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MicLauncher.Services;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using WinRT.Interop;
using Colors = Microsoft.UI.Colors;
using VirtualKey = Windows.System.VirtualKey;

namespace MicLauncher.Views;

/// <summary>
/// WinUI 原生游戏内悬浮面板（独立伴生进程，MicLauncher.exe --overlay）。
/// 无边框置顶窗口由全局热键显隐；不注入游戏进程。关闭/隐藏面板不会停止音乐播放。
/// </summary>
public sealed partial class OverlayWindow : Window
{
    private const int HotkeyId = 1;
    private const int DefaultWidth = 900;
    private const int DefaultHeight = 600;

    private readonly OverlayLaunchContext _ctx;
    private IntPtr _hwnd;
    private IntPtr _gameHwnd;
    private Process? _gameProcess;
    private readonly OverlayNative.SubclassProc _subclassProc;
    private readonly DispatcherQueueTimer _timer;
    private bool _hotkeyRegistered;
    private string _hotkeyText = "Shift+Tab";
    private bool _visible;
    private bool _allowClose;
    private bool _closing;
    private DateTime _forceForegroundUntil = DateTime.MinValue;

    // 音乐播放宿主属于 Overlay 窗口本身：窗口隐藏后 player 继续播放，直到 Overlay 进程退出。
    private readonly MediaPlayer _player = new();
    private readonly NetEaseMusicClient _music = new();
    private readonly List<NetEaseTrack> _searchResults = new();
    private readonly List<NetEaseTrack> _queue = new();
    private int _queueIndex = -1;
    private NetEaseTrack? _currentTrack;
    private double _durationSeconds;
    private bool _suppressProgressEvent;
    private bool _searching;
    private bool _qrDialogOpen;
    private bool _suppressMusicSelection;
    private CancellationTokenSource? _playCts;

    public OverlayWindow(OverlayLaunchContext context)
    {
        _ctx = context;
        InitializeComponent();
        _subclassProc = HotkeySubclassProc;
        _hwnd = WindowNative.GetWindowHandle(this);
        ConfigureWindow();

        _player.AudioCategory = MediaPlayerAudioCategory.Media;
        _player.AutoPlay = false;
        _player.Volume = 0.7;
        _player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(OnMediaOpened);
        _player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() => _ = OnMediaEndedAsync());
        _player.MediaFailed += (_, args) => DispatcherQueue.TryEnqueue(() => OnMediaFailed(args));
        _player.PlaybackSession.PlaybackStateChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdatePlaybackUi);

        try
        {
            var stored = NetEaseCookieStore.Load();
            if (!string.IsNullOrWhiteSpace(stored)) _music.ImportCookieJson(stored);
        }
        catch (Exception ex)
        {
            Log.Warn("读取网易云音乐登录凭据失败", ex);
        }

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();

        RootGrid.Loaded += RootGrid_Loaded;
        Closed += OverlayWindow_Closed;
        UpdateHotkeyUi();
    }

    // ------------------------------------------------------------------ 窗口 / 热键

    private void ConfigureWindow()
    {
        try
        {
            // 原生桌面亚克力 + XAML 半透明暗遮罩：覆盖在游戏上方，保留模糊的游戏背景。
            // 旧系统不支持桌面亚克力时退回不透明深色，保证内容可读。
            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            else
            {
                RootGrid.Background = new SolidColorBrush(ColorHelper.FromArgb(255, 0x0A, 0x0E, 0x15));
            }
            var presenter = OverlappedPresenter.CreateForToolWindow();
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(false, false);
            AppWindow.SetPresenter(presenter);
            ExtendsContentIntoTitleBar = true;
            AppWindow.Title = "MicLauncher 悬浮面板";
            // 先放在屏幕外，避免进程启动时在桌面闪过一下；RootGrid.Loaded 后保持隐藏。
            AppWindow.MoveAndResize(new RectInt32(-32000, -32000, DefaultWidth, DefaultHeight));
            AppWindow.Closing += OverlayWindow_Closing;

            // 始终作为隐藏任务栏 / Alt+Tab 的置顶工具窗口，且只在游戏启动后存在。
            OverlayNative.MakeToolWindowTopMost(_hwnd);
            OverlayNative.SetWindowSubclass(_hwnd, _subclassProc, new UIntPtr(1), IntPtr.Zero);
            RegisterGlobalHotkey();
        }
        catch (Exception ex)
        {
            Log.Warn("悬浮面板窗口初始化失败", ex);
        }
    }

    private void RegisterGlobalHotkey()
    {
        var candidates = new (uint Mods, uint Vk, string Text)[]
        {
            (OverlayNative.ModShift, OverlayNative.VkTab, "Shift+Tab"),
            (OverlayNative.ModControl | OverlayNative.ModShift, OverlayNative.VkTab, "Ctrl+Shift+Tab"),
            (OverlayNative.ModAlt | OverlayNative.ModShift, OverlayNative.VkTab, "Alt+Shift+Tab"),
            (0, 0x78, "F9")
        };
        foreach (var (mods, vk, text) in candidates)
        {
            if (OverlayNative.RegisterHotKey(_hwnd, HotkeyId, mods | OverlayNative.ModNoRepeat, vk))
            {
                _hotkeyRegistered = true;
                _hotkeyText = text;
                Log.Info($"悬浮面板热键已注册：{text}");
                return;
            }
        }
        Log.Warn("悬浮面板热键注册失败（Shift+Tab 等均被占用）");
    }

    private void UpdateHotkeyUi()
    {
        HotkeyHintText.Text = _hotkeyRegistered ? $"按 {_hotkeyText} 打开 / 隐藏" : "热键不可用（可能被其他悬浮层占用）";
        FooterStatusText.Text = $"MicLauncher {AppInfo.Version} · 悬浮面板 · {(_hotkeyRegistered ? _hotkeyText : "热键不可用")}";
    }

    private IntPtr HotkeySubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (msg == OverlayNative.WmHotkey && wParam.ToInt64() == HotkeyId)
        {
            DispatcherQueue.TryEnqueue(TogglePanel);
            return IntPtr.Zero;
        }
        return OverlayNative.DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyContext();
        UpdateMusicAccountUi();
        UpdatePlaybackUi();
        UpdateElapsed();
        _ = RefreshNetEaseAccountAsync();
        // 启动后先隐藏；用户按热键才显示。
        OverlayNative.ShowWindow(_hwnd, OverlayNative.SwHide);
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HidePanel();
            e.Handled = true;
        }
    }

    private void HidePanel_Click(object sender, RoutedEventArgs e) => HidePanel();

    private void HidePanel()
    {
        _visible = false;
        if (_hwnd != IntPtr.Zero) OverlayNative.ShowWindow(_hwnd, OverlayNative.SwHide);
        if (_gameHwnd != IntPtr.Zero && OverlayNative.IsWindow(_gameHwnd)) OverlayNative.SetForegroundWindow(_gameHwnd);
        Log.Info("悬浮面板已隐藏（音乐继续播放）");
    }

    private void ShowPanel()
    {
        if (_closing) return;
        if (_gameHwnd == IntPtr.Zero) _gameHwnd = OverlayNative.FindGameWindow(_ctx.GamePid);
        PositionPanel();
        OverlayNative.ShowWindow(_hwnd, OverlayNative.ShowNormal);
        Activate();
        OverlayNative.SetForegroundWindow(_hwnd);
        OverlayNative.SetWindowPos(_hwnd, OverlayNative.HwndTopMost, 0, 0, 0, 0,
            OverlayNative.SwpNoMove | OverlayNative.SwpNoSize | OverlayNative.SwpNoActivate | OverlayNative.SwpShowWindow);
        _forceForegroundUntil = DateTime.UtcNow.AddSeconds(1.5);
        _visible = true;
        UpdateElapsed();
        UpdateProgressUi();
        RootGrid.Focus(FocusState.Programmatic);
        Log.Info("悬浮面板已打开");
    }

    private void TogglePanel()
    {
        if (_visible) HidePanel();
        else ShowPanel();
    }

    private void PositionPanel()
    {
        var x = 0;
        var y = 0;
        var w = DefaultWidth;
        var h = DefaultHeight;
        if (_gameHwnd != IntPtr.Zero && OverlayNative.TryGetClientRectOnScreen(_gameHwnd, out var client))
        {
            // Steam 式覆盖层：铺满整个游戏客户区（窗口化 / 无边框全屏）。
            x = client.Left;
            y = client.Top;
            w = client.Width;
            h = client.Height;
        }
        else
        {
            try
            {
                var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                var work = display.WorkArea;
                w = work.Width;
                h = work.Height;
                x = work.X;
                y = work.Y;
            }
            catch
            {
                w = DefaultWidth;
                h = DefaultHeight;
            }
        }
        try { AppWindow.MoveAndResize(new RectInt32(x, y, w, h)); } catch (Exception ex) { Log.Warn("移动悬浮面板失败", ex); }
    }

    private bool IsGameProcessAlive()
    {
        if (_gameProcess is null)
        {
            try { _gameProcess = Process.GetProcessById(_ctx.GamePid); }
            catch { return false; }
        }
        try { return !_gameProcess.HasExited; }
        catch { return false; }
    }

    private void OnTimerTick()
    {
        if (_closing) return;
        try
        {
            if (!IsGameProcessAlive())
            {
                CloseOverlay("游戏进程已退出");
                return;
            }
            if (_gameHwnd == IntPtr.Zero || !OverlayNative.IsWindow(_gameHwnd))
                _gameHwnd = OverlayNative.FindGameWindow(_ctx.GamePid);
            if (_visible && _gameHwnd != IntPtr.Zero)
            {
                var fg = OverlayNative.GetForegroundWindow();
                PositionPanel();
                if (fg != _hwnd && fg != _gameHwnd)
                {
                    HidePanel();
                }
                else if (fg == _gameHwnd && DateTime.UtcNow < _forceForegroundUntil)
                {
                    OverlayNative.SetForegroundWindow(_hwnd);
                }
            }
            UpdateElapsed();
            if (_visible) UpdateProgressUi();
        }
        catch (Exception ex)
        {
            Log.Warn("悬浮面板定时检查失败", ex);
        }
    }

    private void OverlayWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowClose)
        {
            // Alt+F4 / 系统关闭：只隐藏面板，音乐继续播放。
            args.Cancel = true;
            HidePanel();
        }
    }

    private void OverlayWindow_Closed(object sender, WindowEventArgs args)
    {
        _closing = true;
        try { _timer.Stop(); } catch { }
        if (_hotkeyRegistered)
        {
            OverlayNative.UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }
        try { OverlayNative.RemoveWindowSubclass(_hwnd, _subclassProc, new UIntPtr(1)); } catch { }
        try
        {
            _playCts?.Cancel();
            _player.Pause();
            _player.Dispose();
        }
        catch { }
        try { Application.Current.Exit(); } catch { }
    }

    private void CloseOverlay(string reason)
    {
        if (_closing) return;
        Log.Info($"悬浮面板关闭：{reason}");
        _closing = true;
        _allowClose = true;
        try { _timer.Stop(); } catch { }
        try { Close(); } catch (Exception ex) { Log.Warn("关闭悬浮面板失败", ex); }
    }

    // ------------------------------------------------------------------ 概览页面

    private void ApplyContext()
    {
        var mlName = string.IsNullOrWhiteSpace(_ctx.MlName) ? _ctx.MlEmail : _ctx.MlName;
        MlInitialText.Text = string.IsNullOrWhiteSpace(mlName) ? "M" : mlName[..1].ToUpperInvariant();
        MlNameText.Text = _ctx.MlSignedIn ? (string.IsNullOrWhiteSpace(mlName) ? "MicLauncher 用户" : mlName) : "未登录";
        MlEmailText.Text = _ctx.MlSignedIn ? _ctx.MlEmail : "可在启动器中登录";
        McNameText.Text = string.IsNullOrWhiteSpace(_ctx.McName) ? "未选择" : _ctx.McName;
        McKindText.Text = string.IsNullOrWhiteSpace(_ctx.McKind) ? "—" : _ctx.McKind;
        GameVersionText.Text = string.IsNullOrWhiteSpace(_ctx.VersionDisplay) ? "Minecraft" : _ctx.VersionDisplay;
        ServerNameText.Text = string.IsNullOrWhiteSpace(_ctx.ServerName) ? "单人游戏 / 未指定服务器" : _ctx.ServerName;
        ServerLabelText.Text = _ctx.ServerLabel;
        ServerAddressText.Text = _ctx.ServerAddress;
        OpenLogButton.IsEnabled = !string.IsNullOrWhiteSpace(_ctx.LogPath) && File.Exists(_ctx.LogPath);
        QuickActionStatusText.Text = "";
        UpdateHotkeyUi();
        ShowSection(music: false);
    }

    private void UpdateElapsed()
    {
        try
        {
            var elapsed = DateTimeOffset.UtcNow - _ctx.StartedAt;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            ElapsedText.Text = $"已运行 {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }
        catch
        {
            // 忽略时间显示异常
        }
    }

    private bool _syncingNavSelection;

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNavSelection) return;
        var tag = (args.SelectedItemContainer as NavigationViewItem)?.Tag as string;
        if (tag == "music") ShowSection(music: true);
        else if (tag == "overview") ShowSection(music: false);
    }

    private void ShowSection(bool music)
    {
        OverviewPane.Visibility = music ? Visibility.Collapsed : Visibility.Visible;
        MusicPane.Visibility = music ? Visibility.Visible : Visibility.Collapsed;
        var want = music ? MusicNavItem : OverviewNavItem;
        if (!ReferenceEquals(NavView.SelectedItem, want))
        {
            _syncingNavSelection = true;
            NavView.SelectedItem = want;
            _syncingNavSelection = false;
        }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private void OpenWebsite_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.miclauncher.cn");
    private void OpenAccount_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.miclauncher.cn/account");

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_ctx.LogPath) || !File.Exists(_ctx.LogPath))
            {
                QuickActionStatusText.Text = "游戏日志尚未生成。";
                return;
            }
            Process.Start(new ProcessStartInfo(_ctx.LogPath) { UseShellExecute = true });
            QuickActionStatusText.Text = "已打开游戏日志。";
        }
        catch (Exception ex)
        {
            QuickActionStatusText.Text = "打开日志失败：" + ex.Message;
        }
    }

    private void CopyServerAddress_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_ctx.ServerAddress))
        {
            QuickActionStatusText.Text = "当前没有可复制的服务器地址。";
            return;
        }
        try
        {
            var package = new DataPackage();
            package.SetText(_ctx.ServerAddress);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            QuickActionStatusText.Text = "已复制服务器地址：" + _ctx.ServerAddress;
        }
        catch (Exception ex)
        {
            QuickActionStatusText.Text = "复制失败：" + ex.Message;
        }
    }

    // ------------------------------------------------------------------ 网易云音乐

    private void UpdateMusicAccountUi()
    {
        if (_music.IsLoggedIn)
        {
            MusicLoginButton.Content = "退出登录";
            if (MusicAccountText.Text is "" or "未登录" or "已登录") MusicAccountText.Text = "已登录";
        }
        else
        {
            MusicLoginButton.Content = "扫码登录";
            MusicAccountText.Text = "未登录";
        }
    }

    private async Task RefreshNetEaseAccountAsync()
    {
        if (!_music.IsLoggedIn)
        {
            UpdateMusicAccountUi();
            return;
        }
        try
        {
            var account = await _music.GetAccountAsync();
            if (account is not null && !string.IsNullOrWhiteSpace(account.Nickname))
            {
                MusicAccountText.Text = account.Nickname;
            }
            else
            {
                MusicAccountText.Text = "已登录";
            }
        }
        catch (Exception ex)
        {
            Log.Warn("获取网易云账号信息失败", ex);
            MusicAccountText.Text = "已登录";
        }
        UpdateMusicAccountUi();
    }

    private async void MusicLoginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_music.IsLoggedIn)
        {
            await LogoutNetEaseAsync();
            return;
        }
        await ShowQrLoginDialogAsync();
    }

    private async Task LogoutNetEaseAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = ElementTheme.Dark,
            Title = "退出网易云音乐账号",
            Content = new TextBlock { Text = "退出后需要重新扫码登录；当前播放不会被中断。", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "退出登录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            _music.ImportCookieJson("{}");
            NetEaseCookieStore.Clear();
        }
        catch (Exception ex)
        {
            Log.Warn("退出网易云登录失败", ex);
        }
        MusicAccountText.Text = "未登录";
        UpdateMusicAccountUi();
        MusicStatusText.Text = "已退出网易云音乐账号（可继续以访客身份试听）。";
    }

    private async Task ShowQrLoginDialogAsync()
    {
        if (_qrDialogOpen) return;
        _qrDialogOpen = true;
        CancellationTokenSource? cts = null;
        DispatcherQueueTimer? timer = null;
        try
        {
            MusicStatusText.Text = "正在生成登录二维码…";
            NetEaseQrLogin session;
            try
            {
                session = await _music.CreateQrLoginAsync();
            }
            catch (Exception ex)
            {
                MusicStatusText.Text = "生成二维码失败：" + ex.Message;
                return;
            }

            var qrImage = new Image { Width = 210, Height = 210, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
            var status = new TextBlock
            {
                Text = "请用网易云音乐 App 扫一扫登录",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var panel = new StackPanel { Spacing = 10, Width = 250, HorizontalAlignment = HorizontalAlignment.Center };
            panel.Children.Add(qrImage);
            panel.Children.Add(status);
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = ElementTheme.Dark,
                Title = "网易云音乐扫码登录",
                Content = panel,
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close
            };

            try
            {
                qrImage.Source = await RenderQrAsync(session.Url);
            }
            catch (Exception ex)
            {
                status.Text = "二维码渲染失败：" + ex.Message + "\n可关闭后重试，或复制链接在浏览器中登录：\n" + session.Url;
            }

            cts = new CancellationTokenSource();
            var token = cts.Token;
            var confirmed = false;
            var stopping = false;
            var failures = 0;
            timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2);
            timer.Tick += async (_, _) =>
            {
                if (stopping) return;
                stopping = true;
                try
                {
                    var result = await _music.PollQrLoginAsync(session.Key, token);
                    if (result.Code == 803)
                    {
                        confirmed = true;
                        timer!.Stop();
                        try
                        {
                            NetEaseCookieStore.Save(_music.ExportCookieJson());
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("保存网易云登录凭据失败", ex);
                        }
                        dialog.Hide();
                        return;
                    }
                    if (result.Code == 800)
                    {
                        status.Text = "二维码已过期，请关闭后重新点击「扫码登录」。";
                        timer!.Stop();
                        return;
                    }
                    if (result.Code == 802)
                    {
                        status.Text = "已扫码，请在手机上确认登录…";
                        return;
                    }
                    status.Text = "等待扫码…";
                    failures = 0;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    failures++;
                    status.Text = $"轮询登录状态失败（{failures}/3）：{ex.Message}";
                    if (failures >= 3) timer!.Stop();
                }
                finally
                {
                    stopping = false;
                }
            };
            timer.Start();
            try
            {
                await dialog.ShowAsync();
            }
            finally
            {
                timer.Stop();
                cts.Cancel();
            }

            if (confirmed)
            {
                MusicStatusText.Text = "网易云音乐登录成功，正在读取账号信息…";
                await RefreshNetEaseAccountAsync();
                MusicStatusText.Text = "已登录网易云音乐，可以搜索并播放歌曲了。";
            }
            else if (!_music.IsLoggedIn)
            {
                MusicStatusText.Text = "尚未完成登录；可重新点击「扫码登录」。";
            }
        }
        catch (Exception ex)
        {
            Log.Warn("网易云扫码登录失败", ex);
            MusicStatusText.Text = "扫码登录失败：" + ex.Message;
        }
        finally
        {
            timer?.Stop();
            cts?.Cancel();
            cts?.Dispose();
            _qrDialogOpen = false;
        }
    }

    private static async Task<ImageSource> RenderQrAsync(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        var png = qr.GetGraphic(8);
        var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        ras.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(ras);
        return bitmap;
    }

    private async void MusicSearchButton_Click(object sender, RoutedEventArgs e) => await SearchMusicAsync();

    private async void MusicSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SearchMusicAsync();
        }
    }

    private async Task SearchMusicAsync()
    {
        if (_searching) return;
        var keyword = (MusicSearchBox.Text ?? "").Trim();
        if (keyword.Length == 0)
        {
            MusicStatusText.Text = "请输入要搜索的歌曲、歌手或专辑。";
            return;
        }
        _searching = true;
        MusicSearchButton.IsEnabled = false;
        MusicStatusText.Text = $"正在搜索「{keyword}」…";
        MusicEmptyHint.Text = "正在搜索…";
        MusicEmptyHint.Visibility = Visibility.Visible;
        MusicResultsList.Items.Clear();
        try
        {
            var list = await _music.SearchSongsAsync(keyword, 30);
            _searchResults.Clear();
            _searchResults.AddRange(list);
            PopulateMusicResults();
            if (list.Count == 0) MusicEmptyHint.Text = $"没有找到与「{keyword}」相关的歌曲。";
            MusicStatusText.Text = list.Count == 0 ? $"没有找到与「{keyword}」相关的歌曲。" : $"找到 {list.Count} 首歌，点击任意结果即可播放。";
        }
        catch (Exception ex)
        {
            MusicStatusText.Text = "搜索失败：" + ex.Message;
            MusicEmptyHint.Text = "搜索失败，请稍后重试。";
            MusicEmptyHint.Visibility = Visibility.Visible;
        }
        finally
        {
            _searching = false;
            MusicSearchButton.IsEnabled = true;
        }
    }

    private void PopulateMusicResults()
    {
        MusicResultsList.Items.Clear();
        foreach (var track in _searchResults)
        {
            var title = new TextBlock
            {
                Text = track.Name,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var sub = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(track.Album) ? track.Artists : $"{track.Artists} · {track.Album}",
                FontSize = 10.5,
                Opacity = 0.65,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var time = new TextBlock
            {
                Text = FormatTime(track.DurationMs / 1000.0),
                FontSize = 10.5,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 4, 0)
            };
            var text = new StackPanel { Spacing = 1 };
            text.Children.Add(title);
            text.Children.Add(sub);
            var grid = new Grid { ColumnSpacing = 4, Padding = new Thickness(4, 4, 4, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(text);
            Grid.SetColumn(time, 1);
            grid.Children.Add(time);
            MusicResultsList.Items.Add(new ListViewItem
            {
                Content = grid,
                Tag = track,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 1, 6, 1)
            });
        }
        MusicEmptyHint.Visibility = _searchResults.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void MusicResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMusicSelection) return;
        if (MusicResultsList.SelectedItem is not ListViewItem { Tag: NetEaseTrack track }) return;
        // 选完就清空选中，保证同一首歌可以再次点击（也避免方向键移动时连续触发）。
        _suppressMusicSelection = true;
        MusicResultsList.SelectedItem = null;
        _suppressMusicSelection = false;
        var index = _searchResults.FindIndex(t => t.Id == track.Id);
        if (index < 0) return;
        _queue.Clear();
        _queue.AddRange(_searchResults);
        _queueIndex = index;
        await PlayQueueItemAsync(index);
    }

    private async Task PlayQueueItemAsync(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        _queueIndex = index;
        var track = _queue[index];
        _playCts?.Cancel();
        _playCts?.Dispose();
        var cts = new CancellationTokenSource();
        _playCts = cts;

        _currentTrack = track;
        NowPlayingTitle.Text = track.Name;
        NowPlayingArtist.Text = track.Artists;
        NowPlayingTrialBadge.Visibility = Visibility.Collapsed;
        NowPlayingCover.Source = null;
        _durationSeconds = track.DurationMs > 0 ? track.DurationMs / 1000.0 : 0;
        _suppressProgressEvent = true;
        NowPlayingProgress.Maximum = Math.Max(1, _durationSeconds);
        NowPlayingProgress.Value = 0;
        _suppressProgressEvent = false;
        NowPlayingPositionText.Text = "00:00";
        NowPlayingDurationText.Text = FormatTime(_durationSeconds);
        NowPlayingProgress.IsEnabled = false;
        PlayPauseButton.IsEnabled = false;
        MusicStatusText.Text = $"正在获取播放地址：{track.Name}…";

        try
        {
            var result = await _music.GetPlayUrlAsync(track.Id, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(result.Url))
            {
                MusicStatusText.Text = string.IsNullOrWhiteSpace(result.Message) ? "无法获取播放地址：该歌曲暂无版权或需要会员。" : "无法播放：" + result.Message;
                PlayPauseButton.Content = "播放";
                return;
            }
            NowPlayingTrialBadge.Visibility = result.Trial ? Visibility.Visible : Visibility.Collapsed;
            NowPlayingTrialText.Text = "试听";
            if (!string.IsNullOrWhiteSpace(track.CoverUrl))
            {
                try { NowPlayingCover.Source = new BitmapImage(new Uri(track.CoverUrl)); } catch { }
            }
            _player.Source = MediaSource.CreateFromUri(new Uri(result.Url));
            _player.Play();
            Log.Info($"网易云播放：{track.Name}（id={track.Id}，level={result.Level}，trial={result.Trial}）");
            PlayPauseButton.Content = "暂停";
            PlayPauseButton.IsEnabled = true;
            NowPlayingProgress.IsEnabled = true;
            MusicStatusText.Text = result.Trial
                ? $"正在试听片段：{track.Name}（完整版需要网易云会员）"
                : $"正在播放：{track.Name} · 音质 {(string.IsNullOrWhiteSpace(result.Level) ? "标准" : result.Level)}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                MusicStatusText.Text = "无法播放：" + ex.Message;
                PlayPauseButton.Content = "播放";
                PlayPauseButton.IsEnabled = true;
            }
        }
    }

    private async Task OnMediaEndedAsync()
    {
        if (_queue.Count == 0) return;
        var next = (_queueIndex + 1) % _queue.Count;
        await PlayQueueItemAsync(next);
    }

    private void OnMediaOpened()
    {
        try
        {
            var natural = _player.PlaybackSession.NaturalDuration.TotalSeconds;
            if (double.IsFinite(natural) && natural > 0) _durationSeconds = natural;
            if (_durationSeconds <= 0) _durationSeconds = 1;
            _suppressProgressEvent = true;
            NowPlayingProgress.Maximum = _durationSeconds;
            NowPlayingProgress.Value = 0;
            _suppressProgressEvent = false;
            NowPlayingDurationText.Text = FormatTime(_durationSeconds);
            NowPlayingProgress.IsEnabled = true;
            PlayPauseButton.IsEnabled = true;
            UpdatePlaybackUi();
        }
        catch (Exception ex)
        {
            Log.Warn("处理网易云音频打开事件失败", ex);
        }
    }

    private void OnMediaFailed(MediaPlayerFailedEventArgs args)
    {
        MusicStatusText.Text = "音频播放失败：" + (args.ErrorMessage ?? "未知错误");
        PlayPauseButton.Content = "播放";
        Log.Warn($"网易云音频播放失败：{args.Error} {args.ErrorMessage}");
    }

    private void UpdatePlaybackUi()
    {
        try
        {
            if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            {
                PlayPauseButton.Content = "暂停";
            }
            else
            {
                PlayPauseButton.Content = "播放";
            }
        }
        catch
        {
            // 忽略 UI 状态异常
        }
    }

    private void UpdateProgressUi()
    {
        try
        {
            if (_player.Source is null || _durationSeconds <= 0) return;
            var pos = _player.PlaybackSession.Position.TotalSeconds;
            if (double.IsFinite(pos) && pos >= 0)
            {
                if (!_suppressProgressEvent)
                {
                    _suppressProgressEvent = true;
                    NowPlayingProgress.Value = Math.Clamp(pos, 0, _durationSeconds);
                    _suppressProgressEvent = false;
                }
                NowPlayingPositionText.Text = FormatTime(pos);
            }
        }
        catch
        {
            // 忽略进度更新异常
        }
    }

    private void NowPlayingProgress_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressProgressEvent) return;
        if (_player.Source is null || _durationSeconds <= 0) return;
        try
        {
            _player.PlaybackSession.Position = TimeSpan.FromSeconds(Math.Clamp(e.NewValue, 0, _durationSeconds));
        }
        catch
        {
            // 忽略拖动异常
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        try { _player.Volume = Math.Clamp(e.NewValue / 100.0, 0, 1); } catch { }
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null || _player.Source is null)
        {
            if (_queue.Count == 0)
            {
                MusicStatusText.Text = "先搜索并点击一首歌曲，再使用播放控制。";
                return;
            }
            await PlayQueueItemAsync(Math.Max(0, _queueIndex));
            return;
        }
        try
        {
            if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) _player.Pause();
            else _player.Play();
        }
        catch (Exception ex)
        {
            MusicStatusText.Text = "播放控制失败：" + ex.Message;
        }
    }

    private async void NextTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_queue.Count == 0)
        {
            MusicStatusText.Text = "播放队列为空，先搜索并选择歌曲。";
            return;
        }
        await PlayQueueItemAsync((_queueIndex + 1 + _queue.Count) % _queue.Count);
    }

    private async void PreviousTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_queue.Count == 0)
        {
            MusicStatusText.Text = "播放队列为空，先搜索并选择歌曲。";
            return;
        }
        await PlayQueueItemAsync((_queueIndex - 1 + _queue.Count) % _queue.Count);
    }

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
        var total = (int)Math.Floor(seconds);
        return $"{total / 60:00}:{total % 60:00}";
    }
}
