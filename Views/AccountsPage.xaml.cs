using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MicLauncher.Models;
using MicLauncher.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace MicLauncher.Views;

public sealed partial class AccountsPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;
    private bool _loggingIn;
    private CancellationTokenSource? _loginCts;
    private bool _loginCompleted;
    private bool _mlAuthBusy;

    public AccountsPage()
    {
        InitializeComponent();
    }

    public async Task OnShownAsync()
    {
        RebuildAccounts();
        RefreshMlAccount();
        if (_state.MlAuth.HasSession)
        {
            var (ok, _) = await _state.MlAuth.ValidateAsync();
            if (ok)
            {
                RefreshMlAccount();
            }
            else if (!_state.MlAuth.HasSession)
            {
                // 会话失效（401）→ 本地已被清掉
                RefreshMlAccount();
                ShowMlMessage("登录已过期，请重新登录。", false);
            }
        }
    }

    private void RebuildAccounts()
    {
        AccountPanel.Children.Clear();
        AccountCount.Text = $"{_state.Accounts.Count} 个账户";
        EmptyAccountCard.Visibility = _state.Accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClientIdNotice.IsOpen = _state.Accounts.Any(x => x.IsMicrosoft &&
            string.IsNullOrWhiteSpace(x.ClientId));

        foreach (var account in _state.Accounts)
        {
            var selected = ReferenceEquals(account, _state.SelectedAccount);
            var content = new Grid { ColumnSpacing = 12 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new PersonPicture
            {
                Width = 40,
                Height = 40,
                DisplayName = account.Name,
                ProfilePicture = account.Avatar,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(avatar);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
            text.Children.Add(new TextBlock
            {
                Text = account.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            text.Children.Add(new TextBlock
            {
                Text = account.KindName + "  ·  " + ShortUuid(account.Uuid),
                FontSize = 10,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            Grid.SetColumn(text, 1);
            content.Children.Add(text);

            if (selected)
            {
                var badge = new Border
                {
                    Background = new SolidColorBrush(ColorHelper.FromArgb(0x26, 0x7A, 0xD9, 0x8B)),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(7, 2, 7, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "当前",
                        FontSize = 9.5,
                        Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B))
                    }
                };
                Grid.SetColumn(badge, 2);
                content.Children.Add(badge);
            }

            var selectButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(8),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = selected
                    ? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]
                    : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(selected ? 1.4 : 1),
                Content = content,
                Tag = account
            };
            selectButton.Click += (_, _) =>
            {
                _state.SelectedAccount = account;
                RebuildAccounts();
                _shell.Toast("已切换账户", account.Name, ToastKind.Info);
            };

            var skin = new Button
            {
                Content = new FontIcon { Glyph = "\uE790", FontSize = 12 },
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(skin, account.IsMicrosoft ? "刷新正版皮肤" : "更换离线皮肤");
            skin.Click += async (_, _) => await ChangeSkinAsync(account);

            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(remove, "移除此账户");
            remove.Click += async (_, _) => await RemoveAccountAsync(account);

            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(selectButton);
            Grid.SetColumn(skin, 1);
            row.Children.Add(skin);
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);
            AccountPanel.Children.Add(row);
        }
    }

    private static string ShortUuid(string uuid) => uuid.Length >= 8 ? uuid[..8] : uuid;

    private async Task ChangeSkinAsync(Account account)
    {
        if (account.IsMicrosoft)
        {
            var ok = await _state.Skins.RefreshAvatarAsync(account);
            RebuildAccounts();
            _shell.Toast(ok ? "正版皮肤已更新" : "无法获取正版皮肤",
                ok ? "已从 Minecraft 档案重新读取当前皮肤。" : "账户没有可用的皮肤地址，请重新登录。",
                ok ? ToastKind.Success : ToastKind.Info);
            return;
        }

        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add(".png");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_shell));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        var slim = await AskSkinModelAsync(account.SkinSlim);
        if (slim is null) return;

        var skinDir = Path.Combine(ConfigService.RootDirectory, "skins");
        Directory.CreateDirectory(skinDir);
        var target = Path.Combine(skinDir, account.Id + ".png");
        var oldPath = account.SkinPath;
        var oldAvatar = account.Avatar;
        var oldSlim = account.SkinSlim;
        try
        {
            File.Copy(file.Path, target, true);
            account.SkinPath = target;
            account.SkinSlim = slim.Value;
            var ok = await _state.Skins.LoadAvatarAsync(account);
            if (!ok)
            {
                account.SkinPath = oldPath;
                account.Avatar = oldAvatar;
                account.SkinSlim = oldSlim;
                try { File.Delete(target); } catch { }
                _shell.Toast("皮肤格式不正确", "请选择 64×64 或 64×32 的 Minecraft 皮肤 PNG。", ToastKind.Error);
                return;
            }

            _state.SyncAccountsToSettings();
            _state.Config.Save();
            RebuildAccounts();
            _shell.Toast("离线皮肤已保存", "启动器头像已更新；游戏内使用自定义皮肤需要皮肤模组。", ToastKind.Success);
        }
        catch (Exception ex)
        {
            account.SkinPath = oldPath;
            account.Avatar = oldAvatar;
            account.SkinSlim = oldSlim;
            _shell.Toast("无法读取皮肤文件", ex.Message, ToastKind.Error);
        }
    }

    private async Task<bool?> AskSkinModelAsync(bool currentSlim)
    {
        var wide = new RadioButton { Content = "Steve（4 像素手臂）", GroupName = "SkinModel", IsChecked = !currentSlim };
        var slim = new RadioButton { Content = "Alex（3 像素手臂）", GroupName = "SkinModel", IsChecked = currentSlim };
        var panel = new StackPanel { Spacing = 8, MinWidth = 300 };
        panel.Children.Add(new TextBlock { Text = "选择皮肤的手臂模型。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(wide);
        panel.Children.Add(slim);
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "皮肤模型",
            Content = panel,
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return slim.IsChecked == true;
    }

    private async Task RemoveAccountAsync(Account account)
    {
        var ok = await _shell.ConfirmAsync("移除账户",
            $"确定要移除“{account.Name}”吗？\r\n本机保存的登录令牌也会一并删除。", "移除", danger: true);
        if (!ok) return;
        _state.RemoveAccount(account);
        RebuildAccounts();
        _shell.Toast("账户已移除", account.Name, ToastKind.Success);
    }

    private void OfflineNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = OfflineNameBox.Text;
        AddOfflineButton.IsEnabled = text.Length >= 3 && text.Length <= 16 && Regex.IsMatch(text, "^[A-Za-z0-9_]+$");
    }

    private void OfflineNameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && AddOfflineButton.IsEnabled) AddOffline_Click(sender, e);
    }

    private void AddOffline_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var account = _state.AddOfflineAccount(OfflineNameBox.Text);
            OfflineNameBox.Text = "";
            RebuildAccounts();
            _shell.Toast("离线账户已创建", account.Name, ToastKind.Success);
        }
        catch (Exception ex)
        {
            _shell.Toast("无法创建离线账户", ex.Message, ToastKind.Error);
        }
    }

    private async void MicrosoftLogin_Click(object sender, RoutedEventArgs e)
    {
        if (_loggingIn) return;
        string clientId;
        try
        {
            clientId = _state.Auth.ResolveClientId(_state.Settings.MsaClientId);
        }
        catch (Exception ex)
        {
            _shell.Toast("没有可用的 Client ID", ex.Message, ToastKind.Error);
            await ShowClientIdSetupAsync();
            return;
        }
        if (!Guid.TryParse(clientId, out _))
        {
            await ShowClientIdSetupAsync();
            return;
        }

        _loggingIn = true;
        _loginCompleted = false;
        MicrosoftLoginButton.IsEnabled = false;
        _loginCts = new CancellationTokenSource();
        var ct = _loginCts.Token;

        DeviceCodeInfo device;
        try
        {
            device = await _state.Auth.StartDeviceCodeAsync(clientId, ct);
        }
        catch (Exception ex)
        {
            Log.Error("创建 Microsoft 设备码失败", ex);
            _loggingIn = false;
            MicrosoftLoginButton.IsEnabled = true;
            await _shell.ShowMessageAsync("Microsoft 登录失败", ex.Message);
            return;
        }

        var status = new TextBlock
        {
            Text = "正在等待浏览器中的授权…",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var codeText = new TextBlock
        {
            Text = device.UserCode,
            FontSize = 30,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 10)
        };
        var openButton = new HyperlinkButton
        {
            Content = "打开 microsoft.com/link",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var copyButton = new Button
        {
            Content = "复制代码",
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };
        var ring = new ProgressRing { IsActive = true, Width = 20, Height = 20, Margin = new Thickness(0, 8, 0, 0) };

        var panel = new StackPanel { Spacing = 6, MinWidth = 430 };
        panel.Children.Add(new TextBlock
        {
            Text = "在浏览器中输入下面的一次性代码，并授权 Minecraft。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 8, 0, 4),
            Child = codeText
        });
        panel.Children.Add(copyButton);
        panel.Children.Add(openButton);
        panel.Children.Add(ring);
        panel.Children.Add(status);
        panel.Children.Add(new TextBlock
        {
            Text = "设备码 15 分钟内有效。登录令牌经 Windows DPAPI 加密后仅保存在本机。",
            FontSize = 10,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        });

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "登录 Microsoft 账户",
            Content = panel,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None
        };
        dialog.Closed += (_, _) =>
        {
            if (!_loginCompleted) _loginCts?.Cancel();
        };

        openButton.Click += (_, _) => OpenUrl(device.VerificationUri);
        copyButton.Click += (_, _) =>
        {
            var package = new DataPackage();
            package.SetText(device.UserCode);
            Clipboard.SetContent(package);
            _shell.Toast("代码已复制", device.UserCode, ToastKind.Success);
        };

        _ = dialog.ShowAsync();
        OpenUrl(device.VerificationUri);

        try
        {
            var result = await _state.Auth.WaitForLoginAsync(device, clientId, new Progress<string>(s =>
            {
                status.Text = s;
            }), ct);
            ct.ThrowIfCancellationRequested();
            _loginCompleted = true;
            status.Text = "授权成功，正在读取玩家档案…";
            var account = _state.AddOrUpdateMicrosoftAccount(result);
            await _state.Skins.LoadAvatarAsync(account);
            dialog.Hide();
            RebuildAccounts();
            _shell.Toast("正版登录成功", $"欢迎回来，{account.Name}", ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
            _loginCompleted = true;
            try { dialog.Hide(); } catch { }
        }
        catch (Exception ex)
        {
            Log.Error("Microsoft 登录失败", ex);
            _loginCompleted = true;
            try { dialog.Hide(); } catch { }
            await _shell.ShowMessageAsync("Microsoft 登录失败", ex.Message);
        }
        finally
        {
            _loginCts?.Dispose();
            _loginCts = null;
            _loggingIn = false;
            MicrosoftLoginButton.IsEnabled = true;
        }
    }

    private async Task ShowClientIdSetupAsync()
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = "当前保存的客户端 ID 不可用（或来自旧版公共应用）。MicLauncher 默认应用已经注册为 MicLauncher；请先在设置页恢复默认 ID，或注册你自己的 Azure 应用。Microsoft 授权页面显示的名称由 Azure 应用注册决定。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = "1. 先拥有一个 Microsoft Entra 目录。\n" +
                   "2. 在 Azure 应用注册中新建应用，名称填写 MicLauncher。\n" +
                   "3. 账户类型选择“仅个人 Microsoft 账户”。\n" +
                   "4. 在“身份验证”中启用“允许公共客户端流”。\n" +
                   "5. 复制“应用程序(客户端) ID”，粘贴到设置页。\n\n" +
                   "如果你看到“创建应用程序的功能已被弃用”或“没有目录”，说明当前 Microsoft 账户还没有 Entra 目录。请先注册免费 Azure 账户，或加入 Microsoft 365 开发人员计划。",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        });
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 4, 0, 0) };
        var portalLink = new HyperlinkButton { Content = "已开通目录：打开应用注册", FontSize = 11 };
        portalLink.Click += (_, _) => OpenUrl("https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade");
        var devLink = new HyperlinkButton { Content = "加入 M365 开发人员计划", FontSize = 11 };
        devLink.Click += (_, _) => OpenUrl("https://developer.microsoft.com/microsoft-365/dev-program");
        links.Children.Add(portalLink);
        links.Children.Add(devLink);
        panel.Children.Add(links);

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "先配置 Microsoft 登录",
            Content = panel,
            PrimaryButtonText = "前往设置",
            SecondaryButtonText = "注册免费 Azure",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary)
            OpenUrl("https://azure.microsoft.com/free/");
        if (result != ContentDialogResult.None)
            await _shell.NavigateToAsync("settings");
    }

    // ---------------- MicLauncher 账号（auth.miclauncher.cn，直连不打开浏览器） ----------------

    private void RefreshMlAccount()
    {
        var signedIn = _state.MlAuth.IsSignedIn;
        MlLoginPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        MlLoggedPanel.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        MlStatusText.Text = signedIn ? "已登录" : "未登录";
        if (!signedIn)
        {
            MlAvatar.DisplayName = "";
            MlAvatar.ProfilePicture = null;
            MlLoggedName.Text = "";
            MlLoggedEmail.Text = "";
            MlNickBox.Text = "";
            return;
        }

        var displayName = _state.MlAuth.DisplayName;
        var email = _state.MlAuth.Email;
        MlAvatar.DisplayName = displayName.Length > 0 ? displayName : email;
        try
        {
            var url = _state.MlAuth.AvatarUrl;
            MlAvatar.ProfilePicture = string.IsNullOrEmpty(url) ? null : new BitmapImage(new Uri(url));
        }
        catch
        {
            MlAvatar.ProfilePicture = null;
        }
        MlLoggedName.Text = displayName.Length > 0 ? displayName : "未设置昵称";
        MlLoggedEmail.Text = email;
        MlNickBox.Text = displayName;
    }

    private void ShowMlMessage(string text, bool ok)
    {
        if (string.IsNullOrEmpty(text))
        {
            MlMessage.Visibility = Visibility.Collapsed;
            MlMessage.Text = "";
            return;
        }
        MlMessage.Text = text;
        MlMessage.Foreground = new SolidColorBrush(ok
            ? ColorHelper.FromArgb(255, 0x8F, 0xE0, 0x9B)
            : ColorHelper.FromArgb(255, 0xFF, 0xB4, 0xAD));
        MlMessage.Visibility = Visibility.Visible;
    }

    private void MlLogin_Click(object sender, RoutedEventArgs e) => _ = DoMlLoginAsync();

    private void MlPasswordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) _ = DoMlLoginAsync();
    }

    private async Task DoMlLoginAsync()
    {
        if (_mlAuthBusy) return;
        var email = MlEmailBox.Text.Trim();
        var password = MlPasswordBox.Password;
        if (email.Length == 0 || password.Length == 0)
        {
            ShowMlMessage("请填写邮箱和密码。", false);
            return;
        }

        _mlAuthBusy = true;
        MlLoginButton.IsEnabled = false;
        ShowMlMessage("正在登录…", true);
        try
        {
            var result = await _state.MlAuth.LoginAsync(email, password);
            if (result.Ok)
            {
                MlPasswordBox.Password = "";
                ShowMlMessage("", true);
                RefreshMlAccount();
                _shell.Toast("MicLauncher 账号登录成功", result.Email, ToastKind.Success);
            }
            else
            {
                ShowMlMessage(result.Error ?? "登录失败，请稍后再试。", false);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("MicLauncher 账号登录失败", ex);
            ShowMlMessage("无法连接账号服务器（auth.miclauncher.cn），请检查网络后重试。", false);
        }
        finally
        {
            _mlAuthBusy = false;
            MlLoginButton.IsEnabled = true;
        }
    }

    private async void MlLogout_Click(object sender, RoutedEventArgs e)
    {
        if (_mlAuthBusy) return;
        _mlAuthBusy = true;
        MlLogoutButton.IsEnabled = false;
        try
        {
            await _state.MlAuth.LogoutAsync();
            ShowMlMessage("已退出 MicLauncher 账号。", true);
            RefreshMlAccount();
            _shell.Toast("已退出 MicLauncher 账号", "", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Log.Warn("退出 MicLauncher 账号失败", ex);
            ShowMlMessage("退出登录时网络出错，已清除本机登录状态。", true);
            RefreshMlAccount();
        }
        finally
        {
            _mlAuthBusy = false;
            MlLogoutButton.IsEnabled = true;
        }
    }

    private void MlNickSave_Click(object sender, RoutedEventArgs e) => _ = DoMlSaveNicknameAsync();

    private void MlAvatar_Click(object sender, RoutedEventArgs e) => _ = DoMlChangeAvatarAsync();

    private async Task DoMlSaveNicknameAsync()
    {
        if (_mlAuthBusy) return;
        var name = MlNickBox.Text.Trim();
        if (name.Length < 1 || name.Length > 24)
        {
            ShowMlMessage("昵称长度需为 1–24 个字符。", false);
            return;
        }

        _mlAuthBusy = true;
        MlNickSaveButton.IsEnabled = false;
        ShowMlMessage("正在保存昵称…", true);
        try
        {
            var result = await _state.MlAuth.UpdateProfileAsync(displayName: name);
            if (result.Ok)
            {
                ShowMlMessage("", true);
                RefreshMlAccount();
                _shell.Toast("昵称已更新", name, ToastKind.Success);
            }
            else
            {
                ShowMlMessage(result.Error ?? "昵称保存失败，请稍后再试。", false);
                if (!_state.MlAuth.HasSession) RefreshMlAccount();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("保存 MicLauncher 昵称失败", ex);
            ShowMlMessage("无法连接账号服务器（auth.miclauncher.cn），请检查网络后重试。", false);
        }
        finally
        {
            _mlAuthBusy = false;
            MlNickSaveButton.IsEnabled = true;
        }
    }

    private async Task DoMlChangeAvatarAsync()
    {
        if (_mlAuthBusy) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".webp");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_shell));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        byte[] bytes;
        try
        {
            var info = new FileInfo(file.Path);
            if (info.Length > 2 * 1024 * 1024)
            {
                ShowMlMessage("头像文件太大（最大 2 MB）。", false);
                return;
            }
            bytes = await File.ReadAllBytesAsync(file.Path);
        }
        catch (Exception ex)
        {
            Log.Warn("读取头像文件失败", ex);
            ShowMlMessage("无法读取这张图片，请换一张试试。", false);
            return;
        }

        _mlAuthBusy = true;
        MlAvatarButton.IsEnabled = false;
        ShowMlMessage("正在上传头像…", true);
        try
        {
            var result = await _state.MlAuth.UpdateProfileAsync(avatarBytes: bytes);
            if (result.Ok)
            {
                ShowMlMessage("", true);
                RefreshMlAccount();
                _shell.Toast("头像已更新", "", ToastKind.Success);
            }
            else
            {
                ShowMlMessage(result.Error ?? "头像上传失败，请稍后再试。", false);
                if (!_state.MlAuth.HasSession) RefreshMlAccount();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("上传 MicLauncher 头像失败", ex);
            ShowMlMessage("无法连接账号服务器（auth.miclauncher.cn），请检查网络后重试。", false);
        }
        finally
        {
            _mlAuthBusy = false;
            MlAvatarButton.IsEnabled = true;
        }
    }
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _shell.Toast("无法打开浏览器", ex.Message + "\r\n请手动访问 https://www.microsoft.com/link", ToastKind.Error);
        }
    }

    private void LearnMore_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://www.minecraft.net/zh-hans/store/minecraft-java-bedrock-edition-pc");

    private async void AccountSettings_Click(object sender, RoutedEventArgs e)
        => await _shell.NavigateToAsync("settings");
}
