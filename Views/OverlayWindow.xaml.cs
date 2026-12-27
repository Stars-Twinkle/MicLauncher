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
    private readonly DispatcherQueueTimer _alignTimer;
    private RectInt32? _lastAlignRect;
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
    private long _loadedTrackId = -1;
    private NetEaseQuality? _loadedQuality;
    private string _loadedLevel = "";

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

        // 窗口对齐：1ms 高频定时器只做“客户区矩形是否变化”的廉价检查，变化才 MoveAndResize。
        // 其余生命周期/自动隐藏/进度仍由 500ms 的 _timer 处理；面板隐藏时对齐定时器停止。
        _alignTimer = DispatcherQueue.CreateTimer();
        _alignTimer.Interval = TimeSpan.FromMilliseconds(1);
        _alignTimer.Tick += (_, _) => OnAlignTick();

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
        if (MusicNavView.SelectedItem is null) MusicNavView.SelectedItem = HomeNavItem;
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
        _alignTimer.Stop();
        if (_hwnd != IntPtr.Zero) OverlayNative.ShowWindow(_hwnd, OverlayNative.SwHide);
        if (_gameHwnd != IntPtr.Zero && OverlayNative.IsWindow(_gameHwnd)) OverlayNative.SetForegroundWindow(_gameHwnd);
        Log.Info("悬浮面板已隐藏（音乐继续播放）");
    }

    private void ShowPanel()
    {
        if (_closing) return;
        if (_gameHwnd == IntPtr.Zero) _gameHwnd = OverlayNative.FindGameWindow(_ctx.GamePid);
        AlignToGameWindow(force: true);
        OverlayNative.ShowWindow(_hwnd, OverlayNative.ShowNormal);
        Activate();
        OverlayNative.SetForegroundWindow(_hwnd);
        OverlayNative.SetWindowPos(_hwnd, OverlayNative.HwndTopMost, 0, 0, 0, 0,
            OverlayNative.SwpNoMove | OverlayNative.SwpNoSize | OverlayNative.SwpNoActivate | OverlayNative.SwpShowWindow);
        _forceForegroundUntil = DateTime.UtcNow.AddSeconds(1.5);
        _visible = true;
        _alignTimer.Start();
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

    /// <summary>把覆盖层对齐到游戏客户区；<paramref name="force"/> 为 false 时矩形未变化不调用 MoveAndResize。</summary>
    private void AlignToGameWindow(bool force = false)
    {
        if (_closing) return;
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
        var rect = new RectInt32(x, y, w, h);
        if (_lastAlignRect is { } last && last.X == rect.X && last.Y == rect.Y && last.Width == rect.Width && last.Height == rect.Height)
            return;
        _lastAlignRect = rect;
        try { AppWindow.MoveAndResize(rect); } catch (Exception ex) { Log.Warn("移动悬浮面板失败", ex); }
    }

    private void OnAlignTick()
    {
        if (_closing || !_visible) return;
        try { AlignToGameWindow(); } catch { /* 对齐失败不打断播放/UI */ }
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
            {
                var found = OverlayNative.FindGameWindow(_ctx.GamePid);
                if (found != _gameHwnd)
                {
                    _gameHwnd = found;
                    _lastAlignRect = null;
                }
            }
            if (_visible && _gameHwnd != IntPtr.Zero)
            {
                var fg = OverlayNative.GetForegroundWindow();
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
        try { _alignTimer.Stop(); } catch { }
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
        try { _alignTimer.Stop(); } catch { }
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
        if (music && !_homeLoaded) _ = LoadMusicHomeAsync();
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

    private readonly HashSet<long> _likedIds = new();
    private NetEaseAccount? _account;
    private readonly List<NetEasePlaylist> _recommendedPlaylists = new();
    private readonly List<NetEasePlaylist> _myPlaylists = new();
    private readonly List<NetEasePlaylist> _searchPlaylists = new();
    private readonly List<NetEaseTrack> _trackListTracks = new();
    private string _musicSearchKind = "song";
    private string _currentMusicTab = "home";
    private bool _homeLoading;
    private bool _homeLoaded;
    private long _likedPlaylistId;
    private long _trackListPlaylistId;
    private bool _trackListEditable;
    private string _trackListTitle = "";
    private readonly List<LyricLine> _lyrics = new();
    private int _lyricCurrentIndex = -1;
    private int _lyricRequest;
    private bool _suppressLyricSelection;
    private PlayMode _playMode = PlayMode.Order;
    private NetEaseQuality _preferredQuality = NetEaseQuality.ExHigh;

    private enum PlayMode
    {
        Order,
        Shuffle,
        Single
    }

    private sealed class LyricLine
    {
        public double Time;
        public string Text = "";
        public string Translation = "";
        public ListViewItem? Item;
        public TextBlock? Main;
        public TextBlock? TranslationText;
    }

    // ------------------------------------------------------------------ 账号

    private void UpdateMusicAccountUi()
    {
        if (_music.IsLoggedIn)
        {
            MusicLoginButton.Content = "退出登录";
            MineLoginButton.Content = "切换账号";
            MineLogoutButton.Visibility = Visibility.Visible;
            if (string.IsNullOrWhiteSpace(MusicAccountText.Text) || MusicAccountText.Text is "未登录" or "已登录")
                MusicAccountText.Text = "已登录";
            if (string.IsNullOrWhiteSpace(MineAccountName.Text) || MineAccountName.Text is "未登录" or "已登录")
                MineAccountName.Text = MusicAccountText.Text;
            if (_account is not null)
            {
                MusicAccountText.Text = _account.Nickname;
                MineAccountName.Text = _account.Nickname;
                var vip = FormatVipLabel(_account);
                if (vip.Length > 0)
                {
                    VipBadge.Visibility = Visibility.Visible;
                    VipBadgeText.Text = vip;
                    var expire = _account.VipExpireAt > 0
                        ? " · 到期 " + DateTimeOffset.FromUnixTimeMilliseconds(_account.VipExpireAt).ToLocalTime().ToString("yyyy-MM-dd")
                        : "";
                    MineVipText.Text = $"已登录网易云音乐 · {VipFullLabel(_account)}{expire}";
                }
                else
                {
                    VipBadge.Visibility = Visibility.Collapsed;
                    MineVipText.Text = "已登录网易云音乐 · 普通用户（部分歌曲 / 音质需要会员）";
                }
            }
        }
        else
        {
            MusicLoginButton.Content = "登录";
            MineLoginButton.Content = "登录 / 切换账号";
            MineLogoutButton.Visibility = Visibility.Collapsed;
            MusicAccountText.Text = "未登录";
            VipBadge.Visibility = Visibility.Collapsed;
            MineAccountName.Text = "未登录";
            MineVipText.Text = "登录后可同步歌单、每日推荐与我喜欢的音乐。";
        }
    }

    private static string VipFullLabel(NetEaseAccount account) => account.VipTier switch
    {
        NetEaseVipTier.Music => "音乐包",
        NetEaseVipTier.Vip => $"黑胶VIP{(account.VipLevel > 0 ? $" Lv{account.VipLevel}" : "")}",
        NetEaseVipTier.Svip => $"黑胶SVIP{(account.VipLevel > 0 ? $" Lv{account.VipLevel}" : "")}",
        _ => "普通用户"
    };

    private static string FormatVipLabel(NetEaseAccount account) => account.VipTier switch
    {
        NetEaseVipTier.Music => "音乐包",
        NetEaseVipTier.Vip => "黑胶VIP" + (account.VipLevel > 0 ? $"·{account.VipLevel}" : ""),
        NetEaseVipTier.Svip => "黑胶SVIP" + (account.VipLevel > 0 ? $"·{account.VipLevel}" : ""),
        _ => ""
    };

    private async Task RefreshNetEaseAccountAsync()
    {
        if (!_music.IsLoggedIn)
        {
            _account = null;
            UpdateMusicAccountUi();
            return;
        }
        try
        {
            var account = await _music.GetAccountAsync();
            _account = account;
            if (account is not null)
            {
                MusicAccountText.Text = account.Nickname;
                MineAccountName.Text = account.Nickname;
            }
            else
            {
                MusicAccountText.Text = "已登录";
                MineAccountName.Text = "已登录";
            }
        }
        catch (Exception ex)
        {
            Log.Warn("获取网易云账号信息失败", ex);
            MusicAccountText.Text = "已登录";
            MineAccountName.Text = "已登录";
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
        await ShowLoginDialogAsync();
    }

    private async void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_music.IsLoggedIn) await LogoutNetEaseAsync();
        else await ShowLoginDialogAsync();
    }

    private async Task LogoutNetEaseAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = ElementTheme.Dark,
            Title = "退出网易云音乐账号",
            Content = new TextBlock { Text = "退出后需要重新登录；当前播放不会被中断。", TextWrapping = TextWrapping.Wrap },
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
        _account = null;
        _likedIds.Clear();
        _myPlaylists.Clear();
        _likedPlaylistId = 0;
        _homeLoaded = false;
        MusicAccountText.Text = "未登录";
        MineAccountName.Text = "未登录";
        PopulateRecommendedPlaylists();
        PopulatePlaylistLists();
        UpdateMusicAccountUi();
        UpdateLikeButton();
        await LoadMusicHomeAsync();
        ShowMusicMessage("已退出网易云音乐账号。可继续以访客身份试听。");
    }

    // ------------------------------------------------------------------ 首页 / 歌单

    private async Task LoadMusicHomeAsync()
    {
        if (_homeLoading) return;
        _homeLoading = true;
        try
        {
            if (_music.IsLoggedIn && _account is null) await RefreshNetEaseAccountAsync();
            var notes = new List<string>();
            HomeStatusText.Text = "正在加载推荐歌单…";

            try
            {
                var rec = await _music.GetRecommendedPlaylistsAsync(9);
                _recommendedPlaylists.Clear();
                _recommendedPlaylists.AddRange(rec);
                PopulateRecommendedPlaylists();
            }
            catch (Exception ex)
            {
                Log.Warn("推荐歌单加载失败", ex);
                _recommendedPlaylists.Clear();
                PopulateRecommendedPlaylists();
                RecommendedEmptyHint.Text = "推荐歌单加载失败：" + ex.Message;
                RecommendedEmptyHint.Visibility = Visibility.Visible;
                notes.Add("推荐歌单加载失败");
            }

            if (_music.IsLoggedIn && _account is not null)
            {
                try
                {
                    var mine = await _music.GetUserPlaylistsAsync(_account.UserId);
                    _myPlaylists.Clear();
                    _myPlaylists.AddRange(mine);
                    _likedPlaylistId = mine.FirstOrDefault(p => p.SpecialType == 5)?.Id ?? 0;
                    if (_likedPlaylistId == 0)
                        _likedPlaylistId = mine.FirstOrDefault(p => p.Name.Contains("喜欢的音乐", StringComparison.Ordinal))?.Id ?? 0;
                    _trackListEditable = false;
                }
                catch (Exception ex)
                {
                    Log.Warn("我的歌单加载失败", ex);
                    notes.Add("我的歌单加载失败：" + ex.Message);
                }
                PopulatePlaylistLists();
                _ = RefreshLikedIdsAsync();
            }
            else
            {
                _myPlaylists.Clear();
                _likedPlaylistId = 0;
                _likedIds.Clear();
                PopulatePlaylistLists();
            }

            _homeLoaded = true;
            HomeStatusText.Text = notes.Count > 0
                ? string.Join("；", notes)
                : (_music.IsLoggedIn ? "推荐歌单与我的歌单已更新。" : "登录后可同步我的歌单、每日推荐与我喜欢的音乐。");
        }
        catch (Exception ex)
        {
            HomeStatusText.Text = "加载网易云内容失败：" + ex.Message;
        }
        finally
        {
            _homeLoading = false;
            UpdateMusicAccountUi();
            UpdateLikeButton();
        }
    }

    private async Task RefreshLikedIdsAsync()
    {
        if (_music.IsLoggedIn && _account is not null)
        {
            try
            {
                var ids = await _music.GetLikedIdsAsync(_account.UserId);
                _likedIds.Clear();
                foreach (var id in ids) _likedIds.Add(id);
            }
            catch (Exception ex)
            {
                Log.Warn("获取红心歌曲列表失败", ex);
            }
        }
        UpdateLikeButton();
    }

    private void PopulateRecommendedPlaylists()
    {
        RecommendedPlaylistsGrid.Items.Clear();
        foreach (var playlist in _recommendedPlaylists)
        {
            var panel = new StackPanel { Spacing = 3, Width = 162 };
            if (!string.IsNullOrWhiteSpace(playlist.CoverUrl))
            {
                try
                {
                    panel.Children.Add(new Image
                    {
                        Width = 162, Height = 82, Stretch = Stretch.UniformToFill,
                        Source = new BitmapImage(new Uri(playlist.CoverUrl))
                    });
                }
                catch { /* 封面加载失败不影响文字 */ }
            }
            panel.Children.Add(new TextBlock
            {
                Text = playlist.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
            });
            var meta = $"{playlist.TrackCount} 首" + (string.IsNullOrWhiteSpace(playlist.CreatorName) ? "" : " · " + playlist.CreatorName);
            panel.Children.Add(new TextBlock { Text = meta, FontSize = 10.5, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis });
            RecommendedPlaylistsGrid.Items.Add(new GridViewItem
            {
                Content = panel, Tag = playlist, Padding = new Thickness(4, 4, 8, 4),
                HorizontalContentAlignment = HorizontalAlignment.Left
            });
        }
        RecommendedEmptyHint.Visibility = _recommendedPlaylists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_recommendedPlaylists.Count == 0 && string.IsNullOrEmpty(RecommendedEmptyHint.Text))
            RecommendedEmptyHint.Text = "暂无推荐歌单";
    }

    private void PopulatePlaylistLists()
    {
        HomeMyPlaylistsList.Items.Clear();
        MinePlaylistsList.Items.Clear();
        foreach (var playlist in _myPlaylists)
        {
            HomeMyPlaylistsList.Items.Add(new ListViewItem
            {
                Content = BuildPlaylistRow(playlist), Tag = playlist,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 4, 8, 4)
            });
            MinePlaylistsList.Items.Add(new ListViewItem
            {
                Content = BuildPlaylistRow(playlist), Tag = playlist,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 4, 8, 4)
            });
        }
        var empty = _myPlaylists.Count == 0;
        HomeMineEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        MineEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        HomeMineEmptyHint.Text = _music.IsLoggedIn ? "还没有创建或收藏歌单。" : "登录后显示你的歌单。";
        MineEmptyHint.Text = _music.IsLoggedIn ? "还没有创建或收藏歌单。" : "登录后显示你的歌单。";
    }

    private static FrameworkElement BuildPlaylistRow(NetEasePlaylist playlist)
    {
        var panel = new StackPanel { Spacing = 1 };
        panel.Children.Add(new TextBlock
        {
            Text = playlist.Name, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var meta = $"{playlist.TrackCount} 首"
                   + (string.IsNullOrWhiteSpace(playlist.CreatorName) ? "" : " · " + playlist.CreatorName)
                   + (playlist.Subscribed ? " · 已收藏" : "");
        panel.Children.Add(new TextBlock { Text = meta, FontSize = 10.5, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis });
        return panel;
    }

    private async void RefreshHome_Click(object sender, RoutedEventArgs e)
    {
        _homeLoaded = false;
        await LoadMusicHomeAsync();
    }

    private async void RecommendedPlaylistsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RecommendedPlaylistsGrid.SelectedItem is not GridViewItem { Tag: NetEasePlaylist playlist }) return;
        RecommendedPlaylistsGrid.SelectedItem = null;
        await OpenPlaylistAsync(playlist, editable: false);
    }

    private async void HomeMyPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HomeMyPlaylistsList.SelectedItem is not ListViewItem { Tag: NetEasePlaylist playlist }) return;
        HomeMyPlaylistsList.SelectedItem = null;
        await OpenPlaylistAsync(playlist, editable: true);
    }

    private async void MinePlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MinePlaylistsList.SelectedItem is not ListViewItem { Tag: NetEasePlaylist playlist }) return;
        MinePlaylistsList.SelectedItem = null;
        await OpenPlaylistAsync(playlist, editable: true);
    }

    private async Task OpenPlaylistAsync(NetEasePlaylist playlist, bool editable)
    {
        var status = editable ? HomeStatusText : MusicStatusText;
        status.Text = $"正在加载歌单「{playlist.Name}」…";
        try
        {
            var detail = await _music.GetPlaylistDetailAsync(playlist.Id);
            var name = detail.Playlist is { Name.Length: > 0 } ? detail.Playlist.Name : playlist.Name;
            await OpenTrackListAsync(name, $"{detail.Tracks.Count} 首" + (editable ? " · 可移除当前歌曲" : ""), detail.Tracks, playlist.Id, editable);
            status.Text = $"已打开歌单「{name}」，共 {detail.Tracks.Count} 首。";
        }
        catch (Exception ex)
        {
            status.Text = "歌单加载失败：" + ex.Message;
            ShowMusicMessage("歌单加载失败：" + ex.Message);
        }
    }

    private async void OpenDaily_Click(object sender, RoutedEventArgs e)
    {
        if (!_music.IsLoggedIn || _account is null)
        {
            HomeStatusText.Text = "请先登录网易云音乐，再查看每日推荐。";
            return;
        }
        HomeStatusText.Text = "正在加载每日推荐…";
        try
        {
            var tracks = await _music.GetDailySongsAsync();
            await OpenTrackListAsync("每日推荐", $"{tracks.Count} 首 · 根据你的口味", tracks, 0, false);
            HomeStatusText.Text = tracks.Count > 0 ? $"每日推荐已加载 {tracks.Count} 首。" : "今天的每日推荐为空。";
        }
        catch (Exception ex)
        {
            HomeStatusText.Text = "每日推荐加载失败：" + ex.Message;
        }
    }

    private async void OpenLiked_Click(object sender, RoutedEventArgs e)
    {
        if (!_music.IsLoggedIn || _account is null)
        {
            HomeStatusText.Text = "请先登录网易云音乐，再查看我喜欢的音乐。";
            return;
        }
        HomeStatusText.Text = "正在加载我喜欢的音乐…";
        try
        {
            var tracks = await _music.GetLikedSongsAsync(_account.UserId);
            await OpenTrackListAsync("我喜欢的音乐", $"{tracks.Count} 首", tracks, 0, false);
            _likedIds.Clear();
            foreach (var t in tracks) _likedIds.Add(t.Id);
            UpdateLikeButton();
            HomeStatusText.Text = $"我喜欢的音乐已加载 {tracks.Count} 首。";
        }
        catch (Exception ex)
        {
            HomeStatusText.Text = "我喜欢的音乐加载失败：" + ex.Message;
        }
    }

    private async Task OpenTrackListAsync(string title, string subtitle, IReadOnlyList<NetEaseTrack> tracks,
        long playlistId, bool editable)
    {
        _trackListTracks.Clear();
        _trackListTracks.AddRange(tracks);
        _trackListTitle = title;
        _trackListPlaylistId = editable ? playlistId : 0;
        _trackListEditable = editable && playlistId > 0;
        TrackListTitleText.Text = title;
        TrackListSubtitleText.Text = subtitle;
        TrackListRemoveButton.Visibility = _trackListEditable ? Visibility.Visible : Visibility.Collapsed;
        TrackListStatusText.Text = tracks.Count > 0 ? "点击任意歌曲即可播放。" : "这个列表还没有歌曲。";
        TrackListListView.Items.Clear();
        foreach (var track in _trackListTracks) TrackListListView.Items.Add(BuildTrackItem(track));
        TrackListListView.SelectedItem = null;
        TrackListEmptyHint.Text = tracks.Count == 0 ? "这个列表还没有歌曲。" : "";
        TrackListEmptyHint.Visibility = tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowMusicTrackListPane();
        await Task.CompletedTask;
    }

    private void ShowMusicTrackListPane()
    {
        MusicHomePane.Visibility = Visibility.Collapsed;
        MusicSearchPane.Visibility = Visibility.Collapsed;
        MusicMinePane.Visibility = Visibility.Collapsed;
        MusicLyricsPane.Visibility = Visibility.Collapsed;
        MusicTrackListPane.Visibility = Visibility.Visible;
    }

    private void TrackListBack_Click(object sender, RoutedEventArgs e)
    {
        ShowMusicView(_currentMusicTab);
    }

    private async void TrackListRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_trackListEditable || _trackListPlaylistId <= 0 || _account is null)
        {
            TrackListStatusText.Text = "当前歌单不可编辑。";
            return;
        }
        if (_currentTrack is null || !_trackListTracks.Any(t => t.Id == _currentTrack.Id))
        {
            TrackListStatusText.Text = "当前播放的歌曲不在这个歌单里。";
            return;
        }
        var track = _currentTrack;
        try
        {
            await _music.RemoveFromPlaylistAsync(_trackListPlaylistId, new[] { track.Id });
            var detail = await _music.GetPlaylistDetailAsync(_trackListPlaylistId);
            var name = detail.Playlist.Name.Length > 0 ? detail.Playlist.Name : _trackListTitle;
            await OpenTrackListAsync(name, $"{detail.Tracks.Count} 首 · 可移除当前歌曲", detail.Tracks, _trackListPlaylistId, true);
            TrackListStatusText.Text = $"已从歌单移除「{track.Name}」。";
            ShowMusicMessage($"已从歌单移除「{track.Name}」。");
        }
        catch (Exception ex)
        {
            TrackListStatusText.Text = "移除失败：" + ex.Message;
        }
    }

    private async void TrackListListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMusicSelection) return;
        if (TrackListListView.SelectedItem is not ListViewItem { Tag: NetEaseTrack track }) return;
        _suppressMusicSelection = true;
        TrackListListView.SelectedItem = null;
        _suppressMusicSelection = false;
        var index = _trackListTracks.FindIndex(t => t.Id == track.Id);
        if (index < 0) return;
        _queue.Clear();
        _queue.AddRange(_trackListTracks);
        _queueIndex = index;
        await PlayQueueItemAsync(index);
    }

    // ------------------------------------------------------------------ 搜索

    private void MusicSearchKindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) _musicSearchKind = tag;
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
            MusicStatusText.Text = "请输入要搜索的歌曲、歌手、歌单或专辑。";
            return;
        }
        _searching = true;
        MusicSearchButton.IsEnabled = false;
        MusicResultsList.Items.Clear();
        _searchResults.Clear();
        _searchPlaylists.Clear();
        MusicEmptyHint.Text = "正在搜索…";
        MusicEmptyHint.Visibility = Visibility.Visible;
        var kindLabel = _musicSearchKind switch { "playlist" => "歌单", "album" => "专辑", _ => "单曲" };
        MusicStatusText.Text = $"正在搜索{kindLabel}「{keyword}」…";
        try
        {
            if (_musicSearchKind == "playlist")
            {
                var playlists = await _music.SearchPlaylistsAsync(keyword, 30);
                _searchPlaylists.AddRange(playlists);
                foreach (var playlist in playlists) MusicResultsList.Items.Add(BuildPlaylistSearchItem(playlist));
                MusicStatusText.Text = playlists.Count == 0 ? $"没有找到与「{keyword}」相关的歌单。" : $"找到 {playlists.Count} 个歌单，点击即可打开。";
                MusicEmptyHint.Text = "没有找到相关歌单。";
                MusicEmptyHint.Visibility = playlists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                var tracks = _musicSearchKind == "album"
                    ? await _music.SearchAlbumSongsAsync(keyword, 30)
                    : await _music.SearchSongsAsync(keyword, 30);
                _searchResults.AddRange(tracks);
                foreach (var track in tracks) MusicResultsList.Items.Add(BuildTrackItem(track));
                MusicStatusText.Text = tracks.Count == 0 ? $"没有找到与「{keyword}」相关的{kindLabel}。" : $"找到 {tracks.Count} 首，点击任意结果即可播放。";
                MusicEmptyHint.Text = "没有找到相关歌曲。";
                MusicEmptyHint.Visibility = tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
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

    private ListViewItem BuildTrackItem(NetEaseTrack track)
    {
        var title = new TextBlock
        {
            Text = track.Name, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var sub = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(track.Album) ? track.Artists : $"{track.Artists} · {track.Album}",
            FontSize = 10.5, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var time = new TextBlock
        {
            Text = FormatTime(track.DurationMs / 1000.0), FontSize = 10.5, Opacity = 0.65,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0)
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
        return new ListViewItem
        {
            Content = grid, Tag = track, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(6, 1, 6, 1)
        };
    }

    private ListViewItem BuildPlaylistSearchItem(NetEasePlaylist playlist)
    {
        var title = new TextBlock
        {
            Text = playlist.Name, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var sub = new TextBlock
        {
            Text = $"{playlist.TrackCount} 首" + (string.IsNullOrWhiteSpace(playlist.CreatorName) ? "" : " · " + playlist.CreatorName),
            FontSize = 10.5, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var panel = new StackPanel { Spacing = 1 };
        panel.Children.Add(title);
        panel.Children.Add(sub);
        return new ListViewItem
        {
            Content = panel, Tag = playlist, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 5, 10, 5)
        };
    }

    private async void MusicResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMusicSelection) return;
        if (MusicResultsList.SelectedItem is not ListViewItem item) return;
        _suppressMusicSelection = true;
        MusicResultsList.SelectedItem = null;
        _suppressMusicSelection = false;
        if (item.Tag is NetEasePlaylist playlist)
        {
            await OpenPlaylistAsync(playlist, editable: false);
            return;
        }
        if (item.Tag is not NetEaseTrack track) return;
        var index = _searchResults.FindIndex(t => t.Id == track.Id);
        if (index < 0) return;
        _queue.Clear();
        _queue.AddRange(_searchResults);
        _queueIndex = index;
        await PlayQueueItemAsync(index);
    }

    // ------------------------------------------------------------------ 歌词

    private static readonly System.Text.RegularExpressions.Regex LyricTimeRegex =
        new(@"\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static List<LyricLine> ParseLyrics(string lrc, string translation)
    {
        var translations = new Dictionary<int, string>();
        foreach (var raw in (translation ?? "").Split('\n'))
        {
            var matches = LyricTimeRegex.Matches(raw);
            if (matches.Count == 0) continue;
            var text = LyricTimeRegex.Replace(raw, "").Trim();
            if (text.Length == 0) continue;
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                var time = ParseLyricTime(match, out var ms);
                translations[ms] = text;
            }
        }
        var result = new List<LyricLine>();
        foreach (var raw in (lrc ?? "").Split('\n'))
        {
            var matches = LyricTimeRegex.Matches(raw);
            if (matches.Count == 0) continue;
            var text = LyricTimeRegex.Replace(raw, "").Trim();
            if (text.Length == 0) continue;
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                var time = ParseLyricTime(match, out var ms);
                result.Add(new LyricLine
                {
                    Time = time, Text = text,
                    Translation = translations.TryGetValue(ms, out var tr) ? tr : ""
                });
            }
        }
        return result.OrderBy(l => l.Time).ToList();
    }

    private static double ParseLyricTime(System.Text.RegularExpressions.Match match, out int ms)
    {
        var min = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var sec = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        var frac = match.Groups[3].Success ? match.Groups[3].Value : "";
        var fracMs = frac.Length switch
        {
            1 => int.Parse(frac, System.Globalization.CultureInfo.InvariantCulture) * 100,
            2 => int.Parse(frac, System.Globalization.CultureInfo.InvariantCulture) * 10,
            3 => int.Parse(frac, System.Globalization.CultureInfo.InvariantCulture),
            _ => 0
        };
        ms = (min * 60 + sec) * 1000 + fracMs;
        return ms / 1000.0;
    }

    private async Task LoadLyricsAsync(NetEaseTrack track, CancellationToken ct)
    {
        var request = Interlocked.Increment(ref _lyricRequest);
        _lyrics.Clear();
        _lyricCurrentIndex = -1;
        LyricsListView.Items.Clear();
        LyricsTitle.Text = track.Name;
        LyricsArtist.Text = track.Artists;
        LyricsStatusText.Text = "正在加载歌词…";
        LyricsEmptyHint.Text = "正在加载歌词…";
        LyricsEmptyHint.Visibility = Visibility.Visible;
        try
        {
            var lyric = await _music.GetLyricWithTranslationAsync(track.Id, ct);
            if (ct.IsCancellationRequested || request != _lyricRequest) return;
            _lyrics.AddRange(ParseLyrics(lyric.Lrc, lyric.Translation));
            PopulateLyrics();
            LyricsEmptyHint.Text = _lyrics.Count == 0 ? "这首歌暂无歌词" : "";
            LyricsEmptyHint.Visibility = _lyrics.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LyricsStatusText.Text = _lyrics.Count == 0 ? "暂无歌词" : "点击任意歌词可跳转到对应时间。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (request == _lyricRequest)
            {
                LyricsEmptyHint.Text = "歌词加载失败：" + ex.Message;
                LyricsEmptyHint.Visibility = Visibility.Visible;
                LyricsStatusText.Text = "歌词加载失败";
                Log.Warn("歌词加载失败", ex);
            }
        }
    }

    private void PopulateLyrics()
    {
        LyricsListView.Items.Clear();
        foreach (var line in _lyrics)
        {
            var main = new TextBlock
            {
                Text = line.Text, FontSize = 15, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
            };
            var panel = new StackPanel { Spacing = 2, Padding = new Thickness(8, 5, 8, 5), HorizontalAlignment = HorizontalAlignment.Center };
            panel.Children.Add(main);
            TextBlock? tr = null;
            if (!string.IsNullOrWhiteSpace(line.Translation))
            {
                tr = new TextBlock
                {
                    Text = line.Translation, FontSize = 11.5, Opacity = 0.55, TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
                };
                panel.Children.Add(tr);
            }
            var item = new ListViewItem { Content = panel, Tag = line, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(4, 0, 4, 0) };
            line.Item = item;
            line.Main = main;
            line.TranslationText = tr;
            LyricsListView.Items.Add(item);
        }
    }

    private void LyricsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLyricSelection) return;
        if (LyricsListView.SelectedItem is not ListViewItem { Tag: LyricLine line }) return;
        _suppressLyricSelection = true;
        LyricsListView.SelectedItem = null;
        _suppressLyricSelection = false;
        try
        {
            if (_player.Source is not null)
            {
                _player.PlaybackSession.Position = TimeSpan.FromSeconds(Math.Max(0, line.Time));
                UpdateLyricHighlight();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("跳转歌词时间失败", ex);
        }
    }

    private void UpdateLyricHighlight()
    {
        if (_lyrics.Count == 0 || _player.Source is null) return;
        double pos;
        try { pos = _player.PlaybackSession.Position.TotalSeconds; } catch { return; }
        var index = -1;
        for (var i = 0; i < _lyrics.Count; i++)
        {
            if (_lyrics[i].Time <= pos + 0.08) index = i;
            else break;
        }
        if (index == _lyricCurrentIndex) return;
        if (_lyricCurrentIndex >= 0 && _lyricCurrentIndex < _lyrics.Count)
        {
            var old = _lyrics[_lyricCurrentIndex];
            if (old.Main is not null) { old.Main.FontWeight = Microsoft.UI.Text.FontWeights.Normal; old.Main.Opacity = 0.7; }
        }
        _lyricCurrentIndex = index;
        if (index >= 0 && index < _lyrics.Count)
        {
            var line = _lyrics[index];
            if (line.Main is not null) { line.Main.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; line.Main.Opacity = 1; }
            if (line.Item is not null)
            {
                try { LyricsListView.ScrollIntoView(line.Item); } catch { }
            }
        }
    }

    // ------------------------------------------------------------------ 正在播放 / 控件

    private async Task PlayQueueItemAsync(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        _queueIndex = index;
        var track = _queue[index];
        // 同一首、同一音质已在播放器里：只从开头重播（或继续等待打开），不重建 Source。
        // 对 MediaPlayer 重复赋同一个 Source（或在旧源尚未打开完时反复换源）会卡在 Opening。
        if (_currentTrack?.Id == track.Id && _loadedTrackId == track.Id && _loadedQuality == _preferredQuality && _player.Source is not null)
        {
            MediaPlaybackState loadedState;
            try { loadedState = _player.PlaybackSession.PlaybackState; } catch { loadedState = MediaPlaybackState.None; }
            if (loadedState == MediaPlaybackState.Opening) return;
            if (loadedState is MediaPlaybackState.Playing or MediaPlaybackState.Paused)
            {
                try
                {
                    _player.PlaybackSession.Position = TimeSpan.Zero;
                    _suppressProgressEvent = true;
                    NowPlayingProgress.Value = 0;
                    _suppressProgressEvent = false;
                    NowPlayingPositionText.Text = "00:00";
                    _player.Play();
                    PlayPauseButton.Content = "暂停";
                    PlayPauseButton.IsEnabled = true;
                    NowPlayingProgress.IsEnabled = true;
                    MusicStatusText.Text = $"正在播放：{track.Name} · 音质 {(string.IsNullOrWhiteSpace(_loadedLevel) ? "标准" : _loadedLevel)}";
                    Log.Info($"网易云重播：{track.Name}（id={track.Id}，level={_loadedLevel}，从 00:00 继续）");
                }
                catch (Exception ex)
                {
                    Log.Warn("网易云同曲重播失败", ex);
                }
                return;
            }
        }
        _playCts?.Cancel();
        _playCts?.Dispose();
        var cts = new CancellationTokenSource();
        _playCts = cts;

        _currentTrack = track;
        NowPlayingTitle.Text = track.Name;
        NowPlayingArtist.Text = track.Artists;
        NowPlayingTrialBadge.Visibility = Visibility.Collapsed;
        NowPlayingCover.Source = null;
        LyricsCover.Source = null;
        LyricsTitle.Text = track.Name;
        LyricsArtist.Text = track.Artists;
        _lyrics.Clear();
        _lyricCurrentIndex = -1;
        LyricsListView.Items.Clear();
        LyricsStatusText.Text = "正在加载歌词…";
        LyricsEmptyHint.Text = "正在加载歌词…";
        LyricsEmptyHint.Visibility = Visibility.Visible;
        UpdateLikeButton();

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
            var result = await _music.GetPlayUrlWithFallbackAsync(track.Id, _preferredQuality, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(result.Url))
            {
                MusicStatusText.Text = string.IsNullOrWhiteSpace(result.Message) ? "无法获取播放地址：该歌曲暂无版权或需要会员。" : "无法播放：" + result.Message;
                PlayPauseButton.Content = "播放";
                PlayPauseButton.IsEnabled = true;
                return;
            }
            NowPlayingTrialBadge.Visibility = result.Trial ? Visibility.Visible : Visibility.Collapsed;
            NowPlayingTrialText.Text = "试听";
            if (!string.IsNullOrWhiteSpace(track.CoverUrl))
            {
                try
                {
                    var cover = new BitmapImage(new Uri(track.CoverUrl));
                    NowPlayingCover.Source = cover;
                    LyricsCover.Source = new BitmapImage(new Uri(track.CoverUrl));
                }
                catch { }
            }
            // 旧源仍在 Opening 时不要替换 Source，否则 MediaPlayer 可能长期停在 Opening。
            // 等待期间若用户又点了歌，本次任务会因 cts 取消而退出，由最新一次调用接管。
            var waitStart = Environment.TickCount64;
            while (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Opening)
            {
                if (Environment.TickCount64 - waitStart > 20000)
                {
                    Log.Warn("等待上一首音频打开超时（20 秒），尝试切换");
                    break;
                }
                await Task.Delay(40, cts.Token);
            }
            if (cts.IsCancellationRequested) return;
            try { _player.Pause(); } catch { }
            _player.Source = null;
            _player.Source = MediaSource.CreateFromUri(new Uri(result.Url));
            _loadedTrackId = track.Id;
            _loadedQuality = _preferredQuality;
            _loadedLevel = result.Level;
            _player.Play();
            Log.Info($"网易云播放：{track.Name}（id={track.Id}，level={result.Level}，trial={result.Trial}）");
            PlayPauseButton.Content = "暂停";
            PlayPauseButton.IsEnabled = true;
            NowPlayingProgress.IsEnabled = true;
            MusicStatusText.Text = result.Trial
                ? $"正在试听片段：{track.Name}（完整版需要网易云会员）"
                : $"正在播放：{track.Name} · 音质 {(string.IsNullOrWhiteSpace(result.Level) ? "标准" : result.Level)}";
            _ = LoadLyricsAsync(track, cts.Token);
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
        var next = _playMode switch
        {
            PlayMode.Single => _queueIndex,
            PlayMode.Shuffle when _queue.Count > 1 => NextRandomIndex(),
            _ => (_queueIndex + 1) % _queue.Count
        };
        await PlayQueueItemAsync(next);
    }

    private int NextRandomIndex()
    {
        if (_queue.Count <= 1) return Math.Max(0, _queueIndex);
        int next;
        var guard = 0;
        do { next = Random.Shared.Next(_queue.Count); } while (next == _queueIndex && ++guard < 16);
        return next;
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
            PlayPauseButton.Content = _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing ? "暂停" : "播放";
        }
        catch { }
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
            UpdateLyricHighlight();
        }
        catch { }
    }

    private void NowPlayingProgress_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressProgressEvent) return;
        if (_player.Source is null || _durationSeconds <= 0) return;
        try { _player.PlaybackSession.Position = TimeSpan.FromSeconds(Math.Clamp(e.NewValue, 0, _durationSeconds)); } catch { }
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        try { _player.Volume = Math.Clamp(e.NewValue / 100.0, 0, 1); } catch { }
    }

    private void UpdateLikeButton()
    {
        var liked = _currentTrack is not null && _likedIds.Contains(_currentTrack.Id);
        LikeButton.Content = liked ? "已喜欢" : "喜欢";
    }

    private async void LikeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null)
        {
            ShowMusicMessage("先播放一首歌再收藏。");
            return;
        }
        if (!_music.IsLoggedIn || _account is null)
        {
            ShowMusicMessage("请先登录网易云音乐，再收藏到「我喜欢的音乐」。");
            return;
        }
        var id = _currentTrack.Id;
        var next = !_likedIds.Contains(id);
        try
        {
            await _music.LikeSongAsync(id, next);
            if (next) _likedIds.Add(id); else _likedIds.Remove(id);
            UpdateLikeButton();
            ShowMusicMessage(next ? $"已将「{_currentTrack.Name}」添加到「我喜欢的音乐」。" : $"已取消喜欢「{_currentTrack.Name}」。");
        }
        catch (Exception ex)
        {
            ShowMusicMessage("收藏操作失败：" + ex.Message);
        }
    }

    private void PlayModeButton_Click(object sender, RoutedEventArgs e)
    {
        _playMode = _playMode switch { PlayMode.Order => PlayMode.Shuffle, PlayMode.Shuffle => PlayMode.Single, _ => PlayMode.Order };
        PlayModeButton.Content = _playMode switch { PlayMode.Order => "列表循环", PlayMode.Shuffle => "随机播放", _ => "单曲循环" };
        ShowMusicMessage("播放模式：" + PlayModeButton.Content);
    }

    private void QualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) return;
        _preferredQuality = tag switch
        {
            "standard" => NetEaseQuality.Standard, "higher" => NetEaseQuality.Higher, "exhigh" => NetEaseQuality.ExHigh,
            "lossless" => NetEaseQuality.Lossless, "hires" => NetEaseQuality.HiRes, "jyeffect" => NetEaseQuality.JyeEffect,
            "sky" => NetEaseQuality.Sky, "jymaster" => NetEaseQuality.JYMaster, _ => NetEaseQuality.ExHigh
        };
        if (_player.Source is not null) ShowMusicMessage("音质偏好已更新，从下一首 / 下次播放起生效。");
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
        if (_queue.Count == 0) { ShowMusicMessage("播放队列为空。"); return; }
        var next = _playMode == PlayMode.Shuffle ? NextRandomIndex() : (_queueIndex + 1 + _queue.Count) % _queue.Count;
        await PlayQueueItemAsync(next);
    }

    private async void PreviousTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_queue.Count == 0) { ShowMusicMessage("播放队列为空。"); return; }
        await PlayQueueItemAsync((_queueIndex - 1 + _queue.Count) % _queue.Count);
    }

    // ------------------------------------------------------------------ 登录（扫码 / 手机号密码 / 短信验证码 / Cookie）

    private async Task ShowLoginDialogAsync()
    {
        if (_qrDialogOpen) return;
        _qrDialogOpen = true;
        DispatcherQueueTimer? timer = null;
        CancellationTokenSource? cts = null;
        NetEaseQrLogin? qrSession = null;
        var qrImage = new Image { Width = 210, Height = 210, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
        var loginStatus = new TextBlock { Text = "", TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Opacity = 0.85 };
        var modeCombo = new ComboBox { Header = "登录方式", SelectedIndex = 0, MinWidth = 220 };
        foreach (var mode in new[] { "扫码登录（默认）", "手机号 + 密码", "手机号 + 验证码", "Cookie 登录" }) modeCombo.Items.Add(mode);

        var qrPanel = new StackPanel { Spacing = 8 };
        qrPanel.Children.Add(qrImage);
        var qrHint = new TextBlock { Text = "用网易云音乐 App 扫一扫登录", FontSize = 11.5, Opacity = 0.75, TextAlignment = TextAlignment.Center };
        qrPanel.Children.Add(qrHint);

        var passwordPanel = new StackPanel { Spacing = 6 };
        var phoneBox = new TextBox { Header = "手机号", PlaceholderText = "纯数字手机号" };
        var passwordBox = new PasswordBox { Header = "密码", PlaceholderText = "网易云音乐登录密码" };
        var passwordButton = new Button { Content = "登录", HorizontalAlignment = HorizontalAlignment.Left };
        passwordPanel.Children.Add(phoneBox); passwordPanel.Children.Add(passwordBox); passwordPanel.Children.Add(passwordButton);

        var captchaPanel = new StackPanel { Spacing = 6 };
        var smsPhoneBox = new TextBox { Header = "手机号", PlaceholderText = "纯数字手机号" };
        var sendCodeButton = new Button { Content = "发送验证码", HorizontalAlignment = HorizontalAlignment.Left };
        var captchaBox = new TextBox { Header = "短信验证码", PlaceholderText = "收到的验证码" };
        var captchaButton = new Button { Content = "登录", HorizontalAlignment = HorizontalAlignment.Left };
        captchaPanel.Children.Add(smsPhoneBox); captchaPanel.Children.Add(sendCodeButton); captchaPanel.Children.Add(captchaBox); captchaPanel.Children.Add(captchaButton);

        var cookiePanel = new StackPanel { Spacing = 6 };
        var cookieBox = new TextBox
        {
            Header = "网易云音乐 Cookie", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 96, MaxHeight = 160,
            PlaceholderText = "从已登录网页 F12 复制：MUSIC_U=...; __csrf=...  （也可只贴 MUSIC_U=...）"
        };
        var cookieButton = new Button { Content = "使用 Cookie 登录", HorizontalAlignment = HorizontalAlignment.Left };
        cookiePanel.Children.Add(cookieBox); cookiePanel.Children.Add(cookieButton);
        foreach (var p in new[] { passwordPanel, captchaPanel, cookiePanel }) p.Visibility = Visibility.Collapsed;

        var panel = new StackPanel { Spacing = 8, Width = 340, HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(modeCombo); panel.Children.Add(qrPanel); panel.Children.Add(passwordPanel);
        panel.Children.Add(captchaPanel); panel.Children.Add(cookiePanel); panel.Children.Add(loginStatus);
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = ElementTheme.Dark,
            Title = "登录网易云音乐", Content = panel, CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close
        };

        async Task<bool> FinishLoginAsync()
        {
            try { NetEaseCookieStore.Save(_music.ExportCookieJson()); } catch (Exception ex) { Log.Warn("保存网易云登录凭据失败", ex); }
            try { var acc = await _music.GetAccountAsync(); if (acc is not null) _account = acc; } catch { }
            timer?.Stop();
            dialog.Hide();
            return true;
        }

        void ShowPanel(UIElement target)
        {
            qrPanel.Visibility = ReferenceEquals(target, qrPanel) ? Visibility.Visible : Visibility.Collapsed;
            passwordPanel.Visibility = ReferenceEquals(target, passwordPanel) ? Visibility.Visible : Visibility.Collapsed;
            captchaPanel.Visibility = ReferenceEquals(target, captchaPanel) ? Visibility.Visible : Visibility.Collapsed;
            cookiePanel.Visibility = ReferenceEquals(target, cookiePanel) ? Visibility.Visible : Visibility.Collapsed;
        }

        async Task EnsureQrAsync()
        {
            if (qrSession is not null) return;
            try
            {
                qrSession = await _music.CreateQrLoginAsync();
                qrImage.Source = await RenderQrAsync(qrSession.Url);
                qrHint.Text = "用网易云音乐 App 扫一扫登录";
                loginStatus.Text = "等待扫码…";
                timer?.Start();
            }
            catch (Exception ex)
            {
                loginStatus.Text = "生成二维码失败：" + ex.Message;
            }
        }

        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        var polling = false;
        timer.Tick += async (_, _) =>
        {
            if (polling || qrSession is null) return;
            polling = true;
            try
            {
                var result = await _music.PollQrLoginAsync(qrSession.Key);
                if (result.Code == 803) { qrHint.Text = "登录成功"; await FinishLoginAsync(); }
                else if (result.Code == 800) { qrHint.Text = "二维码已过期，切换登录方式再切回可刷新。"; timer.Stop(); }
                else if (result.Code == 802) qrHint.Text = "已扫码，请在手机上确认登录…";
                else qrHint.Text = "等待扫码…";
            }
            catch (Exception ex) { loginStatus.Text = "轮询登录状态失败：" + ex.Message; }
            finally { polling = false; }
        };

        modeCombo.SelectionChanged += async (_, _) =>
        {
            qrSession = null;
            timer.Stop();
            qrImage.Source = null;
            loginStatus.Text = "";
            switch (modeCombo.SelectedIndex)
            {
                case 0: ShowPanel(qrPanel); await EnsureQrAsync(); break;
                case 1: ShowPanel(passwordPanel); break;
                case 2: ShowPanel(captchaPanel); break;
                default: ShowPanel(cookiePanel); break;
            }
        };

        passwordButton.Click += async (_, _) =>
        {
            loginStatus.Text = "正在登录…";
            try { await _music.LoginByPhonePasswordAsync(phoneBox.Text.Trim(), passwordBox.Password); await FinishLoginAsync(); }
            catch (Exception ex) { loginStatus.Text = "登录失败：" + ex.Message; }
        };
        sendCodeButton.Click += async (_, _) =>
        {
            loginStatus.Text = "正在发送验证码…";
            try { await _music.SendSmsCaptchaAsync(smsPhoneBox.Text.Trim()); loginStatus.Text = "验证码已发送，请查收短信。"; }
            catch (Exception ex) { loginStatus.Text = "发送验证码失败：" + ex.Message; }
        };
        captchaButton.Click += async (_, _) =>
        {
            loginStatus.Text = "正在登录…";
            try { await _music.LoginByPhoneCaptchaAsync(smsPhoneBox.Text.Trim(), captchaBox.Text.Trim()); await FinishLoginAsync(); }
            catch (Exception ex) { loginStatus.Text = "登录失败：" + ex.Message; }
        };
        cookieButton.Click += async (_, _) =>
        {
            var raw = cookieBox.Text.Trim();
            if (raw.Length == 0) { loginStatus.Text = "请先粘贴 Cookie。"; return; }
            loginStatus.Text = "正在校验 Cookie…";
            try
            {
                if (raw.StartsWith("{", StringComparison.Ordinal))
                {
                    _music.ImportCookieJson(raw);
                }
                else
                {
                    var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var part in raw.Split(';'))
                    {
                        var idx = part.IndexOf('=');
                        if (idx <= 0) continue;
                        var k = part[..idx].Trim();
                        var v = part[(idx + 1)..].Trim();
                        if (k.Length > 0 && v.Length > 0) cookies[k] = v;
                    }
                    if (cookies.Count == 0) { loginStatus.Text = "Cookie 格式无法识别。"; return; }
                    _music.ImportCookieJson(System.Text.Json.JsonSerializer.Serialize(cookies));
                }
                var acc = await _music.GetAccountAsync();
                if (acc is null) { loginStatus.Text = "Cookie 无效或已过期。"; return; }
                await FinishLoginAsync();
            }
            catch (Exception ex) { loginStatus.Text = "Cookie 登录失败：" + ex.Message; }
        };

        cts = new CancellationTokenSource();
        _ = cts; // 保留取消源生命周期（当前对话框直接 Hide 结束轮询）
        ShowPanel(qrPanel);
        await EnsureQrAsync();
        try { await dialog.ShowAsync(); }
        finally
        {
            timer.Stop();
            timer = null;
            qrSession = null;
            _qrDialogOpen = false;
        }

        if (_music.IsLoggedIn)
        {
            _homeLoaded = false;
            UpdateMusicAccountUi();
            await RefreshNetEaseAccountAsync();
            await LoadMusicHomeAsync();
            _ = RefreshLikedIdsAsync();
            ShowMusicMessage("网易云音乐登录成功。");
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

    // ------------------------------------------------------------------ 添加到歌单

    private async void AddToPlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null) { ShowMusicMessage("先播放一首歌，再添加到歌单。"); return; }
        if (!_music.IsLoggedIn || _account is null) { ShowMusicMessage("请先登录网易云音乐，再添加到歌单。"); return; }
        if (_myPlaylists.Count == 0)
        {
            try
            {
                var mine = await _music.GetUserPlaylistsAsync(_account.UserId);
                _myPlaylists.Clear(); _myPlaylists.AddRange(mine);
                PopulatePlaylistLists();
            }
            catch (Exception ex) { ShowMusicMessage("获取歌单失败：" + ex.Message); return; }
        }
        var addable = _myPlaylists.Where(p => p.SpecialType != 5).ToList();
        var nameBox = new TextBox { Header = "新建歌单（可选）", PlaceholderText = "输入新歌单名称；留空则添加到所选歌单" };
        ComboBox? combo = null;
        var panel = new StackPanel { Spacing = 8, Width = 320 };
        if (addable.Count > 0)
        {
            combo = new ComboBox { Header = "选择歌单", ItemsSource = addable.Select(p => p.Name).ToList(), SelectedIndex = 0 };
            panel.Children.Add(combo);
        }
        panel.Children.Add(nameBox);
        var error = new TextBlock { Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0xB4, 0xAD)), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = ElementTheme.Dark,
            Title = $"添加「{_currentTrack.Name}」到歌单", Content = panel,
            PrimaryButtonText = addable.Count > 0 ? "添加到所选歌单" : "添加到歌单",
            SecondaryButtonText = "新建并添加", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var newName = (nameBox.Text ?? "").Trim();
                if (newName.Length > 0)
                {
                    // 填了名称就优先新建并添加。
                    await CreatePlaylistAndAddAsync(newName, _currentTrack.Id);
                    return;
                }
                if (addable.Count == 0 || combo is null || combo.SelectedIndex < 0)
                {
                    args.Cancel = true; error.Text = "请选择歌单，或填写新歌单名称。"; error.Visibility = Visibility.Visible; return;
                }
                await _music.AddToPlaylistAsync(addable[combo.SelectedIndex].Id, new[] { _currentTrack.Id });
                ShowMusicMessage($"已将「{_currentTrack.Name}」添加到歌单「{addable[combo.SelectedIndex].Name}」。");
                await LoadMusicHomeAsync();
            }
            catch (Exception ex)
            {
                args.Cancel = true; error.Text = "添加失败：" + ex.Message; error.Visibility = Visibility.Visible;
            }
            finally { deferral.Complete(); }
        };
        dialog.SecondaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var newName = (nameBox.Text ?? "").Trim();
                if (newName.Length == 0)
                {
                    args.Cancel = true; error.Text = "请填写新歌单名称。"; error.Visibility = Visibility.Visible; return;
                }
                await CreatePlaylistAndAddAsync(newName, _currentTrack.Id);
            }
            catch (Exception ex)
            {
                args.Cancel = true; error.Text = "新建歌单失败：" + ex.Message; error.Visibility = Visibility.Visible;
            }
            finally { deferral.Complete(); }
        };
        await dialog.ShowAsync();
    }

    private async Task CreatePlaylistAndAddAsync(string name, long trackId)
    {
        if (_account is null) { ShowMusicMessage("请先登录网易云音乐。"); return; }
        var id = await _music.CreatePlaylistAsync(name);
        await _music.AddToPlaylistAsync(id, new[] { trackId });
        ShowMusicMessage($"已新建歌单「{name}」并添加当前歌曲。");
        try
        {
            var mine = await _music.GetUserPlaylistsAsync(_account.UserId);
            _myPlaylists.Clear(); _myPlaylists.AddRange(mine);
            PopulatePlaylistLists();
        }
        catch (Exception ex) { Log.Warn("刷新歌单列表失败", ex); }
        await LoadMusicHomeAsync();
    }

    private void ShowMusicMessage(string message)
    {
        FooterStatusText.Text = message;
        MusicStatusText.Text = message;
        HomeStatusText.Text = message;
    }

    // ------------------------------------------------------------------ 音乐导航

    private void MusicNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItemContainer as NavigationViewItem)?.Tag as string;
        if (tag is "home" or "search" or "mine" or "lyrics")
        {
            _currentMusicTab = tag;
            ShowMusicView(tag);
        }
    }

    private void ShowMusicView(string tag)
    {
        MusicHomePane.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed;
        MusicSearchPane.Visibility = tag == "search" ? Visibility.Visible : Visibility.Collapsed;
        MusicMinePane.Visibility = tag == "mine" ? Visibility.Visible : Visibility.Collapsed;
        MusicLyricsPane.Visibility = tag == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
        MusicTrackListPane.Visibility = Visibility.Collapsed;
        if (tag == "lyrics") UpdateLyricHighlight();
    }

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
        var total = (int)Math.Floor(seconds);
        return $"{total / 60:00}:{total % 60:00}";
    }
}
