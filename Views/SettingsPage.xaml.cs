using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using MicLauncher.Services;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace MicLauncher.Views;

public sealed partial class SettingsPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;
    private bool _loading;
    private bool _creditsLoading;
    // 重入守卫：更新安装 / Java 下载都别让用户连点两次并发执行。
    private bool _updateInstalling;
    private bool _javaInstalling;
    private ClientIdProfile? _currentProfile;
    private SettingsSection _section = SettingsSection.Root;

    private enum SettingsSection { Root, Game, Download, Update, MsLogin, Behavior, Appearance, Activation, About }

    public SettingsPage()
    {
        InitializeComponent();
        AboutVersionText.Text = $"MicLauncher {AppInfo.Version}";
        AboutBuildText.Text = $"BUILD {AppInfo.Version}";
    }

    public Task OnShownAsync()
    {
        // 主题色变更后重建页面时，恢复到之前所在的设置子页（通常是「外观」）。
        var keepTag = _shell.PendingSettingsSectionTag;
        _shell.PendingSettingsSectionTag = "";
        if (keepTag != "" && _section == SettingsSection.Root)
        {
            _section = keepTag switch
            {
                "game" => SettingsSection.Game,
                "download" => SettingsSection.Download,
                "update" => SettingsSection.Update,
                "mslogin" => SettingsSection.MsLogin,
                "behavior" => SettingsSection.Behavior,
                "appearance" => SettingsSection.Appearance,
                "activation" => SettingsSection.Activation,
                "about" => SettingsSection.About,
                _ => SettingsSection.Root
            };
        }
        ApplySectionVisibility();
        BuildBreadcrumb();
        LoadValues();
        ApplyThemeGateUi();
        _ = RefreshThemeGateAsync();
        // 重新进入设置页时若正停在「关于」，刷新鸣谢（有 60 秒缓存，不会每次都请求）。
        if (_section == SettingsSection.About) _ = LoadCreditsAsync(force: false);
        if (_section == SettingsSection.Activation) _ = ActivationHost.OnShownAsync();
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
            ClientProfileCombo.ItemsSource = ClientIdCatalog.Profiles;
            var profile = ClientIdCatalog.FindByKey(s.MsaProfile)
                          ?? ClientIdCatalog.FindByClientId(s.MsaClientId)
                          ?? ClientIdCatalog.Profiles.FirstOrDefault(x => !x.RequiresInput);
            if (profile is not null && profile.RequiresInput && string.IsNullOrWhiteSpace(s.MsaClientId))
                profile = ClientIdCatalog.Profiles.FirstOrDefault(x => !x.RequiresInput) ?? profile;
            _currentProfile = profile;
            ClientProfileCombo.SelectedItem = profile;
            UpdateThirdPartyNotice(profile);
            MemoryBox.Value = Math.Clamp(s.MemoryMb, 1024, 65536);
            ThreadsBox.Value = Math.Clamp(s.DownloadThreads, 4, 64);
            SourceCombo.SelectedIndex = s.DownloadSource == "BMCLAPI" ? 1 : 0;

            var updateTag = s.UpdateSource is "GitHub" or "Mirror" ? s.UpdateSource : "Official";
            UpdateSourceCombo.SelectedItem = UpdateSourceCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(x => (string?)x.Tag == updateTag);
            UpdateMirrorBox.Text = s.UpdateMirror;
            UpdateMirrorBox.Visibility = updateTag == "Mirror" ? Visibility.Visible : Visibility.Collapsed;
            UpdateChannelCombo.SelectedItem = UpdateChannelCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(x => (string?)x.Tag == (s.UpdateChannel is "Beta" or "Priority" ? s.UpdateChannel : "Latest"));
            UpdateStatus.Text = $"当前版本 v{AppInfo.Version}。尚未检查更新。";
            AutoUpdateToggle.IsOn = s.AutoCheckUpdates;
            NoticePopupToggle.IsOn = s.ShowServerNotices;

            HideAfterLaunchToggle.IsOn = s.HideAfterLaunch;
            OverlayEnabledToggle.IsOn = s.OverlayEnabled;
            CommunityFuzzyToggle.IsOn = s.CommunityFuzzySearch;
            CommunityTranslateToggle.IsOn = s.CommunityChineseToEnglish;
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

    // ---------------- 外观：主题色（仅已激活用户可用） ----------------
    // 未激活：根列表「外观」卡片置灰、副标题「主题色 · 激活后可用」，不可进入；即使直接进入分区，控件也全部禁用。
    // 激活：许可证服务端校验有效 → 用许可证哈希解密服务端下发的加密主题包 → 解锁调色板，入口亮起可用。
    private bool _themeRefreshing;
    private bool _themeUiUpdating;

    /// <summary>按主题色解锁状态刷新「外观」入口与分区（未解锁 = 置灰不可用）。</summary>
    private void ApplyThemeGateUi()
    {
        var unlocked = ThemeService.IsUnlocked;
        _themeUiUpdating = true;
        try
        {
            RootAppearanceButton.IsEnabled = unlocked;
            RootAppearanceButton.Opacity = unlocked ? 1.0 : 0.45;
            AppearanceRootDesc.Text = unlocked ? "主题色（仅更改启动器）" : "主题色 · 激活后可用";
            ToolTipService.SetToolTip(RootAppearanceButton, unlocked
                ? "设置主题色"
                : "激活后可用");

            AccentCombo.Items.Clear();
            var options = ThemeService.Options;
            var currentKey = ThemeService.CurrentKey;
            ComboBoxItem? selected = null;
            foreach (var opt in options)
            {
                var item = new ComboBoxItem { Content = unlocked ? opt.Name : "激活后可用", Tag = opt.Key };
                AccentCombo.Items.Add(item);
                if (string.Equals(opt.Key, currentKey, StringComparison.OrdinalIgnoreCase)) selected = item;
            }
            if (unlocked && ThemeService.HasCustomAccent)
            {
                var customItem = new ComboBoxItem { Content = "自定义颜色", Tag = "Custom" };
                AccentCombo.Items.Add(customItem);
                if (string.Equals(currentKey, "Custom", StringComparison.OrdinalIgnoreCase)) selected = customItem;
            }
            AccentCombo.SelectedItem = selected ?? (AccentCombo.Items.Count > 0 ? AccentCombo.Items[0] : null);
            AccentCombo.IsEnabled = unlocked;
            AppearancePreviewCard.Opacity = unlocked ? 1.0 : 0.45;
            AppearancePreviewCard.IsHitTestVisible = unlocked;
            AppearanceDesc.Text = unlocked
                ? "仅更改 MicLauncher 的强调色，不会影响 Windows 主题或系统强调色。"
                : "激活后可用：请先激活数字许可证。";
            AppearanceHint.Text = unlocked
                ? "主题色仅对 MicLauncher 生效；不会更改 Windows 主题或系统强调色。"
                : "该功能仅向已激活用户开放。";
            UpdateCustomAppearanceUi();
        }
        finally
        {
            _themeUiUpdating = false;
        }
    }

    /// <summary>进入设置页时刷新许可证状态并同步主题色解锁；解锁状态变化时重建设置页（应用/收回主题色）。</summary>
    private async Task RefreshThemeGateAsync()
    {
        if (_themeRefreshing) return;
        _themeRefreshing = true;
        try
        {
            var wasUnlocked = ThemeService.IsUnlocked;
            var nowUnlocked = await _shell.SyncThemeWithLicenseAsync();
            _themeRefreshing = false;
            if (nowUnlocked != wasUnlocked)
            {
                var keep = _section == SettingsSection.Appearance ? "appearance" : "";
                await _shell.ReloadAfterThemeChangeAsync(keep);
                return;
            }
            ApplyThemeGateUi();
        }
        catch (Exception ex)
        {
            Log.Warn("刷新主题色激活状态失败", ex);
            _themeRefreshing = false;
            ApplyThemeGateUi();
        }
    }

    private void AccentCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _themeUiUpdating) return;
        if (AccentCombo.SelectedItem is not ComboBoxItem item) return;
        if (!ThemeService.IsUnlocked)
        {
            // 未激活：任何尝试选择都会被拒绝并恢复为「跟随系统」。
            ApplyThemeGateUi();
            return;
        }
        var key = (string?)item.Tag ?? "System";
        if (!ThemeService.TrySelect(key, out var error))
        {
            SaveStatus.Text = error;
            ApplyThemeGateUi();
            return;
        }
        Save("主题色已更新");
        // 资源变化后重建设置页（回到「外观」子页），确保预览与其它页面都用新主题色重新绘制。
        _ = ReloadForThemeChangeAsync("appearance");
    }

    private async Task ReloadForThemeChangeAsync(string sectionTag)
    {
        await Task.Yield();
        await _shell.ReloadAfterThemeChangeAsync(sectionTag);
    }

    // ---------------- 外观 › 自定义强调色（色盘） + 自定义背景图（加密外观包） ----------------
    private static Windows.UI.Color ParseUiColor(string hex)
    {
        var s = (hex ?? "").Trim().TrimStart('#');
        if (s.Length == 8) s = s[2..];
        if (s.Length != 6) s = "2F7DE1";
        try
        {
            return Microsoft.UI.ColorHelper.FromArgb(255,
                Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16));
        }
        catch
        {
            return Microsoft.UI.ColorHelper.FromArgb(255, 0x2F, 0x7D, 0xE1);
        }
    }

    private static BitmapImage? BitmapFromDataUrl(string dataUrl)
    {
        try
        {
            var comma = dataUrl.IndexOf(',');
            if (comma < 0) return null;
            var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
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
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按解锁状态 / 已解密的加密外观包刷新色盘色块与背景预览。</summary>
    private void UpdateCustomAppearanceUi()
    {
        try
        {
            var unlocked = ThemeService.IsUnlocked;
            CustomAccentButton.IsEnabled = unlocked;
            BackgroundPickButton.IsEnabled = unlocked;
            BackgroundRemoveButton.IsEnabled = unlocked;
            CustomAccentSwatch.Opacity = unlocked ? 1.0 : 0.45;
            BackgroundPickButton.Opacity = unlocked ? 1.0 : 0.55;
            BackgroundRemoveButton.Opacity = unlocked ? 1.0 : 0.55;
            var hex = ThemeService.CustomAccentHex;
            CustomAccentHexText.Text = hex.Length > 0 ? hex + " · 自定义" : "尚未设置自定义颜色（可选色盘任意颜色）";
            CustomAccentSwatch.Background = new SolidColorBrush(ParseUiColor(hex.Length > 0 ? hex : (ThemeService.CurrentKey == "System" ? "#5A5F6A" : "#2F7DE1")));
            var bg = ThemeService.BackgroundDataUrl;
            var hasBg = bg.Length > 0;
            BackgroundRemoveButton.Visibility = hasBg ? Visibility.Visible : Visibility.Collapsed;
            BackgroundEmptyText.Visibility = hasBg ? Visibility.Collapsed : Visibility.Visible;
            BackgroundPreview.Source = hasBg ? BitmapFromDataUrl(bg) : null;
            if (!hasBg) BackgroundStatusText.Text = "";
        }
        catch (Exception ex)
        {
            Log.Warn("刷新自定义外观 UI 失败", ex);
        }
    }

    private async void CustomAccent_Click(object sender, RoutedEventArgs e)
    {
        if (!ThemeService.IsUnlocked)
        {
            _shell.Toast("外观 · 激活后可用", "请先激活数字许可证。", ToastKind.Info);
            return;
        }
        var current = (ThemeService.CustomAccentHex is { Length: 7 } h) ? h : "#2F7DE1";
        var picker = new ColorPicker
        {
            IsAlphaEnabled = false,
            IsHexInputVisible = true,
            IsColorChannelTextInputVisible = true,
            Color = ParseUiColor(current),
            MinWidth = 320
        };
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "选择自定义强调色",
            Content = picker,
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var hex = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
        try
        {
            var (ok, err) = await ThemeService.SetCustomAccentAsync(hex);
            if (!ok)
            {
                _shell.Toast("保存自定义颜色失败", err, ToastKind.Error);
                return;
            }
            Save("自定义强调色已更新");
            await ReloadForThemeChangeAsync("appearance");
        }
        catch (Exception ex)
        {
            Log.Warn("设置自定义强调色失败", ex);
            _shell.Toast("设置自定义强调色失败", ex.Message, ToastKind.Error);
        }
    }

    private async void BackgroundPick_Click(object sender, RoutedEventArgs e)
    {
        if (!ThemeService.IsUnlocked)
        {
            _shell.Toast("外观 · 激活后可用", "请先激活数字许可证。", ToastKind.Info);
            return;
        }
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                ViewMode = PickerViewMode.Thumbnail
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".bmp");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_shell));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            BackgroundStatusText.Text = "正在压缩并加密背景图…";
            var bytes = await File.ReadAllBytesAsync(file.Path);
            if (bytes.Length > 20 * 1024 * 1024)
            {
                BackgroundStatusText.Text = "";
                _shell.Toast("图片太大", "请选择 20MB 以内的图片。", ToastKind.Error);
                return;
            }
            var dataUrl = CompressBackgroundToJpegDataUrl(bytes, 1280, 82);
            if (dataUrl is null)
            {
                BackgroundStatusText.Text = "";
                _shell.Toast("无法处理图片", "请换一张 PNG / JPG / WebP / BMP 图片重试。", ToastKind.Error);
                return;
            }
            var (ok, err) = await ThemeService.SetBackgroundAsync(dataUrl);
            if (!ok)
            {
                BackgroundStatusText.Text = "";
                _shell.Toast("保存背景失败", err, ToastKind.Error);
                return;
            }
            Save("自定义背景图已更新（已加密上传并缓存）");
            UpdateCustomAppearanceUi();
            BackgroundStatusText.Text = "已应用并加密保存";
        }
        catch (Exception ex)
        {
            Log.Warn("设置自定义背景失败", ex);
            BackgroundStatusText.Text = "";
            _shell.Toast("设置自定义背景失败", ex.Message, ToastKind.Error);
        }
    }

    private async void BackgroundRemove_Click(object sender, RoutedEventArgs e)
    {
        if (!ThemeService.IsUnlocked) return;
        try
        {
            var (ok, err) = await ThemeService.SetBackgroundAsync(null);
            if (!ok)
            {
                _shell.Toast("移除背景失败", err, ToastKind.Error);
                return;
            }
            Save("已移除自定义背景图");
            UpdateCustomAppearanceUi();
            BackgroundStatusText.Text = "已恢复无背景";
        }
        catch (Exception ex)
        {
            Log.Warn("移除自定义背景失败", ex);
            _shell.Toast("移除背景失败", ex.Message, ToastKind.Error);
        }
    }

    /// <summary>把用户选择的背景图缩放（最大宽 1280）并压成 JPEG 小图 dataURL；失败返回 null。</summary>
    private static string? CompressBackgroundToJpegDataUrl(byte[] bytes, int maxWidth, long quality)
    {
        try
        {
            using var msIn = new MemoryStream(bytes);
            using var img = System.Drawing.Image.FromStream(msIn);
            var w = img.Width;
            var h = img.Height;
            if (w <= 0 || h <= 0) return null;
            if (w > maxWidth)
            {
                h = (int)Math.Round(h * (maxWidth / (double)w));
                w = maxWidth;
            }
            using var bmp = new System.Drawing.Bitmap(w, h);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, 0, 0, w, h);
            }
            var codec = Array.Find(System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders(), c => c.MimeType == "image/jpeg");
            if (codec is null) return null;
            using var encParams = new System.Drawing.Imaging.EncoderParameters(1);
            encParams.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            using var msOut = new MemoryStream();
            bmp.Save(msOut, codec, encParams);
            var outBytes = msOut.ToArray();
            if (outBytes.Length > 1_800_000) return null; // 背景小图上限（约 1.8MB，加密包后仍远小于接口上限）
            return "data:image/jpeg;base64," + Convert.ToBase64String(outBytes);
        }
        catch (Exception ex)
        {
            Log.Warn("压缩背景图失败", ex);
            return null;
        }
    }
    // ---------------- 更新 ----------------
    private UpdateInfo? _pendingUpdate;

    private void UpdateSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var tag = (UpdateSourceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Official";
        _state.Settings.UpdateSource = tag;
        UpdateMirrorBox.Visibility = tag == "Mirror" ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        _pendingUpdate = null;
        if (tag != "Official" && _state.Settings.UpdateChannel == "Priority")
        {
            // Priority Beta · 抢先版仅官网源提供：切到非官网源时自动回退到 Latest。
            _state.Settings.UpdateChannel = "Latest";
            var latestItem = UpdateChannelCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(x => (string?)x.Tag == "Latest");
            if (latestItem is not null) UpdateChannelCombo.SelectedItem = latestItem;
            UpdateStatus.Text = $"Priority Beta · 抢先版仅支持官网更新源，已自动切回 Latest 正式版（当前 v{AppInfo.Version}）。";
            Save("更新源已切换；更新通道已切回 Latest");
            return;
        }
        Save("更新源已保存");
    }

    private void UpdateMirror_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.UpdateMirror = UpdateMirrorBox.Text.Trim();
        Save("镜像地址已保存");
    }

    private void UpdateChannel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var tag = (UpdateChannelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Latest";
        var sourceSwitched = false;
        if (tag == "Priority" && _state.Settings.UpdateSource != "Official")
        {
            // Priority Beta · 抢先版仅官网源提供：自动把更新源切回官网。
            _state.Settings.UpdateSource = "Official";
            var officialItem = UpdateSourceCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(x => (string?)x.Tag == "Official");
            if (officialItem is not null) UpdateSourceCombo.SelectedItem = officialItem;
            UpdateMirrorBox.Visibility = Visibility.Collapsed;
            sourceSwitched = true;
        }
        _state.Settings.UpdateChannel = tag is "Beta" or "Priority" ? tag : "Latest";
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        _pendingUpdate = null;
        UpdateStatus.Text = tag switch
        {
            "Beta" => $"已选择 Public Beta / 预发布通道（当前 v{AppInfo.Version}）。点「检查更新」查看预发布版本。",
            "Priority" => $"已选择 Priority Beta · 抢先版（仅已激活用户可用，当前 v{AppInfo.Version}）。点「检查更新」查看抢先版。",
            _ => $"已选择 Latest 正式版通道（当前 v{AppInfo.Version}）。点「检查更新」查看正式版本。"
        };
        Save(tag switch
        {
            "Beta" => "更新通道：Public Beta",
            "Priority" => sourceSwitched ? "更新通道：Priority Beta · 抢先版（更新源已切到官网）" : "更新通道：Priority Beta · 抢先版",
            _ => "更新通道：Latest"
        });
    }

    private void AutoUpdate_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.AutoCheckUpdates = AutoUpdateToggle.IsOn;
        Save(AutoUpdateToggle.IsOn ? "启动时自动检查更新已开启" : "启动时自动检查更新已关闭");
    }

    private void NoticePopup_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.ShowServerNotices = NoticePopupToggle.IsOn;
        Save(NoticePopupToggle.IsOn ? "启动时显示公告与协议更新已开启" : "启动时显示公告与协议更新已关闭");
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        UpdateStatus.Text = "正在检查更新…";
        try
        {
            _pendingUpdate = await _state.Updates.CheckAsync();
            if (_pendingUpdate is null)
            {
                UpdateStatus.Text = $"已是最新版本（v{AppInfo.Version}）。";
            }
            else
            {
                UpdateStatus.Text = $"发现新版本 v{_pendingUpdate.Version}（当前 v{AppInfo.Version}）。";
                InstallUpdateButton.Content = $"下载并安装 {_pendingUpdate.Version}";
                InstallUpdateButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("检查更新失败", ex);
            _pendingUpdate = null;
            UpdateStatus.Text = ex is InvalidOperationException && ex.Message.StartsWith("Priority Beta", StringComparison.Ordinal)
                ? ex.Message
                : "检查更新失败：" + ex.Message;
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        if (_updateInstalling) return;
        _updateInstalling = true;
        InstallUpdateButton.IsEnabled = false;
        var info = _pendingUpdate;
        var task = _shell.ShowTaskProgress($"正在下载更新 {info.Version}", cancelable: true, "正在准备…");
        var progress = new Progress<InstallProgress>(p =>
        {
            var percent = Math.Clamp((int)Math.Round(p.Fraction * 100), 0, 100);
            task.Report(p.Stage, percent, p.Detail);
        });

        try
        {
            var path = await _state.Updates.DownloadInstallerAsync(info, progress, task.Token);
            task.Complete("更新已下载", Path.GetFileName(path));

            var confirmed = await _shell.ConfirmAsync("安装更新",
                $"安装包已下载：{Path.GetFileName(path)}\r\n\r\n" +
                "继续后将关闭当前启动器并运行安装程序，安装位置会沿用上一次的选择。",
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
            _shell.Toast("已取消更新", "已删除未完成的安装包。", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Log.Error("下载更新失败", ex);
            task.Fail($"下载更新失败：{ex.Message}", () =>
            {
                InstallUpdate_Click(this, new RoutedEventArgs());
                return Task.CompletedTask;
            });
            _shell.Toast("下载更新失败", "可在「任务列表」里点继续。", ToastKind.Error);
        }
        finally
        {
            _updateInstalling = false;
            InstallUpdateButton.IsEnabled = _pendingUpdate is not null;
        }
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

    /// <summary>手动触发 Java 下载（设置页入口），进度显示在「任务列表」页。</summary>
    private async void DownloadJava_Click(object sender, RoutedEventArgs e)
    {
        if (_javaInstalling) return;
        _javaInstalling = true;
        try
        {
            await PromptAndInstallJavaAsync();
        }
        finally
        {
            _javaInstalling = false;
        }
    }

    private async Task PromptAndInstallJavaAsync()
    {
        var majors = new[] { 8, 11, 17, 21 };
        var picker = new ComboBox
        {
            MinWidth = 170,
            ItemsSource = majors.Select(x => $"Java {x}").ToList(),
            SelectedIndex = majors.Length - 1
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = "将从 Azul 下载 Zulu JRE 并安装到启动器的数据目录，下载进度显示在「下载列表」页。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(picker);

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "下载 Java 运行时",
            Content = panel,
            PrimaryButtonText = "开始下载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var index = Math.Clamp(picker.SelectedIndex, 0, majors.Length - 1);
        var installed = await LaunchWorkflow.InstallJavaWithTaskAsync(_state, _shell, majors[index]);
        if (!installed) return;

        UpdateJavaDescription();
        SaveStatus.Text = "Java 运行时已更新";
    }

    private async void JavaPath_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var raw = JavaPathBox.Text.Trim().Trim('"');
        var normalized = string.IsNullOrWhiteSpace(raw) ? "" : JavaService.NormalizeJavaPath(raw);
        if (normalized == _state.Settings.JavaPath) return;

        _state.Settings.JavaPath = normalized;
        JavaPathBox.Text = normalized;
        Save("Java 路径已更新，正在重新检测…");

        // 手动指定的路径先单独校验：能识别就报出真实版本，否则直接指出问题，
        // 避免用户只看到一句"未检测到可用 Java"却不知道哪里填错了。
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            var probed = await JavaService.ProbeAsync(normalized);
            if (probed is null)
                _shell.Toast("无法识别该 Java", "请指向 java.exe / javaw.exe，或 Java 安装目录。", ToastKind.Error);
            else
                _shell.Toast("已识别 Java", probed.Display, ToastKind.Success);
        }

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

    private async void ClientProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ClientProfileCombo.SelectedItem is not ClientIdProfile profile) return;

        if (profile.RequiresInput && string.IsNullOrWhiteSpace(profile.ClientId))
        {
            var entered = await PromptForClientIdAsync(profile.Name,
                $"{profile.Name} 的默认 Client ID 未内置。请填写你有权使用的应用 ID；该登录将以第三方应用身份进行。",
                _state.Settings.MsaClientId);
            if (string.IsNullOrWhiteSpace(entered))
            {
                _loading = true;
                ClientProfileCombo.SelectedItem = _currentProfile;
                _loading = false;
                return;
            }

            ApplyProfile(profile, entered);
            return;
        }

        ApplyProfile(profile, profile.ClientId);
    }

    private async void EditClientId_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProfile is null) return;
        var entered = await PromptForClientIdAsync("编辑 Client ID",
            "填写你自己的 Azure 应用 Client ID。保存后会切换为自定义配置。",
            _state.Settings.MsaClientId);
        if (string.IsNullOrWhiteSpace(entered)) return;

        var custom = ClientIdCatalog.FindByKey("custom") ?? ClientIdCatalog.Profiles.LastOrDefault();
        if (custom is null) return;
        ApplyProfile(custom, entered);
        _loading = true;
        ClientProfileCombo.SelectedItem = custom;
        _loading = false;
    }

    private void ApplyProfile(ClientIdProfile profile, string clientId)
    {
        if (!Guid.TryParse(clientId, out _))
        {
            _shell.Toast("客户端 ID 格式不正确",
                "Azure 应用 ID 应该是标准 GUID，例如 xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx。", ToastKind.Error);
            return;
        }

        _currentProfile = profile;
        _state.Settings.MsaProfile = profile.Key;
        _state.Settings.MsaClientId = profile.Key.Equals("mic", StringComparison.OrdinalIgnoreCase) ? "" : clientId.Trim();
        UpdateThirdPartyNotice(profile);
        Save(profile.ThirdParty
            ? $"已切换为 {profile.Name}（第三方 Client ID）"
            : $"已切换为 {profile.Name}");
    }

    private void UpdateThirdPartyNotice(ClientIdProfile? profile)
    {
        ThirdPartyClientNotice.IsOpen = profile?.ThirdParty == true;
        if (profile?.ThirdParty == true)
        {
            ThirdPartyClientNotice.Title = profile.Name + " · 第三方 Client ID";
            ThirdPartyClientNotice.Message =
                "当前使用第三方 Client ID。Microsoft 授权页会显示该应用的名称，登录可用性受该应用及 Microsoft/Mojang 条款约束。MicLauncher 不对您使用第三方 Client ID 的登录负责。";
        }
    }

    private async Task<string?> PromptForClientIdAsync(string profileName, string message, string current)
    {
        var box = new PasswordBox
        {
            Password = current,
            PlaceholderText = "粘贴 Client ID（GUID）",
            Width = 420,
            PasswordRevealMode = PasswordRevealMode.Hidden
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = profileName,
            Content = panel,
            PrimaryButtonText = "使用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        var value = box.Password.Trim();
        if (!Guid.TryParse(value, out _))
        {
            _shell.Toast("客户端 ID 格式不正确", "Client ID 必须是标准 GUID。", ToastKind.Error);
            return null;
        }
        return value;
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

    private void OverlayEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.OverlayEnabled = OverlayEnabledToggle.IsOn;
        Save(OverlayEnabledToggle.IsOn ? "游戏内悬浮面板已开启" : "游戏内悬浮面板已关闭");
    }

    private void CommunityFuzzy_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.CommunityFuzzySearch = CommunityFuzzyToggle.IsOn;
        Save(CommunityFuzzyToggle.IsOn ? "社区搜索：模糊匹配已开启" : "社区搜索：模糊匹配已关闭");
    }

    private void CommunityTranslate_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _state.Settings.CommunityChineseToEnglish = CommunityTranslateToggle.IsOn;
        Save(CommunityTranslateToggle.IsOn ? "社区搜索：中文搜英文已开启" : "社区搜索：中文搜英文已关闭");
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

    private void OpenWebsite_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://www.miclauncher.cn");

    private void OpenDiscord_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://discord.gg/KkjUwCds8");

    private void OpenSupportEmail_Click(object sender, RoutedEventArgs e)
        => OpenUrl("mailto:support@miclauncher.cn");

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

    // ---------------- 设置页层级导航：Windows 设置风格面包屑（设置 › 分类） ----------------

    private void RootItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        var target = tag switch
        {
            "game" => SettingsSection.Game,
            "download" => SettingsSection.Download,
            "update" => SettingsSection.Update,
            "mslogin" => SettingsSection.MsLogin,
            "behavior" => SettingsSection.Behavior,
            "appearance" => SettingsSection.Appearance,
            "activation" => SettingsSection.Activation,
            "about" => SettingsSection.About,
            _ => SettingsSection.Root
        };
        if (target != _section) GoToSection(target);
    }

    private void Breadcrumb_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string tag && tag == "root" && _section != SettingsSection.Root)
            GoToSection(SettingsSection.Root);
    }

    private void GoToSection(SettingsSection section)
    {
        _section = section;
        ApplySectionVisibility();
        BuildBreadcrumb();
        AnimateIn(CurrentSectionElement());
        // 进入「关于」子页时懒加载鸣谢名单（不阻塞设置页初始化/切换）。
        if (section == SettingsSection.About) _ = LoadCreditsAsync(force: false);
        if (section == SettingsSection.Activation) _ = ActivationHost.OnShownAsync();
    }

    private FrameworkElement CurrentSectionElement() => _section switch
    {
        SettingsSection.Game => GameSection,
        SettingsSection.Download => DownloadSection,
        SettingsSection.Update => UpdateSection,
        SettingsSection.MsLogin => MsLoginSection,
        SettingsSection.Behavior => BehaviorSection,
        SettingsSection.Appearance => AppearanceSection,
        SettingsSection.Activation => ActivationSection,
        SettingsSection.About => AboutSection,
        _ => SettingsRootView
    };

    /// <summary>按当前层级统一设置根列表与六个子页的可见性（同一时刻只显示一页）。</summary>
    private void ApplySectionVisibility()
    {
        SettingsRootView.Visibility = _section == SettingsSection.Root ? Visibility.Visible : Visibility.Collapsed;
        GameSection.Visibility = _section == SettingsSection.Game ? Visibility.Visible : Visibility.Collapsed;
        DownloadSection.Visibility = _section == SettingsSection.Download ? Visibility.Visible : Visibility.Collapsed;
        UpdateSection.Visibility = _section == SettingsSection.Update ? Visibility.Visible : Visibility.Collapsed;
        MsLoginSection.Visibility = _section == SettingsSection.MsLogin ? Visibility.Visible : Visibility.Collapsed;
        BehaviorSection.Visibility = _section == SettingsSection.Behavior ? Visibility.Visible : Visibility.Collapsed;
        AppearanceSection.Visibility = _section == SettingsSection.Appearance ? Visibility.Visible : Visibility.Collapsed;
        ActivationSection.Visibility = _section == SettingsSection.Activation ? Visibility.Visible : Visibility.Collapsed;
        AboutSection.Visibility = _section == SettingsSection.About ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 重建面包屑：根级显示「设置」；子页显示「设置 › 分类名」。
    /// 「设置」是可点按钮（回分类列表），当前分类是普通文本；没有单独的返回按钮。
    /// </summary>
    private void BuildBreadcrumb()
    {
        BreadcrumbBar.Children.Clear();
        var label = _section switch
        {
            SettingsSection.Game => "游戏",
            SettingsSection.Download => "下载",
            SettingsSection.Update => "更新",
            SettingsSection.MsLogin => "Microsoft 登录",
            SettingsSection.Behavior => "行为",
            SettingsSection.Appearance => "外观",
            SettingsSection.Activation => "激活",
            SettingsSection.About => "关于",
            _ => ""
        };
        if (_section == SettingsSection.Root)
        {
            BreadcrumbBar.Children.Add(new TextBlock
            {
                Text = "设置", FontSize = 26, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 2)
            });
            return;
        }

        var rootButton = new Button
        {
            Content = "设置", Tag = "root", FontSize = 26, FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(6, 0, 6, 2), MinWidth = 0, MinHeight = 0,
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(rootButton, "返回设置");
        rootButton.Click += Breadcrumb_Click;
        BreadcrumbBar.Children.Add(rootButton);
        BreadcrumbBar.Children.Add(new FontIcon
        {
            Glyph = "\uE76C", FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            Margin = new Thickness(4, 5, 4, 0)
        });
        BreadcrumbBar.Children.Add(new TextBlock
        {
            Text = label, FontSize = 26, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 2)
        });
    }

    // ---------------- 设置 › 关于 › 鸣谢（第三级列表） ----------------

    private async Task LoadCreditsAsync(bool force)
    {
        if (_creditsLoading) return;
        _creditsLoading = true;
        try
        {
            if (!force && CreditsService.TryGetCached(out var cached))
            {
                RenderCredits(cached);
                return;
            }
            ShowCreditsLoading();
            var (ok, items, _) = await CreditsService.GetCreditsAsync(force);
            if (!ok)
            {
                ShowCreditsError();
                return;
            }
            RenderCredits(items);
        }
        catch (Exception ex)
        {
            Log.Warn("加载鸣谢名单失败", ex);
            ShowCreditsError();
        }
        finally
        {
            _creditsLoading = false;
        }
    }

    private void ShowCreditsLoading()
    {
        CreditsLoading.Visibility = Visibility.Visible;
        CreditsRetryButton.Visibility = Visibility.Collapsed;
        CreditsEmptyText.Visibility = Visibility.Collapsed;
        CreditsListPanel.Visibility = Visibility.Collapsed;
    }

    private void ShowCreditsError()
    {
        CreditsLoading.Visibility = Visibility.Collapsed;
        CreditsRetryButton.Visibility = Visibility.Visible;
        CreditsEmptyText.Visibility = Visibility.Collapsed;
        CreditsListPanel.Visibility = Visibility.Collapsed;
    }

    private void RenderCredits(List<CreditItem> items)
    {
        CreditsLoading.Visibility = Visibility.Collapsed;
        CreditsRetryButton.Visibility = Visibility.Collapsed;
        CreditsListPanel.Children.Clear();
        CreditsListPanel.Visibility = Visibility.Collapsed;
        CreditsEmptyText.Visibility = Visibility.Collapsed;
        if (items.Count == 0)
        {
            CreditsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        // 按类型分组：开发者 → 服主 → 赞助者 → 测试人员 → 特别鸣谢；每个名字旁带对应 SVG 钩子（+可选小头像；服主金钩旁带小图标）。
        foreach (var kind in CreditsService.KindOrder)
        {
            var group = items.Where(x => x.Kind == kind).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (group.Count == 0) continue;
            var groupPanel = new StackPanel { Spacing = 6 };
            groupPanel.Children.Add(new TextBlock
            {
                Text = CreditsService.KindLabel(kind),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            foreach (var item in group)
                groupPanel.Children.Add(BuildCreditRow(item, kind));
            CreditsListPanel.Children.Add(groupPanel);
        }

        if (CreditsListPanel.Children.Count == 0)
        {
            CreditsEmptyText.Visibility = Visibility.Visible;
            return;
        }
        CreditsListPanel.Visibility = Visibility.Visible;
    }

    private static FrameworkElement BuildCreditRow(CreditItem item, string kind)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        var avatar = (item.AvatarUrl ?? "").Trim();
        if (avatar.Length > 0)
        {
            var uriText = avatar.StartsWith("//", StringComparison.Ordinal) ? "https:" + avatar
                : avatar.StartsWith("/", StringComparison.Ordinal) ? "https://auth.miclauncher.cn" + avatar
                : avatar;
            if (Uri.TryCreate(uriText, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                try
                {
                    var pic = new PersonPicture { Width = 22, Height = 22, DisplayName = item.Name };
                    var bmp = new BitmapImage { UriSource = uri };
                    bmp.ImageFailed += (_, _) => { try { pic.ProfilePicture = null; } catch { } };
                    pic.ProfilePicture = bmp;
                    row.Children.Add(pic);
                }
                catch (Exception)
                {
                    // 头像加载失败：不影响名字与钩子展示
                }
            }
        }
        row.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        });
        row.Children.Add(new Image
        {
            Source = new SvgImageSource(new Uri(CreditsService.KindHookUri(kind))),
            Width = 17,
            Height = 17,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        // 服主：金钩旁可带小图标（账号中心上传 / 推荐服务器元数据回填的 64×64 小图）。
        if (kind == "owner")
        {
            var iconUrl = (item.IconUrl ?? "").Trim();
            if (iconUrl.Length > 0)
            {
                var uriText = iconUrl.StartsWith("//", StringComparison.Ordinal) ? "https:" + iconUrl
                    : iconUrl.StartsWith("/", StringComparison.Ordinal) ? "https://www.miclauncher.cn" + iconUrl
                    : iconUrl;
                if (Uri.TryCreate(uriText, UriKind.Absolute, out var iconUri) &&
                    (iconUri.Scheme == Uri.UriSchemeHttp || iconUri.Scheme == Uri.UriSchemeHttps))
                {
                    try
                    {
                        row.Children.Add(new Border
                        {
                            Width = 18,
                            Height = 18,
                            CornerRadius = new CornerRadius(5),
                            VerticalAlignment = VerticalAlignment.Center,
                            Background = new ImageBrush
                            {
                                ImageSource = new BitmapImage(iconUri),
                                Stretch = Stretch.UniformToFill
                            }
                        });
                    }
                    catch (Exception)
                    {
                        // 小图标加载失败：不影响名字与钩子展示
                    }
                }
            }
        }
        ToolTipService.SetToolTip(row, CreditsService.KindLabel(kind) + " · " + item.Name);
        return row;
    }

    private async void CreditsRetry_Click(object sender, RoutedEventArgs e)
    {
        await LoadCreditsAsync(force: true);
    }
    private static void AnimateIn(FrameworkElement element)
    {
        element.Opacity = 0;
        var transform = element.RenderTransform as TranslateTransform ?? new TranslateTransform();
        element.RenderTransform = transform;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var slide = new DoubleAnimation
        {
            From = 18, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(fade);
        storyboard.Children.Add(slide);
        storyboard.Begin();
    }
}
