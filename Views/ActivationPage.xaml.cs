using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MicLauncher.Services;

namespace MicLauncher.Views;

/// <summary>
/// 激活页（参照 Windows 11 设置 → 激活）：
///  - 激活状态：未激活 / 已激活（未关联账户）/ 已关联账户（数字许可证）；
///  - 输入 / 更改激活码（XXXXX-XXXXX-XXXXX-XXXXX-XXXXX，自动大写、自动补横线、支持粘贴）；
///  - 关联当前 MicLauncher 账户；关联后同账户其他设备自动带着；
///  - 未关联后果警告；激活帮助。
/// </summary>
public sealed partial class ActivationPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;

    private LicenseStatus _status = LicenseStatus.NotActivated;
    private LocalLicense? _local;
    private bool _busy;
    private bool _refreshing;
    private bool _needAccountPrompt;

    private sealed record ActivatedCode(string Code, ActivateOutcome Outcome);

    public ActivationPage()
    {
        InitializeComponent();
    }

    public async Task OnShownAsync()
    {
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            NoticeBar.IsOpen = false;
            LicenseRefreshResult result;
            try
            {
                result = await LicenseService.RefreshAsync(_state);
            }
            catch (Exception ex)
            {
                Log.Warn("刷新激活状态失败", ex);
                result = new LicenseRefreshResult(_status, _local, false, "刷新激活状态失败：" + ex.Message);
            }
            _status = result.Status;
            _local = result.Local;
            ApplyUi(result.Notice);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void ApplyUi(string? notice)
    {
        var bound = _status == LicenseStatus.Bound;
        var activated = _status != LicenseStatus.NotActivated;

        StatusText.Text = activated ? "已激活" : "未激活";
        StatusCheckIcon.Visibility = activated ? Visibility.Visible : Visibility.Collapsed;
        MainStatusText.Text = bound
            ? "MicLauncher 已使用与 MicLauncher 账户关联的数字许可证激活"
            : activated ? "MicLauncher 已激活" : "MicLauncher 未激活";

        // 许可证有效时在激活信息右侧显示：类型文字 + 对应纯色钩子；未激活 / 失效 / 未知类型不显示。
        var kind = activated ? LicenseService.NormalizeKind(_local?.Kind) : "";
        if (kind.Length > 0)
        {
            var hookUri = LicenseService.KindHookUri(kind);
            TypeBadgeHook.Source = new SvgImageSource(new Uri(hookUri));
            TypeBadgeText.Text = LicenseService.KindLabel(kind);
            TypeBadge.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(TypeBadge, "数字许可证类型：" + LicenseService.KindLabel(kind));
        }
        else
        {
            TypeBadge.Visibility = Visibility.Collapsed;
            TypeBadgeHook.Source = null;
        }

        LicenseDetailText.Visibility = activated ? Visibility.Visible : Visibility.Collapsed;
        if (activated && _local is not null)
        {
            var parts = new List<string>();
            if (bound)
            {
                var email = !string.IsNullOrWhiteSpace(_local.AccountEmail)
                    ? _local.AccountEmail
                    : (_state.MlAuth.IsSignedIn ? _state.MlAuth.Email : "");
                parts.Add(email.Length > 0 ? "关联账户：" + email : "已关联 MicLauncher 账户");
                if (!string.IsNullOrWhiteSpace(_local.BoundAt)) parts.Add("关联于 " + _local.BoundAt);
            }
            if (!string.IsNullOrWhiteSpace(_local.ActivatedAt)) parts.Add("激活于 " + _local.ActivatedAt);
            LicenseDetailText.Text = string.Join("  ·  ", parts);
        }

        UnboundWarning.IsOpen = activated && !bound;
        BindAccountButton.Visibility = activated && !bound && _state.MlAuth.IsSignedIn ? Visibility.Visible : Visibility.Collapsed;
        GoLoginButton.Visibility = activated && !bound && !_state.MlAuth.IsSignedIn ? Visibility.Visible : Visibility.Collapsed;
        StatusActions.Visibility = activated && !bound ? Visibility.Visible : Visibility.Collapsed;
        ChangeCodeButton.Content = activated ? "更改" : "激活";

        if (!string.IsNullOrWhiteSpace(notice))
        {
            NoticeBar.Severity = InfoBarSeverity.Warning;
            NoticeBar.Title = "";
            NoticeBar.Message = notice;
            NoticeBar.IsOpen = true;
        }
    }

    // ------------------------------------------------------------------ actions

    private async void ChangeCode_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _refreshing) return;
        var changing = _status != LicenseStatus.NotActivated;
        var act = await ShowCodeDialogAsync(changing);
        if (act is null)
        {
            if (_needAccountPrompt)
            {
                _needAccountPrompt = false;
                await ShowOwnerAccountRequiredAsync();
            }
            return;
        }
        await HandleActivatedAsync(act);
    }

    /// <summary>服主激活码：未登录 / 账号无效时服务端不消耗激活码；这里强制引导先登录或创建账号。</summary>
    private async Task ShowOwnerAccountRequiredAsync()
    {
        var text = new TextBlock
        {
            Text = "该激活码为【服主】身份：激活时必须关联 MicLauncher 账户。\n\n当前未登录，激活码未被消耗，仍然有效。\n请先登录 MicLauncher 账户；没有账号请先注册，或用 Microsoft 账号创建账号。\n登录后回到「激活」页，重新输入同一激活码即可直接激活并绑定当前账号。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        };
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "服主激活码需要 MicLauncher 账户",
            Content = text,
            PrimaryButtonText = "去登录 / 创建账号",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await _shell.NavigateToAsync("accounts");
    }

    private async void BindAccount_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _refreshing) return;
        if (!_state.MlAuth.IsSignedIn)
        {
            await _shell.ShowMessageAsync("关联当前账户", "请先登录 MicLauncher 账户，再关联数字许可证。");
            return;
        }
        _busy = true;
        try
        {
            var (ok, err) = await LicenseService.AttachLocalToAccountAsync(_state);
            await RefreshAsync();
            if (ok)
                await _shell.ShowMessageAsync("已关联账户",
                    "MicLauncher 已使用与 MicLauncher 账户关联的数字许可证激活。\n\n同一账户在其他设备登录会自动带着已激活状态。");
            else
                await _shell.ShowMessageAsync("关联账户失败", string.IsNullOrWhiteSpace(err) ? "关联账户失败，请稍后重试。" : err);
        }
        catch (Exception ex)
        {
            Log.Warn("关联账户失败", ex);
            await _shell.ShowMessageAsync("关联账户失败", ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void GoLogin_Click(object sender, RoutedEventArgs e)
    {
        await _shell.NavigateToAsync("accounts");
    }

    /// <summary>输入激活码弹窗：自动大写、去分隔、按 5 位分组、支持粘贴；25 位才允许提交；提交时调 api 激活。</summary>
    private async Task<ActivatedCode?> ShowCodeDialogAsync(bool changing)
    {
        var box = new TextBox
        {
            PlaceholderText = "XXXXX-XXXXX-XXXXX-XXXXX-XXXXX",
            FontSize = 14,
            MaxLength = 40,
            FontFamily = new FontFamily("Consolas"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var hint = new TextBlock
        {
            Text = "请输入 25 位激活码（大写字母与数字），输入时自动格式化为 5 位一组。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var errorText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var panel = new StackPanel { Spacing = 8, MinWidth = 440 };
        panel.Children.Add(new TextBlock
        {
            Text = changing
                ? "更改激活码：输入新激活码后，将替换本机当前许可证；如已登录并关联账户，会同时把账户关联迁移到新许可证（鸣谢类型也会随新码更新）。原激活码会变为「已替换」（已被使用过，永久失效，无法再次激活或关联）。"
                : "输入激活码后将在本机激活 MicLauncher；激活必须联网，且每个激活码只能成功激活一次。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        });
        panel.Children.Add(box);
        panel.Children.Add(hint);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = changing ? "更改激活码" : "输入激活码",
            Content = panel,
            PrimaryButtonText = "激活",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        var formatting = false;
        void UpdateValidation()
        {
            var compact = LicenseService.CompactCode(box.Text);
            var valid = compact.Length == 25;
            dialog.IsPrimaryButtonEnabled = valid;
            errorText.Visibility = Visibility.Collapsed;
            hint.Text = valid
                ? "格式正确，点「激活」联网验证激活码。"
                : compact.Length > 0
                    ? $"已输入 {compact.Length} / 25 位（大写字母与数字），输入时自动格式化为 5 位一组。"
                    : "请输入 25 位激活码（大写字母与数字），输入时自动格式化为 5 位一组。";
        }

        box.TextChanged += (_, _) =>
        {
            if (formatting) return;
            formatting = true;
            try
            {
                var compact = LicenseService.CompactCode(box.Text);
                if (compact.Length > 25) compact = compact[..25];
                var formatted = LicenseService.FormatCompact(compact);
                if (!string.Equals(formatted, box.Text, StringComparison.Ordinal))
                {
                    box.Text = formatted;
                    box.SelectionStart = formatted.Length;
                }
                UpdateValidation();
            }
            finally
            {
                formatting = false;
            }
        };

        ActivatedCode? activated = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                args.Cancel = true;
                errorText.Visibility = Visibility.Collapsed;
                var code = LicenseService.NormalizeCode(box.Text);
                if (code.Length == 0)
                {
                    errorText.Text = "请输入完整的 25 位激活码（XXXXX-XXXXX-XXXXX-XXXXX-XXXXX）。";
                    errorText.Visibility = Visibility.Visible;
                    return;
                }
                dialog.IsPrimaryButtonEnabled = false;
                box.IsEnabled = false;
                hint.Text = "正在连接激活服务器验证激活码…";
                var deviceId = LicenseService.EnsureDeviceId(_state);
                // 更改激活码：把当前本地许可证 hash 作为 replaces 传入（首次激活不传）。
                // 这样即使未关联/未登录，本机旧的已激活码也会被服务端置为「已替换」；已关联场景由后续 attach 新码完成迁移并替换旧码。
                var replacesHash = changing ? LicenseService.LoadLocal()?.LicenseHash : null;
                var micookie = _state.MlAuth.IsSignedIn ? _state.MlAuth.ActiveMicookie : "";
                var outcome = await LicenseService.ActivateAsync(code, deviceId, replacesHash,
                    micookie.Length > 0 ? micookie : null);
                if (!outcome.Ok)
                {
                    if (string.Equals(outcome.Error, "account_required", StringComparison.OrdinalIgnoreCase))
                    {
                        // 服主码：未登录/账号无效 → 服务端未消耗激活码；关闭弹窗后引导登录/创建账号。
                        _needAccountPrompt = true;
                        dialog.Hide();
                        return;
                    }
                    errorText.Text = string.IsNullOrWhiteSpace(outcome.Message) ? "激活失败，请稍后重试。" : outcome.Message;
                    errorText.Visibility = Visibility.Visible;
                    hint.Text = "激活失败，请修改激活码后重试。";
                    box.IsEnabled = true;
                    dialog.IsPrimaryButtonEnabled = true;
                    return;
                }
                activated = new ActivatedCode(code, outcome);
                dialog.Hide();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                errorText.Text = "激活失败：" + ex.Message;
                errorText.Visibility = Visibility.Visible;
                box.IsEnabled = true;
                dialog.IsPrimaryButtonEnabled = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        return activated;
    }

    /// <summary>激活成功后的本地保存 + 关联账户流程（已登录询问关联；未登录提示未关联后果）。</summary>
    private async Task HandleActivatedAsync(ActivatedCode act)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            var existing = LicenseService.LoadLocal();
            var deviceId = LicenseService.EnsureDeviceId(_state);
            var boundFromApi = string.Equals(act.Outcome.Status, "bound", StringComparison.OrdinalIgnoreCase);
            var sameLicense = existing is not null && string.Equals(existing.LicenseHash, act.Outcome.LicenseHash, StringComparison.OrdinalIgnoreCase);

            var activatedKind = LicenseService.NormalizeKind(act.Outcome.Kind);
            if (activatedKind.Length == 0 && sameLicense) activatedKind = LicenseService.NormalizeKind(existing!.Kind);
            var local = new LocalLicense
            {
                LicenseHash = act.Outcome.LicenseHash,
                Code = act.Code,
                Kind = activatedKind,
                DeviceId = deviceId,
                ActivatedAt = sameLicense && !string.IsNullOrWhiteSpace(existing!.ActivatedAt) ? existing.ActivatedAt : now,
                Source = "code",
                Bound = boundFromApi,
                BoundAt = boundFromApi && sameLicense ? existing?.BoundAt ?? "" : "",
                AccountEmail = boundFromApi && _state.MlAuth.IsSignedIn ? _state.MlAuth.Email : ""
            };
            LicenseService.SaveLocal(local);
            _local = local;
            _status = boundFromApi ? LicenseStatus.Bound : LicenseStatus.Activated;

            if (boundFromApi)
            {
                // 该激活码此前已关联过账户
                if (_state.MlAuth.IsSignedIn)
                {
                    var (ok, err) = await LicenseService.AttachLocalToAccountAsync(_state);
                    await RefreshAsync();
                    if (ok)
                        await _shell.ShowMessageAsync("激活成功", "MicLauncher 已使用与 MicLauncher 账户关联的数字许可证激活。");
                    else
                        await _shell.ShowMessageAsync("激活成功，但账户关联失败",
                            "该激活码可能已关联其他 MicLauncher 账户：" + err + "\n\n本机已激活；如需确认账户关联情况，请稍后重试或联系支持。");
                    return;
                }
                await RefreshAsync();
                await _shell.ShowMessageAsync("激活成功",
                    "MicLauncher 已使用与 MicLauncher 账户关联的数字许可证激活。\n\n登录 MicLauncher 账户后可查看关联的账户信息。");
                return;
            }

            if (_state.MlAuth.IsSignedIn)
            {
                // 已登录：询问是否关联当前账户（原生 ContentDialog）
                var panel = new StackPanel { Spacing = 8, MinWidth = 440 };
                panel.Children.Add(new TextBlock
                {
                    Text = "MicLauncher 已激活",
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new TextBlock
                {
                    Text = $"是否将数字许可证关联到当前 MicLauncher 账户（{_state.MlAuth.Email}）？",
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 20
                });
                panel.Children.Add(new TextBlock
                {
                    Text = "关联后同一账户在其他设备登录会自动带着已激活状态。\n不关联账户：重装系统、更换设备、清除本地数据或设备损坏后可能无法恢复；激活码只能成功激活一次。\n关联后，昵称与许可证类型会显示在官网 / 客户端鸣谢名单中。",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });
                var ask = new ContentDialog
                {
                    XamlRoot = _shell.XamlRoot,
                    Title = "激活成功",
                    Content = panel,
                    PrimaryButtonText = "关联账户",
                    CloseButtonText = "稍后",
                    DefaultButton = ContentDialogButton.Primary
                };
                var result = await ask.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    var (ok, err) = await LicenseService.AttachLocalToAccountAsync(_state);
                    await RefreshAsync();
                    if (ok)
                        await _shell.ShowMessageAsync("已关联账户",
                            "MicLauncher 已使用与 MicLauncher 账户关联的数字许可证激活。\n\n同一账户在其他设备登录会自动带着已激活状态。");
                    else
                        await _shell.ShowMessageAsync("关联账户失败",
                            err + "\n\n本机已激活，但尚未关联账户；可稍后在「激活」页重新点「关联当前账户」。");
                }
                else
                {
                    await RefreshAsync();
                }
                return;
            }

            // 未登录：提示未关联后果（重装/换机/清除数据后无法恢复；激活码只能用一次）
            var warnPanel = new StackPanel { Spacing = 8, MinWidth = 440 };
            warnPanel.Children.Add(new TextBlock
            {
                Text = "MicLauncher 已激活",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            warnPanel.Children.Add(new TextBlock
            {
                Text = "尚未关联 MicLauncher 账户：重装系统、更换设备、清除本地数据或设备损坏后可能无法恢复；激活码只能成功激活一次。",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20
            });
            warnPanel.Children.Add(new TextBlock
            {
                Text = "建议登录 MicLauncher 账户并关联数字许可证；关联后同一账户在其他设备登录会自动带着已激活状态。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            var prompt = new ContentDialog
            {
                XamlRoot = _shell.XamlRoot,
                Title = "激活成功",
                Content = warnPanel,
                PrimaryButtonText = "去登录",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Primary
            };
            var choice = await prompt.ShowAsync();
            await RefreshAsync();
            if (choice == ContentDialogResult.Primary)
            {
                await _shell.NavigateToAsync("accounts");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("处理激活结果失败", ex);
            await _shell.ShowMessageAsync("激活", "处理激活结果时出错：" + ex.Message);
            await RefreshAsync();
        }
        finally
        {
            _busy = false;
        }
    }
}
