using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using MicLauncher.Models;
using MicLauncher.Services;

namespace MicLauncher.Views;

/// <summary>
/// 服务器页：推荐服务器 + 用户添加的服务器。
/// 每个服务器是一个原生 Expander（下拉）：头部只有 名字 / 上次连接通道 / 一键进入；
/// 展开后列出各条线路，可「检测线路」（只检测不进入）。
/// 检测时按线路逐条实时更新（检测中… → 可达 XX ms / 超时），不整页刷新。
/// </summary>
public sealed partial class ServersPage : UserControl, IRefreshablePage
{
    private readonly AppState _state = App.State;
    private readonly MainWindow _shell = App.Shell!;

    // serverId -> (address display -> ping result)
    private readonly Dictionary<string, Dictionary<string, ServerPingResult>> _results = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _busyServers = new(StringComparer.OrdinalIgnoreCase);
    private bool _entering;
    private bool _detectingAll;
    /// <summary>当前登录的 MicLauncher 账号（服务端 credits 校验）可编辑的推荐服务器 id；不是服主为空。</summary>
    private string _ownedServerId = "";

    /// <summary>某条线路行的可更新控件引用（逐条实时更新用）。</summary>
    private sealed class AddressRowUi
    {
        public Ellipse Dot = null!;
        public TextBlock StatusText = null!;
        public TextBlock VersionText = null!;
        public Border BestBadge = null!;
    }

    /// <summary>某个服务器已构建的 UI 引用。</summary>
    private sealed class ServerUiRefs
    {
        public TextBlock Summary = null!;
        public readonly Dictionary<string, AddressRowUi> Rows = new(StringComparer.OrdinalIgnoreCase);
        public int Done;
        public int Reachable;
    }

    /// <summary>服主编辑推荐服务器时的一行通道输入控件。</summary>
    private sealed class OwnerAddressRow
    {
        public Grid Root = null!;
        public TextBox Label = null!;
        public TextBox Host = null!;
        public TextBox Port = null!;
    }

    private readonly Dictionary<string, ServerUiRefs> _ui = new(StringComparer.OrdinalIgnoreCase);

    public ServersPage()
    {
        InitializeComponent();
    }

    public async Task OnShownAsync()
    {
        UpdateSyncButton();
        Rebuild();
        await Task.WhenAll(ServerCatalog.RefreshAsync(), RefreshOwnedServerAsync());
        Rebuild();
    }

    /// <summary>问服务端当前账号是不是推荐服务器服主（只读；不信任本地缓存的 owner 信息）。</summary>
    private async Task RefreshOwnedServerAsync()
    {
        _ownedServerId = "";
        var micookie = _state.MlAuth.ActiveMicookie;
        if (!_state.MlAuth.IsSignedIn || string.IsNullOrWhiteSpace(micookie)) return;
        var owned = await ServerCatalog.FetchOwnedServerAsync(micookie);
        if (owned is not null && !string.IsNullOrWhiteSpace(owned.Id)) _ownedServerId = owned.Id.Trim();
    }

    private List<GameServer> Servers => ServerActions.GetAll(_state.Settings);

    // ------------------------------------------------------------------ build UI

    private void Rebuild()
    {
        ServersHost.Children.Clear();
        _ui.Clear();
        var servers = Servers;
        var recommended = servers.Where(s => s.IsRecommended).ToList();
        var mine = servers.Where(s => !s.IsRecommended).ToList();

        ServersHost.Children.Add(SectionHeader("推荐服务器"));
        if (recommended.Count > 0)
        {
            foreach (var s in recommended) ServersHost.Children.Add(BuildServerCard(s));
        }
        else
        {
            ServersHost.Children.Add(BuildRecommendedPlaceholder());
        }

        ServersHost.Children.Add(SectionHeader("我的服务器"));
        if (mine.Count == 0)
        {
            var hint = new Border
            {
                Style = (Style)Application.Current.Resources["CardStyle"],
                Padding = new Thickness(18, 16, 18, 16)
            };
            hint.Child = new TextBlock
            {
                Text = "还没有添加自己的服务器。点右上角「添加服务器」：可逐条填写多条线路（地址 + 可选通道名），也可切换「一键粘贴」；添加后可随时「编辑服务器」，还能用「探查 MOTD」一键填入备注。",
                FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
            ServersHost.Children.Add(hint);
        }
        else
        {
            foreach (var s in mine) ServersHost.Children.Add(BuildServerCard(s));
        }
    }

    private static TextBlock SectionHeader(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["SectionTitleStyle"],
        Margin = new Thickness(0, 8, 0, 0)
    };

    /// <summary>推荐服务器还没拉到（加载中 / 失败）时的占位卡：带「重试」。</summary>
    private UIElement BuildRecommendedPlaceholder()
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(ServerCatalog.LastError)
                ? "正在从官网加载推荐服务器…"
                : "推荐服务器加载失败：" + ServerCatalog.LastError,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        var retry = new Button { Content = "重试", Height = 28, Padding = new Thickness(10, 0, 10, 0), FontSize = 11 };
        retry.Click += async (_, _) => { await ServerCatalog.RefreshAsync(force: true); Rebuild(); };
        Grid.SetColumn(retry, 1);
        row.Children.Add(retry);
        return new Border
        {
            Style = (Style)Application.Current.Resources["CardStyle"],
            Padding = new Thickness(18, 12, 18, 12),
            Child = row
        };
    }

    private UIElement BuildServerCard(GameServer server)
    {
        var exp = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _expanded.Contains(server.Id),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(18, 2, 18, 14),
            MinHeight = 64
        };
        ApplyExpanderResources(exp);
        var refs = new ServerUiRefs();
        exp.Header = BuildHeader(server);
        exp.Content = BuildContent(server, refs);
        _ui[server.Id] = refs;
        exp.Expanding += (_, _) => _expanded.Add(server.Id);
        exp.Collapsed += (_, _) => _expanded.Remove(server.Id);

        // Expander 的 header 本身是 ToggleButton：不在 header 里嵌按钮（避免点按钮顺带展开/收起），
        // 而是把「服主信息 + 一键进入」浮在头部的右侧（视觉上仍属于头部：名字 / 上次连接通道在左，服主与一键进入在右）。
        var root = new Grid();
        root.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["CardStyle"],
            Padding = new Thickness(0),
            Child = exp
        });
        var enter = new Button
        {
            Content = "一键进入",
            Style = (Style)Resources["ServerEnterButtonStyle"],
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(enter, "自动检测所有线路，选择最快的一条并进入服务器");
        enter.Click += async (_, _) => await EnterServerAsync(server, null);
        // 右侧操作区：有服主时放在「一键进入」按钮左侧（同一行垂直居中），避免占用左侧 header 的上下空间。
        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 17, 60, 0)
        };
        if (server.HasOwner) rightActions.Children.Add(BuildOwnerRow(server));
        rightActions.Children.Add(enter);
        root.Children.Add(rightActions);
        return root;
    }

    /// <summary>让 Expander 的 header 像其它卡片一样透明无边框（不透出第二层背景）。</summary>
    private static void ApplyExpanderResources(Expander exp)
    {
        var transparent = new SolidColorBrush(Colors.Transparent);
        exp.Resources["ExpanderHeaderBackground"] = transparent;
        exp.Resources["ExpanderHeaderBorderBrush"] = transparent;
        exp.Resources["ExpanderHeaderBorderPointerOverBrush"] = transparent;
        exp.Resources["ExpanderHeaderBorderPressedBrush"] = transparent;
        exp.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0);
        exp.Resources["ExpanderChevronPointerOverBackground"] = transparent;
        exp.Resources["ExpanderChevronPressedBackground"] = transparent;
    }

    private UIElement BuildHeader(GameServer server)
    {
        // 右侧留给 overlay 的「服主信息 + 一键进入」按钮与 Expander 自带箭头。
        var left = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 3,
            // 服主信息放右侧后需要额外预留宽度（头像 18 + 昵称最多 180 + 金钩 15 + Logo 16 + 间距 + 按钮 + 箭头）。
            Margin = new Thickness(0, 0, server.HasOwner ? 390 : 110, 0)
        };
        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (server.IsRecommended)
        {
            var serverIcon = BuildServerIcon(server.IconUrl, 22, 6);
            if (serverIcon is not null) title.Children.Add(serverIcon);
        }
        title.Children.Add(new TextBlock
        {
            Text = server.Name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        left.Children.Add(title);
        left.Children.Add(new TextBlock
        {
            Text = "上次连接通道：" + ServerActions.LastChannelText(_state.Settings, server),
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        return left;
    }

    /// <summary>推荐服务器头部：已绑定服主的账号（原生 PersonPicture + 金钩 + 服务器 Logo 徽章）。</summary>
    private UIElement BuildOwnerRow(GameServer server)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };

        var avatar = new PersonPicture
        {
            Width = 18,
            Height = 18,
            DisplayName = server.OwnerName,
            VerticalAlignment = VerticalAlignment.Center
        };
        var avatarUrl = BuildImageUri(server.OwnerAvatarUrl, "https://auth.miclauncher.cn");
        if (avatarUrl is not null)
        {
            try
            {
                var bmp = new BitmapImage(avatarUrl);
                bmp.ImageFailed += (_, _) => { try { avatar.ProfilePicture = null; } catch { } };
                avatar.ProfilePicture = bmp;
            }
            catch (Exception) { /* 头像加载失败：保留姓名首字占位 */ }
        }
        row.Children.Add(avatar);

        var ownerName = new TextBlock
        {
            Text = server.OwnerName,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 180,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(ownerName, server.OwnerName);
        row.Children.Add(ownerName);

        // 金钩：与鸣谢 / 账户页同一套原生 SVG 资源。
        try
        {
            row.Children.Add(new Image
            {
                Source = new SvgImageSource(new Uri(CreditsService.KindHookUri("owner"))),
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        catch (Exception) { /* 钩子素材异常不影响账号展示 */ }

        // 服务器徽章：只显示服务器 Logo（不再带「认证服主」文字 / 胶囊底），避免这一行显得拥挤。
        var badgeIcon = BuildServerIcon(
            string.IsNullOrWhiteSpace(server.OwnerIconUrl) ? server.IconUrl : server.OwnerIconUrl, 16, 4);
        if (badgeIcon is not null)
        {
            ToolTipService.SetToolTip(badgeIcon, "推荐服务器 Logo 徽章");
            row.Children.Add(badgeIcon);
        }

        var tip = "推荐服务器服主：" + server.OwnerName + "（已通过服主激活码认证并关联 MicLauncher 账号）";
        if (!string.IsNullOrWhiteSpace(server.OwnerMicid)) tip += "\nMICID：" + server.OwnerMicid;
        ToolTipService.SetToolTip(row, tip);
        return row;
    }

    /// <summary>把接口返回的相对 / 协议相对图片地址补全为绝对 URI；无效返回 null。</summary>
    private static Uri? BuildImageUri(string? rawUrl, string baseUrl)
    {
        var s = (rawUrl ?? "").Trim();
        if (s.Length == 0) return null;
        if (s.StartsWith("//", StringComparison.Ordinal)) s = "https:" + s;
        else if (s.StartsWith("/", StringComparison.Ordinal)) s = baseUrl.TrimEnd('/') + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
    }

    /// <summary>服务器小图标（原生 Border + ImageBrush，圆角裁切）；无地址或地址无效返回 null。</summary>
    private static FrameworkElement? BuildServerIcon(string? rawUrl, double size, double cornerRadius)
    {
        var uri = BuildImageUri(rawUrl, "https://www.miclauncher.cn");
        if (uri is null) return null;
        try
        {
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(cornerRadius),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new ImageBrush
                {
                    ImageSource = new BitmapImage(uri),
                    Stretch = Stretch.UniformToFill
                }
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private UIElement BuildContent(GameServer server, ServerUiRefs refs)
    {
        var panel = new StackPanel { Spacing = 8 };
        _results.TryGetValue(server.Id, out var results);
        var best = results is null ? null : ServerPingService.PickBest(server, results);

        var top = new Grid { ColumnSpacing = 10 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var detect = new Button
        {
            Content = "检测线路",
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(detect, "只检测各线路的延迟与版本，不启动游戏");
        detect.Click += async (_, _) => await DetectOneAsync(server);
        top.Children.Add(detect);

        var summary = new TextBlock
        {
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Text = results is null
                ? "尚未检测：点「检测线路」只检测、不进入；点「一键进入」会自动检测后直接进服。"
                : SummaryText(server, results, best)
        };
        refs.Summary = summary;
        Grid.SetColumn(summary, 1);
        top.Children.Add(summary);
        panel.Children.Add(top);

        foreach (var addr in server.Addresses)
            panel.Children.Add(BuildAddressRow(server, addr, results, best, refs));

        if (!string.IsNullOrWhiteSpace(server.Note))
        {
            panel.Children.Add(new TextBlock
            {
                Text = server.Note,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        if (!server.IsRecommended)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            var edit = new HyperlinkButton { Content = "编辑服务器", FontSize = 11, Padding = new Thickness(0) };
            ToolTipService.SetToolTip(edit, "修改名称、线路（地址 / 通道名）与备注");
            edit.Click += async (_, _) => await ShowServerEditorAsync(server);
            actions.Children.Add(edit);
            var del = new HyperlinkButton { Content = "删除这个服务器", FontSize = 11, Padding = new Thickness(0) };
            del.Click += async (_, _) => await DeleteServerAsync(server);
            actions.Children.Add(del);
            panel.Children.Add(actions);
        }
        else if (string.Equals(server.Id, _ownedServerId, StringComparison.OrdinalIgnoreCase))
        {
            // 服主身份编辑推荐服务器：名称 / 备注 / 通道；与官网账号中心共用同一份数据。
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            var edit = new HyperlinkButton { Content = "编辑服务器信息", FontSize = 11, Padding = new Thickness(0) };
            ToolTipService.SetToolTip(edit, "你是该推荐服务器的服主：可修改名称、备注和通道（官网账号中心也可改）");
            edit.Click += async (_, _) => await ShowOwnerServerEditorAsync(server);
            actions.Children.Add(edit);
            panel.Children.Add(actions);
        }
        return panel;
    }

    private static string SummaryText(GameServer server, Dictionary<string, ServerPingResult> results, ServerAddress? best)
        => best is not null
            ? $"已检测：{results.Values.Count(x => x.Reachable)}/{server.Addresses.Count} 条线路可用 · 最优：{best.DisplayLabel} {results[best.DisplayAddress].LatencyMs} ms"
            : $"已检测：{server.Addresses.Count} 条线路均不可达";

    private UIElement BuildAddressRow(GameServer server, ServerAddress addr,
        Dictionary<string, ServerPingResult>? results, ServerAddress? best, ServerUiRefs refs)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        ServerPingResult? result = null;
        results?.TryGetValue(addr.DisplayAddress, out result);

        var muted = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var dot = new Ellipse
        {
            Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(ColorHelper.FromArgb(255, 0x8B, 0x98, 0xA9))
        };
        grid.Children.Add(dot);

        var label = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center
        };
        label.Children.Add(new TextBlock
        {
            Text = addr.DisplayLabel, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        label.Children.Add(new TextBlock
        {
            Text = addr.DisplayAddress, FontSize = 10.5, Foreground = muted, VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        var status = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center
        };
        var bestBadge = new Border
        {
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 0x2F, 0x8F, 0x43)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = new TextBlock { Text = "最优", FontSize = 9, Foreground = new SolidColorBrush(Colors.White) }
        };
        var statusText = new TextBlock { Text = "未检测", FontSize = 10.5, Foreground = muted };
        var versionText = new TextBlock { Text = "", FontSize = 10, Foreground = muted };
        status.Children.Add(bestBadge);
        status.Children.Add(statusText);
        status.Children.Add(versionText);
        Grid.SetColumn(status, 2);
        grid.Children.Add(status);

        var row = new AddressRowUi { Dot = dot, StatusText = statusText, VersionText = versionText, BestBadge = bestBadge };
        refs.Rows[addr.DisplayAddress] = row;
        if (result is not null)
        {
            SetRowResultUi(row, result);
            if (best is not null && ReferenceEquals(best, addr)) bestBadge.Visibility = Visibility.Visible;
        }
        return new Border { Child = grid, Padding = new Thickness(0, 2, 0, 2) };
    }

    /// <summary>把一条线路的检测结果写进它的行内控件（状态点 / 「可达 XX ms」或「超时」/ 版本 / tooltip）。</summary>
    private static void SetRowResultUi(AddressRowUi row, ServerPingResult r)
    {
        if (r.Reachable)
        {
            row.Dot.Fill = new SolidColorBrush(ColorHelper.FromArgb(255, 0x3F, 0xB9, 0x50));
            row.StatusText.Text = $"可达 {r.LatencyMs} ms";
            row.StatusText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0x7A, 0xD9, 0x8B));
            row.VersionText.Text = r.VersionName ?? "";
            ToolTipService.SetToolTip(row.StatusText, null);
        }
        else
        {
            row.Dot.Fill = new SolidColorBrush(ColorHelper.FromArgb(255, 0xF2, 0x6D, 0x6D));
            row.StatusText.Text = string.Equals(r.Error, "超时", StringComparison.Ordinal) ? "超时" : "不可达";
            row.StatusText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0xB4, 0xAD));
            row.VersionText.Text = "";
            ToolTipService.SetToolTip(row.StatusText, string.IsNullOrWhiteSpace(r.Error) ? "不可达" : r.Error);
        }
    }

    // ------------------------------------------------------------------ live per-address detection UI

    /// <summary>开始检测：把该服务器所有线路置为「检测中…」。不重建 UI。</summary>
    private void BeginDetectionUi(GameServer server)
    {
        if (!_ui.TryGetValue(server.Id, out var refs)) return;
        refs.Done = 0;
        refs.Reachable = 0;
        refs.Summary.Text = $"检测中… 已完成 0/{server.Addresses.Count}";
        foreach (var a in server.Addresses)
        {
            if (!refs.Rows.TryGetValue(a.DisplayAddress, out var row)) continue;
            row.Dot.Fill = new SolidColorBrush(ColorHelper.FromArgb(255, 0x8B, 0x98, 0xA9));
            row.StatusText.Text = "检测中…";
            row.StatusText.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0x8B, 0x98, 0xA9));
            row.VersionText.Text = "";
            row.BestBadge.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(row.StatusText, null);
        }
    }

    /// <summary>某个线路结果回来 → 只更新这一行 + 汇总计数。</summary>
    private void ApplyResultUi(GameServer server, ServerAddress addr, ServerPingResult r)
    {
        if (!_ui.TryGetValue(server.Id, out var refs)) return;
        refs.Done++;
        if (r.Reachable) refs.Reachable++;
        if (refs.Rows.TryGetValue(addr.DisplayAddress, out var row)) SetRowResultUi(row, r);
        refs.Summary.Text = $"检测中… 已完成 {Math.Min(refs.Done, server.Addresses.Count)}/{server.Addresses.Count}";
    }

    /// <summary>全部线路检测完：标「最优」、写汇总，并把结果存入缓存（供展开/重进页面时还原）。</summary>
    private void FinishDetectionUi(GameServer server, Dictionary<string, ServerPingResult> results)
    {
        _results[server.Id] = results;
        if (!_ui.TryGetValue(server.Id, out var refs)) return;
        var best = ServerPingService.PickBest(server, results);
        foreach (var a in server.Addresses)
        {
            if (!refs.Rows.TryGetValue(a.DisplayAddress, out var row)) continue;
            row.BestBadge.Visibility = best is not null && ReferenceEquals(best, a) ? Visibility.Visible : Visibility.Collapsed;
            if (results.TryGetValue(a.DisplayAddress, out var rr) && rr is not null) SetRowResultUi(row, rr);
        }
        refs.Summary.Text = SummaryText(server, results, best);
    }

    // ------------------------------------------------------------------ detection entry points

    /// <summary>只检测、不进入。</summary>
    private async Task DetectOneAsync(GameServer server)
    {
        if (_busyServers.Contains(server.Id) || _entering) return;
        _busyServers.Add(server.Id);
        BeginDetectionUi(server);
        try
        {
            var results = await ServerPingService.PingAllAsync(server,
                (addr, r) => DispatcherQueue.TryEnqueue(() => ApplyResultUi(server, addr, r)));
            FinishDetectionUi(server, results);
            var best = ServerPingService.PickBest(server, results);
            if (best is null)
                _shell.Toast("检测完成", _state.SelectedAccount?.IsMicrosoft == true
                    ? $"{server.Name}：所有线路均未响应。已选 Microsoft 正版账号时可直接点「一键进入」，由正版账号验证进入。"
                    : $"{server.Name}：所有线路均未响应。若该服务器要求正版验证，请先切换到 Microsoft 正版账号再试。", ToastKind.Error);
            else
                _shell.Toast("检测完成", $"最优线路：{best.DisplayLabel} · {results[best.DisplayAddress].LatencyMs} ms", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Log.Warn("检测服务器失败", ex);
            _shell.Toast("检测失败", ex.Message, ToastKind.Error);
        }
        finally
        {
            _busyServers.Remove(server.Id);
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_detectingAll) return;
        _detectingAll = true;
        RefreshButton.IsEnabled = false;
        try
        {
            await ServerCatalog.RefreshAsync(force: true);
            Rebuild();
            var servers = Servers;
            foreach (var s in servers) BeginDetectionUi(s);
            foreach (var s in servers)
            {
                var results = await ServerPingService.PingAllAsync(s,
                    (addr, r) => DispatcherQueue.TryEnqueue(() => ApplyResultUi(s, addr, r)));
                FinishDetectionUi(s, results);
            }
            var reachable = servers.Sum(s => _results[s.Id].Values.Count(x => x.Reachable));
            var total = servers.Sum(s => s.Addresses.Count);
            _shell.Toast("检测完成", $"{reachable}/{total} 条线路可用", reachable > 0 ? ToastKind.Success : ToastKind.Error);
        }
        catch (Exception ex)
        {
            Log.Warn("检测全部服务器失败", ex);
            _shell.Toast("检测失败", ex.Message, ToastKind.Error);
        }
        finally
        {
            _detectingAll = false;
            RefreshButton.IsEnabled = true;
        }
    }

    // ------------------------------------------------------------------ one-click enter

    private async Task EnterServerAsync(GameServer server, ServerAddress? forced)
    {
        if (_entering) return;
        _entering = true;
        BeginDetectionUi(server);
        try
        {
            var (_, results) = await ServerActions.EnterAsync(_state, _shell, server, forced,
                (addr, r) => DispatcherQueue.TryEnqueue(() => ApplyResultUi(server, addr, r)),
                rs => DispatcherQueue.TryEnqueue(() => FinishDetectionUi(server, rs)));
            if (results.Count > 0) _results[server.Id] = results;
            // 检测阶段是逐条就地更新的；这里（检测/进服结束后）再重建，更新「上次连接通道」等。
            Rebuild();
        }
        catch (Exception ex)
        {
            Log.Error("进入服务器失败", ex);
            await _shell.ShowMessageAsync("进入服务器失败", ex.Message);
            Rebuild();
        }
        finally
        {
            _entering = false;
        }
    }

    // ------------------------------------------------------------------ add / delete server

    // ------------------------------------------------------------------ 服务器云同步（账号）
    private enum SyncDirection { Cancel, Upload, Download }

    private sealed record SyncDialogChoice(SyncDirection Direction, bool Overwrite);

    private void UpdateSyncButton()
    {
        SyncButtonText.Text = _state.MlAuth.IsSignedIn ? "同步服务器" : "登录后同步";
    }

    /// <summary>弹窗选项说明行：主题圆点 + 标题 + 说明；全部使用 WinUI 主题资源，不使用自定义颜色。</summary>
    private static UIElement BuildChoiceHint(string title, string desc, bool accent = false)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var dot = new TextBlock
        {
            Text = accent ? "●" : "○",
            FontSize = 10,
            Margin = new Thickness(0, 4, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = accent
                ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        Grid.SetColumn(dot, 0);
        var texts = new StackPanel { Spacing = 1 };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = accent
                ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        });
        texts.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        Grid.SetColumn(texts, 1);
        row.Children.Add(dot);
        row.Children.Add(texts);
        return row;
    }

    /// <summary>
    /// 同步弹窗：左右两栏列出本地 / 云端的服务器个数与名字；「覆盖」复选框默认不勾选。
    ///  - 不勾选（默认合并）：两个方向都做合并（两边取并集，全部保留，最终两边一致）；
    ///  - 勾选覆盖：显示警告，按所选方向以一侧为准覆盖另一侧（会丢失另一侧独有的服务器；执行前再二次确认）。
    /// </summary>
    private async Task<SyncDialogChoice> ShowSyncDialogAsync(List<GameServer> local, List<GameServer> online, ServerSyncService.SyncDiff diff)
    {
        var onlineIds = new HashSet<string>(online.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        var localIds = new HashSet<string>(local.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);

        FrameworkElement BuildSideList(string heading, List<GameServer> list, bool isLocal)
        {
            var side = new StackPanel { Spacing = 3 };
            side.Children.Add(new TextBlock
            {
                Text = $"{heading}（{list.Count} 个）",
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5
            });
            if (list.Count == 0)
            {
                side.Children.Add(new TextBlock
                {
                    Text = "（无）",
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });
                return side;
            }
            var inner = new StackPanel { Spacing = 2 };
            foreach (var s in list)
            {
                var name = string.IsNullOrWhiteSpace(s.Name) ? "（未命名）" : s.Name;
                if (isLocal && !onlineIds.Contains(s.Id)) name += "  · 仅本地";
                if (!isLocal && !localIds.Contains(s.Id)) name += "  · 仅云端";
                inner.Children.Add(new TextBlock
                {
                    Text = "• " + name,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
                });
            }
            side.Children.Add(new ScrollViewer
            {
                Content = inner,
                MaxHeight = 140,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
            return side;
        }

        var panel = new StackPanel { Spacing = 10, MinWidth = 560 };

        // 左右两栏：本地 | 云端
        var lists = new Grid { ColumnSpacing = 16 };
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var leftList = BuildSideList("本地", local, true);
        var rightList = BuildSideList("云端", online, false);
        Grid.SetColumn(leftList, 0);
        Grid.SetColumn(rightList, 1);
        lists.Children.Add(leftList);
        lists.Children.Add(rightList);
        panel.Children.Add(lists);

        if (diff.ChangedSameCount > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"另有 {diff.ChangedSameCount} 个同名服务器内容本地与云端不同：合并时以本地内容为准并更新到云端；覆盖时以所选方向为准。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
        }

        var optionsHost = new StackPanel { Spacing = 8 };
        void RenderOptions(bool overwriteMode)
        {
            optionsHost.Children.Clear();
            var up = overwriteMode
                ? (diff.OnlineOnly.Count > 0
                    ? $"以本地列表为准覆盖云端：把本地 {local.Count} 个服务器上传保存到云端；云端独有的 {diff.OnlineOnly.Count} 个服务器会被移除，可能造成云端数据丢失（需二次确认）。"
                    : $"以本地列表为准覆盖云端：把本地 {local.Count} 个服务器上传保存到云端。")
                : "合并模式：保留两边全部服务器，把本地独有的服务器上传补充到云端；云端独有的服务器不会被移除，本地保持不变。";
            var down = overwriteMode
                ? (diff.LocalOnly.Count > 0
                    ? $"以云端列表为准覆盖本地：把云端 {online.Count} 个服务器同步到本地；本地独有的 {diff.LocalOnly.Count} 个服务器会被移除，可能造成本地数据丢失（需二次确认）。"
                    : $"以云端列表为准覆盖本地：把云端 {online.Count} 个服务器同步到本地。")
                : "合并模式：保留两边全部服务器，把云端独有的服务器同步补充到本地；本地独有的服务器不会被移除，云端保持不变。";
            optionsHost.Children.Add(BuildChoiceHint("上传到云端", up, false));
            optionsHost.Children.Add(BuildChoiceHint("同步至本地", down, false));
        }

        // 「覆盖」复选框：默认不勾选（= 合并）；勾选后显示警告并改用覆盖逻辑
        var overwriteBox = new CheckBox
        {
            Content = "覆盖（不合并，直接以所选方向覆盖另一侧）",
            IsChecked = false
        };
        var warnText = new TextBlock
        {
            Text = "⚠ 覆盖模式：会移除另一侧独有的服务器；不勾选则默认合并，保留全部。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Visibility = Visibility.Collapsed
        };
        overwriteBox.Checked += (_, _) =>
        {
            warnText.Visibility = Visibility.Visible;
            RenderOptions(true);
        };
        overwriteBox.Unchecked += (_, _) =>
        {
            warnText.Visibility = Visibility.Collapsed;
            RenderOptions(false);
        };
        RenderOptions(false);
        panel.Children.Add(overwriteBox);
        panel.Children.Add(warnText);
        panel.Children.Add(optionsHost);

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "同步服务器",
            Content = panel,
            PrimaryButtonText = "上传到云端",
            SecondaryButtonText = "同步至本地",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await dialog.ShowAsync();
        var direction = result switch
        {
            ContentDialogResult.Primary => SyncDirection.Upload,
            ContentDialogResult.Secondary => SyncDirection.Download,
            _ => SyncDirection.Cancel
        };
        return new SyncDialogChoice(direction, overwriteBox.IsChecked == true);
    }

    /// <summary>会移除另一侧独有服务器时的二次确认（说明数据丢失风险）；主按钮使用 WinUI 主题强调色。</summary>
    private async Task<bool> ShowDataLossConfirmAsync(string action, int sourceCount, int targetCount, int removedCount, string removedSide, string alternative)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 440 };
        panel.Children.Add(new TextBlock
        {
            Text = $"⚠ {removedSide}独有的 {removedCount} 个服务器将被移除，且无法找回。",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{action}会用{(action == "上传到云端" ? "本地" : "云端")}列表（{sourceCount} 个）覆盖{(action == "上传到云端" ? "云端" : "本地")}（当前 {targetCount} 个）。\n如想保留{removedSide}独有的服务器，请取消并取消勾选「覆盖」后再同步（合并模式会保留两边全部服务器）。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = action == "上传到云端" ? "确认上传到云端？" : "确认同步至本地？",
            Content = panel,
            PrimaryButtonText = "确认" + action,
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void SyncServers_Click(object sender, RoutedEventArgs e)
    {
        if (!_state.MlAuth.IsSignedIn)
        {
            var prompt = new ContentDialog
            {
                XamlRoot = _shell.XamlRoot,
                Title = "同步服务器",
                Content = new TextBlock
                {
                    Text = "服务器信息与 MicLauncher 账号绑定。请先登录账号，再回来同步服务器。",
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 21
                },
                PrimaryButtonText = "去登录",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await prompt.ShowAsync() == ContentDialogResult.Primary)
            {
                await _shell.NavigateToAsync("accounts");
            }
            return;
        }

        SyncButton.IsEnabled = false;
        try
        {
            var cloud = await _state.MlAuth.GetCloudServersAsync();
            if (!cloud.Ok)
            {
                await _shell.ShowMessageAsync("同步服务器失败", cloud.Error ?? "无法获取云端服务器列表。");
                return;
            }

            var local = ServerSyncService.Clone(_state.Settings.Servers.Where(s => !s.IsRecommended));
            var diff = ServerSyncService.Diff(local, cloud.Servers);

            var choice = await ShowSyncDialogAsync(local, cloud.Servers, diff);
            if (choice.Direction == SyncDirection.Cancel) return;

            // ---------- 默认：合并（只把目标一侧更新为并集；另一侧保持不变） ----------
            if (!choice.Overwrite)
            {
                if (!diff.HasOnlineOnly && !diff.HasLocalChanges)
                {
                    await _shell.ShowMessageAsync("无需同步", $"本地与云端一致（共 {local.Count} 个服务器），无需同步。");
                    return;
                }
                var merged = ServerSyncService.Merge(local, cloud.Servers);

                if (choice.Direction == SyncDirection.Upload)
                {
                    // 上传到云端：云端 = 并集（保留云端已有 + 补入本地独有；同名以本地为准）；本地保持不变
                    var savedMerge = await _state.MlAuth.SaveCloudServersAsync(merged);
                    if (!savedMerge.Ok)
                    {
                        await _shell.ShowMessageAsync("合并失败", "合并结果未能保存到云端：" + savedMerge.Error);
                        return;
                    }
                    var parts = new List<string>();
                    if (diff.LocalOnly.Count > 0) parts.Add($"补入本地独有 {diff.LocalOnly.Count} 个");
                    if (diff.ChangedSameCount > 0) parts.Add($"{diff.ChangedSameCount} 个同名服务器以本地内容更新");
                    var detail = parts.Count > 0 ? string.Join("，", parts) + "；" : "";
                    await _shell.ShowMessageAsync("已合并并上传到云端", $"云端已合并为 {merged.Count} 个服务器（{detail}云端原有服务器保留）；本地保持不变，共 {local.Count} 个。");
                    return;
                }

                // 同步至本地：本地 = 并集（保留本地已有 + 补入云端独有；同名保留本地内容）；云端保持不变
                _state.Settings.Servers = merged;
                _state.Config.Save();
                Rebuild();
                var partsLocal = new List<string>();
                if (diff.OnlineOnly.Count > 0) partsLocal.Add($"补入云端独有 {diff.OnlineOnly.Count} 个");
                if (diff.ChangedSameCount > 0) partsLocal.Add($"{diff.ChangedSameCount} 个同名服务器保留本地内容");
                var detailLocal = partsLocal.Count > 0 ? string.Join("，", partsLocal) + "；" : "";
                await _shell.ShowMessageAsync("已合并并同步至本地", $"本地已合并为 {merged.Count} 个服务器（{detailLocal}本地原有服务器保留）；云端保持不变，共 {cloud.Servers.Count} 个。");
                return;
            }

            // ---------- 勾选「覆盖」：按所选方向以一侧为准覆盖另一侧 ----------
            if (choice.Direction == SyncDirection.Upload)
            {
                if (diff.OnlineOnly.Count > 0)
                {
                    var ok = await ShowDataLossConfirmAsync("上传到云端", local.Count, cloud.Servers.Count, diff.OnlineOnly.Count, "云端", "同步至本地");
                    if (!ok) return;
                }
                var saved = await _state.MlAuth.SaveCloudServersAsync(local);
                if (!saved.Ok)
                {
                    await _shell.ShowMessageAsync("同步失败", "本地服务器信息未能上传到云端：" + saved.Error);
                    return;
                }
                var removed = diff.OnlineOnly.Count > 0 ? $"云端原有的 {diff.OnlineOnly.Count} 个服务器已移除。" : "";
                await _shell.ShowMessageAsync("已上传到云端", $"已上传本地 {local.Count} 个服务器到云端。{removed}");
                return;
            }

            if (diff.LocalOnly.Count > 0)
            {
                var ok = await ShowDataLossConfirmAsync("同步至本地", cloud.Servers.Count, local.Count, diff.LocalOnly.Count, "本地", "上传到云端");
                if (!ok) return;
            }
            _state.Settings.Servers = ServerSyncService.Clone(cloud.Servers);
            _state.Settings.RecentServers.RemoveAll(r => !_state.Settings.Servers.Any(s => string.Equals(s.Id, r.ServerId, StringComparison.OrdinalIgnoreCase)));
            _state.Config.Save();
            _expanded.Clear();
            Rebuild();
            var removedLocal = diff.LocalOnly.Count > 0 ? $"本地原有的 {diff.LocalOnly.Count} 个服务器已移除。" : "";
            await _shell.ShowMessageAsync("已同步至本地", $"已将云端 {_state.Settings.Servers.Count} 个服务器同步到本地。{removedLocal}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn("同步服务器失败", ex);
            await _shell.ShowMessageAsync("同步服务器失败", ex.Message);
        }
        finally
        {
            SyncButton.IsEnabled = true;
            UpdateSyncButton();
        }
    }
    private async void AddServer_Click(object sender, RoutedEventArgs e)
    {
        await ShowServerEditorAsync(null);
    }

    /// <summary>
    /// 服主编辑推荐服务器信息（名称 / 备注 / 通道）：走 www/api/owner-server.php，
    /// 与官网账号中心共用同一份数据（server_overrides 表 + /api/servers.php 合并下发）。
    /// 入口只在服务端确认当前登录账号是该推荐服务器的 owner 时才显示。
    /// </summary>
    private async Task ShowOwnerServerEditorAsync(GameServer server)
    {
        var cookie = _state.MlAuth.ActiveMicookie;
        if (!_state.MlAuth.IsSignedIn || string.IsNullOrWhiteSpace(cookie))
        {
            await _shell.ShowMessageAsync("需要登录", "请先登录 MicLauncher 账号后再编辑推荐服务器。");
            return;
        }

        var nameBox = new TextBox
        {
            Header = "服务器名称（1–60 字）", PlaceholderText = "例如：Gorabbit开放共享服务器",
            FontSize = 12.5, MaxLength = 60, Text = server.Name
        };
        var noteBox = new TextBox
        {
            Header = "备注（可选，最多 300 字）", PlaceholderText = "例如：Java 群组服，进服后群昵称请改为游戏名",
            FontSize = 12.5, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 64, MaxHeight = 120, MaxLength = 300, Text = server.Note
        };
        var hint = new TextBlock
        {
            Text = "通道名（可选，留空自动命名）｜地址（域名或 IP）｜端口（留空默认 25565）；1–20 条",
            FontSize = 10.5, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var rowsHost = new StackPanel { Spacing = 6 };
        var rows = new List<OwnerAddressRow>();
        var addRowButton = new Button
        {
            Content = "＋ 添加一条通道", Height = 30, Padding = new Thickness(10, 0, 10, 0),
            FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Left
        };
        var errorText = new TextBlock
        {
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0xB4, 0xAD))
        };

        void SyncAddButton() => addRowButton.IsEnabled = rows.Count < 20;
        void AddRow(string label, string host, int port)
        {
            var labelBox = new TextBox { PlaceholderText = "通道名（可选）", Text = label ?? "", FontSize = 11.5 };
            var hostBox = new TextBox { PlaceholderText = "域名 / IP", Text = host ?? "", FontSize = 11.5 };
            var portBox = new TextBox { PlaceholderText = "25565", Text = port > 0 ? port.ToString() : "25565", FontSize = 11.5 };
            var remove = new Button { Content = "✕", Height = 30, Width = 32, Padding = new Thickness(0), FontSize = 11 };
            ToolTipService.SetToolTip(remove, "删除这条通道");
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(labelBox, 0);
            Grid.SetColumn(hostBox, 1);
            Grid.SetColumn(portBox, 2);
            Grid.SetColumn(remove, 3);
            row.Children.Add(labelBox);
            row.Children.Add(hostBox);
            row.Children.Add(portBox);
            row.Children.Add(remove);
            var entry = new OwnerAddressRow { Root = row, Label = labelBox, Host = hostBox, Port = portBox };
            remove.Click += (_, _) =>
            {
                rows.Remove(entry);
                rowsHost.Children.Remove(row);
                SyncAddButton();
            };
            rows.Add(entry);
            rowsHost.Children.Add(row);
            SyncAddButton();
        }
        foreach (var a in server.Addresses) AddRow(a.Label, a.Host, a.Port);
        if (rows.Count == 0) AddRow("", "", 25565);
        addRowButton.Click += (_, _) => { if (rows.Count < 20) AddRow("", "", 25565); };

        var panel = new StackPanel { Spacing = 8, MinWidth = 500 };
        panel.Children.Add(errorText);
        panel.Children.Add(nameBox);
        panel.Children.Add(noteBox);
        panel.Children.Add(hint);
        panel.Children.Add(rowsHost);
        panel.Children.Add(addRowButton);

        var saved = false;
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "编辑推荐服务器信息",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            MaxWidth = 720
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                errorText.Text = "";
                var name = (nameBox.Text ?? "").Trim();
                if (name.Length == 0 || name.Length > 60)
                {
                    args.Cancel = true;
                    errorText.Text = "请填写服务器名称（1–60 个字符）。";
                    errorText.Visibility = Visibility.Visible;
                    return;
                }
                var note = (noteBox.Text ?? "").Trim();
                if (note.Length > 300)
                {
                    args.Cancel = true;
                    errorText.Text = "备注最多 300 个字符。";
                    errorText.Visibility = Visibility.Visible;
                    return;
                }
                if (rows.Count < 1 || rows.Count > 20)
                {
                    args.Cancel = true;
                    errorText.Text = "通道需为 1–20 条。";
                    errorText.Visibility = Visibility.Visible;
                    return;
                }
                var addresses = new List<ServerAddress>();
                for (var i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    var label = (r.Label.Text ?? "").Trim();
                    var host = (r.Host.Text ?? "").Trim();
                    var portText = (r.Port.Text ?? "").Trim();
                    if (label.Length > 30)
                    {
                        args.Cancel = true;
                        errorText.Text = $"第 {i + 1} 条通道的名称最多 30 个字符。";
                        errorText.Visibility = Visibility.Visible;
                        return;
                    }
                    if (host.Length == 0 || host.Length > 253 || host.Any(char.IsWhiteSpace) ||
                        !host.All(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' || c == ':'))
                    {
                        args.Cancel = true;
                        errorText.Text = $"第 {i + 1} 条通道的地址不合法：请填域名或 IP（不要带端口、空格或协议）。";
                        errorText.Visibility = Visibility.Visible;
                        return;
                    }
                    var port = 25565;
                    if (portText.Length > 0 && (!int.TryParse(portText, out port) || port < 1 || port > 65535))
                    {
                        args.Cancel = true;
                        errorText.Text = $"第 {i + 1} 条通道的端口需为 1–65535。";
                        errorText.Visibility = Visibility.Visible;
                        return;
                    }
                    addresses.Add(new ServerAddress { Label = label, Host = host, Port = port, ExplicitPort = port != 25565 });
                }

                dialog.IsPrimaryButtonEnabled = false;
                dialog.PrimaryButtonText = "正在保存…";
                var (ok, err) = await ServerCatalog.SaveOwnedServerAsync(cookie, server.Id, name, note, addresses);
                if (!ok)
                {
                    args.Cancel = true;
                    errorText.Text = string.IsNullOrWhiteSpace(err) ? "保存失败，请稍后重试。" : err;
                    errorText.Visibility = Visibility.Visible;
                    return;
                }
                saved = true;
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                errorText.Text = "保存失败：" + ex.Message;
                errorText.Visibility = Visibility.Visible;
            }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                dialog.PrimaryButtonText = "保存";
                deferral.Complete();
            }
        };
        await dialog.ShowAsync();
        if (!saved) return;

        await ServerCatalog.RefreshAsync(force: true);
        await RefreshOwnedServerAsync();
        Rebuild();
        _shell.Toast("服务器信息已保存", "名称、备注和通道已同步到官网与启动器。", ToastKind.Success);
    }

    /// <summary>
    /// 添加 / 编辑服务器弹窗（同一套 UI）：
    ///  · 默认「逐条填写」：每条线路两个输入框——地址（占 2/3）+ 通道名（占 1/3，可选；留空自动命名 通道1/2/3/4…）；
    ///  · 可切换到「一键粘贴」：每行一条（`地址` / `地址 通道名` / `通道名 | 地址`），未命名条自动填入 通道1/2/3/4…；
    ///  · 备注输入框右侧「探查 MOTD」：并行探查所有有效线路，选延迟最低且返回了 MOTD 的线路，清洗后填入备注；
    ///  · existing != null 时为编辑已有自建服务器（保留 Id / 最近游玩记录，保存后重新检测）。
    /// </summary>
    private async Task ShowServerEditorAsync(GameServer? existing)
    {
        var isEdit = existing is not null;
        var nameBox = new TextBox
        {
            Header = "服务器名称", PlaceholderText = "例如：我的生存服", FontSize = 12.5,
            Text = existing?.Name ?? ""
        };

        // ---- 线路输入：逐条填写（行）/ 一键粘贴（多行文本）两种模式，可随时来回切换 ----
        var rowsHost = new StackPanel { Spacing = 6 };
        var rowEditors = new List<(TextBox Addr, TextBox Label, Grid Row)>();
        var addRowButton = new Button
        {
            Content = "＋ 添加一条线路", Height = 30, Padding = new Thickness(10, 0, 10, 0),
            FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Left
        };
        var addrBox = new TextBox
        {
            Header = "线路地址（每行一条，可多条）",
            PlaceholderText = "地址 或 地址 通道名，例如：frp-tip.com:46810 南方移动通道",
            FontSize = 12.5, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 118, MaxHeight = 210, Visibility = Visibility.Collapsed
        };
        var pasteSwitch = new ToggleSwitch
        {
            Header = "输入方式",
            OffContent = "逐条填写（每条线路：地址 + 通道名，两个输入框）",
            OnContent = "一键粘贴（每行一条，自动命名 通道1/2/3/4）",
            IsOn = false
        };
        var modeHint = new TextBlock
        {
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };

        var rowsColumns = new Grid { ColumnSpacing = 8 };
        rowsColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        rowsColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowsColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        var colAddr = new TextBlock { Text = "地址（占 2/3）", FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
        var colLabel = new TextBlock { Text = "通道名（可选，占 1/3）", FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
        Grid.SetColumn(colLabel, 1);
        rowsColumns.Children.Add(colAddr);
        rowsColumns.Children.Add(colLabel);
        var rowsBlock = new StackPanel { Spacing = 5 };
        rowsBlock.Children.Add(rowsColumns);
        rowsBlock.Children.Add(rowsHost);
        rowsBlock.Children.Add(addRowButton);

        void RefreshModeUi()
        {
            var paste = pasteSwitch.IsOn;
            rowsBlock.Visibility = paste ? Visibility.Collapsed : Visibility.Visible;
            addrBox.Visibility = paste ? Visibility.Visible : Visibility.Collapsed;
            modeHint.Text = paste
                ? "每行一条线路：`地址`、`地址 通道名` 或 `通道名 | 地址` 均可；不写通道名会自动填入 通道1 / 通道2 / 通道3 / 通道4…"
                : "每条线路两个输入框：左边填地址（占 2/3），右边填通道名（可选，占 1/3）；不写通道名会自动按条目命名 通道1 / 通道2 / 通道3 / 通道4…";
        }

        void UpdateRemoveButtons()
        {
            foreach (var r in rowEditors)
            {
                if (r.Row.Children.Count >= 3 && r.Row.Children[2] is Button b)
                    b.IsEnabled = rowEditors.Count > 1;
            }
        }

        void AddRow(string addr = "", string label = "")
        {
            var addrTb = new TextBox { PlaceholderText = "地址，如 frp-tip.com:46810", FontSize = 12.5, Text = addr };
            var labelTb = new TextBox { PlaceholderText = "通道名（可留空）", FontSize = 12.5, Text = label };
            var remove = new Button
            {
                Content = "✕", Width = 28, Height = 32, Padding = new Thickness(0), FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(remove, "移除这条线路");
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.Children.Add(addrTb);
            Grid.SetColumn(labelTb, 1);
            row.Children.Add(labelTb);
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);
            rowEditors.Add((addrTb, labelTb, row));
            rowsHost.Children.Add(row);
            remove.Click += (_, _) =>
            {
                if (rowEditors.Count <= 1) return;
                rowEditors.RemoveAll(x => ReferenceEquals(x.Row, row));
                rowsHost.Children.Remove(row);
                UpdateRemoveButtons();
            };
            UpdateRemoveButtons();
        }

        // 初始行：编辑时按已有线路逐条填入；新增时先给一行空白。
        if (isEdit && existing!.Addresses.Count > 0)
        {
            foreach (var a in existing.Addresses) AddRow(a.DisplayAddress, a.Label ?? "");
        }
        else
        {
            AddRow();
        }
        addRowButton.Click += (_, _) => AddRow();

        // 切换模式时在「行」与「粘贴文本」之间转换，尽量保留已输入内容。
        pasteSwitch.Toggled += (_, _) =>
        {
            if (pasteSwitch.IsOn)
            {
                // 行 → 粘贴文本：有通道名的写成「地址 通道名」，留空名的只写地址。
                var lines = new List<string>();
                foreach (var (a, l, _) in rowEditors)
                {
                    var addr = a.Text.Trim();
                    var label = l.Text.Trim();
                    if (addr.Length == 0) continue;
                    lines.Add(label.Length > 0 ? addr + " " + label : addr);
                }
                addrBox.Text = string.Join("\r\n", lines);
            }
            else
            {
                // 粘贴文本 → 行：逐行宽容解析；无法识别的行原样放进地址框让用户修改。
                // 粘贴框为空时保留原先行内容（用户可能只是误切了模式）。
                var text = addrBox.Text;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    rowsHost.Children.Clear();
                    rowEditors.Clear();
                    foreach (var raw in text!.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0) continue;
                        if (TrySplitPastedLine(line, out var addrText, out var label) && ServerAddress.TryParse(addrText, out var parsed))
                            AddRow(parsed.DisplayAddress, label);
                        else
                            AddRow(line, "");
                    }
                    if (rowEditors.Count == 0) AddRow();
                }
            }
            RefreshModeUi();
        };

        // ---- 备注 + 右侧「探查 MOTD」按钮 ----
        var noteBox = new TextBox
        {
            Header = "备注（可选）", PlaceholderText = "例如：Java 群组服，群昵称改为 MC 用户名", FontSize = 12.5,
            Text = existing?.Note ?? ""
        };
        var probeButton = new Button
        {
            Content = "探查 MOTD", Height = 32, Padding = new Thickness(12, 0, 12, 0), FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        ToolTipService.SetToolTip(probeButton, "并行探查各条线路，读取服务器 MOTD（取延迟最低且返回 MOTD 的线路）并填入备注");
        var noteRow = new Grid { ColumnSpacing = 8 };
        noteRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        noteRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        noteRow.Children.Add(noteBox);
        Grid.SetColumn(probeButton, 1);
        noteRow.Children.Add(probeButton);
        var probeStatus = new TextBlock
        {
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var errorText = new TextBlock
        {
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0xB4, 0xAD))
        };

        // 取当前输入里的全部有效线路（用于并行探查 MOTD；「逐条填写」与「一键粘贴」两种模式都支持多条）。
        List<ServerAddress> AddressesForProbe()
        {
            var list = new List<ServerAddress>();
            if (pasteSwitch.IsOn)
            {
                foreach (var raw in (addrBox.Text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = raw.Trim();
                    if (line.Length == 0) continue;
                    if (TrySplitPastedLine(line, out var at, out _) && ServerAddress.TryParse(at, out var pa)) list.Add(pa);
                }
            }
            else
            {
                foreach (var (a, _, _) in rowEditors)
                {
                    var t = a.Text.Trim();
                    if (t.Length == 0) continue;
                    if (ServerAddress.TryParse(t, out var ra)) list.Add(ra);
                }
            }
            return list.GroupBy(x => x.DisplayAddress, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        }

        probeButton.Click += async (_, _) =>
        {
            errorText.Visibility = Visibility.Collapsed;
            var targets = AddressesForProbe();
            if (targets.Count == 0)
            {
                probeStatus.Text = "请先填写至少一条有效的线路地址，再探查 MOTD。";
                probeStatus.Visibility = Visibility.Visible;
                return;
            }
            probeButton.IsEnabled = false;
            probeStatus.Visibility = Visibility.Visible;
            probeStatus.Text = targets.Count == 1
                ? $"正在连接 {targets[0].DisplayAddress} 读取 MOTD…"
                : $"正在并行探查 {targets.Count} 条线路的 MOTD…";
            try
            {
                // 多条线路并行探测（每条 2.5 秒超时）；优先使用「可达且返回了 MOTD」中延迟最低的线路。
                var probed = await Task.WhenAll(targets.Select(async a =>
                {
                    var rr = await ServerPingService.PingAsync(a);
                    return (Addr: a, Result: rr, Motd: CleanMotd(rr.Motd));
                }));
                var reachable = probed.Where(x => x.Result.Reachable).ToList();
                var usable = reachable.Where(x => x.Motd.Length > 0).OrderBy(x => x.Result.LatencyMs).ToList();
                if (usable.Count > 0)
                {
                    var best = usable[0];
                    noteBox.Text = best.Motd;
                    var bestLabel = best.Addr.DisplayLabel;
                    var bestSource = string.Equals(bestLabel, best.Addr.DisplayAddress, StringComparison.OrdinalIgnoreCase)
                        ? bestLabel
                        : $"{bestLabel}（{best.Addr.DisplayAddress}）";
                    probeStatus.Text = targets.Count == 1
                        ? $"已填入 MOTD（来自 {best.Addr.DisplayAddress}，{best.Result.LatencyMs} ms）"
                        : $"已填入 MOTD（来自最优线路 {bestSource}，{best.Result.LatencyMs} ms；{reachable.Count}/{targets.Count} 条可达）";
                    return;
                }
                if (reachable.Count > 0)
                {
                    probeStatus.Text = $"已连接 {reachable.Count}/{targets.Count} 条线路，但服务器都没有返回可用的 MOTD。";
                    return;
                }
                var firstErr = probed.Select(x => x.Result.Error).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)) ?? "服务器未响应";
                probeStatus.Text = targets.Count == 1
                    ? "探查失败：" + firstErr
                    : $"探查失败：{targets.Count} 条线路均不可达（{firstErr}）。";
            }
            catch (Exception ex)
            {
                probeStatus.Text = "探查失败：" + ex.Message;
            }
            finally
            {
                probeButton.IsEnabled = true;
            }
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 480 };
        panel.Children.Add(nameBox);
        panel.Children.Add(pasteSwitch);
        panel.Children.Add(modeHint);
        panel.Children.Add(rowsBlock);
        panel.Children.Add(addrBox);
        panel.Children.Add(noteRow);
        panel.Children.Add(probeStatus);
        panel.Children.Add(errorText);
        RefreshModeUi();

        GameServer? added = null;
        GameServer? edited = null;
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = isEdit ? "编辑服务器" : "添加服务器",
            Content = panel,
            PrimaryButtonText = isEdit ? "保存" : "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += (dialogSender, args) =>
        {
            errorText.Visibility = Visibility.Collapsed;
            errorText.Text = "";
            var name = nameBox.Text.Trim();
            if (name.Length == 0)
            {
                args.Cancel = true;
                errorText.Text = "请填写服务器名称。";
                errorText.Visibility = Visibility.Visible;
                return;
            }

            List<ServerAddress> addresses;
            string error;
            if (pasteSwitch.IsOn)
            {
                addresses = ParseAddressLines(addrBox.Text, out error);
            }
            else
            {
                addresses = new List<ServerAddress>();
                error = "";
                var idx = 0;
                foreach (var (a, l, _) in rowEditors)
                {
                    idx++;
                    var addrText = a.Text.Trim();
                    var label = l.Text.Trim();
                    if (addrText.Length == 0)
                    {
                        if (label.Length > 0) { error = $"第 {idx} 条线路缺少地址（只填了通道名「{label}」）。"; break; }
                        continue;
                    }
                    if (!ServerAddress.TryParse(addrText, out var addr))
                    {
                        error = $"第 {idx} 条线路地址格式不对：「{addrText}」（示例：frp-tip.com:46810）";
                        break;
                    }
                    addr.Label = label;
                    addresses.Add(addr);
                }
            }
            if (addresses.Count == 0)
            {
                args.Cancel = true;
                errorText.Text = string.IsNullOrEmpty(error) ? "请至少填写一条线路地址。" : error;
                errorText.Visibility = Visibility.Visible;
                return;
            }
            // 没写通道名：按条目自动命名 通道1 / 通道2 / 通道3 / 通道4 …
            for (var i = 0; i < addresses.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(addresses[i].Label))
                    addresses[i].Label = "通道" + (i + 1);
            }
            if (existing is null)
            {
                added = new GameServer { Name = name, Note = noteBox.Text.Trim(), Addresses = addresses };
                _state.Settings.Servers.Add(added);
                _expanded.Add(added.Id);
            }
            else
            {
                existing.Name = name;
                existing.Note = noteBox.Text.Trim();
                existing.Addresses = addresses;
                edited = existing;
                _expanded.Add(existing.Id);
                // 最近游玩记录里保存的是名称快照：名称/通道标签变了同步更新。
                foreach (var rec in _state.Settings.RecentServers.Where(r => string.Equals(r.ServerId, existing.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    rec.Name = name;
                    var matched = addresses.FirstOrDefault(a => string.Equals(a.ConnectAddress, rec.ConnectAddress, StringComparison.OrdinalIgnoreCase));
                    if (matched is not null) rec.AddressLabel = matched.DisplayLabel;
                }
            }
            _state.Config.Save();
        };
        await dialog.ShowAsync();
        Rebuild();
        if (added is not null)
        {
            await DetectOneAsync(added);
        }
        else if (edited is not null)
        {
            _results.Remove(edited.Id);
            await DetectOneAsync(edited);
        }
    }

    /// <summary>清理探查到的 MOTD：去掉 § 格式代码、合并换行/空白、限制长度，适合填入备注。</summary>
    private static string CleanMotd(string? motd)
    {
        var s = motd ?? "";
        s = System.Text.RegularExpressions.Regex.Replace(s, "§[0-9A-Fa-fK-ORk-or]", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s*\r?\n\s*", " / ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[ \t]+", " ");
        s = s.Trim();
        if (s.Length > 200) s = s[..200] + "…";
        return s;
    }

    /// <summary>把「一键粘贴」的一行拆成地址文本 + 通道名（宽容：无法拆分时地址文本=整行）。</summary>
    private static bool TrySplitPastedLine(string line, out string addressText, out string label)
    {
        addressText = "";
        label = "";
        var t = (line ?? "").Trim();
        if (t.Length == 0) return false;

        var bar = t.IndexOf('|');
        if (bar > 0)
        {
            label = t[..bar].Trim();
            addressText = t[(bar + 1)..].Trim();
            return ServerAddress.TryParse(addressText, out _);
        }
        var parts = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && ServerAddress.TryParse(parts[^1], out _))
        {
            addressText = parts[^1];
            label = string.Join(" ", parts.Take(parts.Length - 1));
            return true;
        }
        if (parts.Length >= 2 && ServerAddress.TryParse(parts[0], out _))
        {
            addressText = parts[0];
            label = string.Join(" ", parts.Skip(1));
            return true;
        }
        addressText = t;
        label = "";
        return ServerAddress.TryParse(t, out _);
    }

    private static List<ServerAddress> ParseAddressLines(string text, out string error)
    {
        error = "";
        var list = new List<ServerAddress>();
        // 注意：WinUI TextBox 的多行文本在运行时用 '\r' 分隔（不是 '\n'）；必须同时按 '\r' 与 '\n' 切分，
        // 否则一键粘贴多行会被当成一整条地址而误报「地址格式不对」。
        foreach (var rawLine in (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (!TrySplitPastedLine(line, out var addressText, out var label) || !ServerAddress.TryParse(addressText, out var addr))
            {
                error = $"地址格式不对：「{line}」（示例：frp-tip.com:46810 或 frp-tip.com:46810 南方移动通道）";
                return new List<ServerAddress>();
            }
            addr.Label = label;
            list.Add(addr);
        }
        return list;
    }

    private async Task DeleteServerAsync(GameServer server)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "删除服务器",
            Content = $"确定要从列表中删除「{server.Name}」吗？它的 {server.Addresses.Count} 条线路也会一并移除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _state.Settings.Servers.RemoveAll(x => x.Id == server.Id);
        _state.Settings.RecentServers.RemoveAll(x => x.ServerId == server.Id);
        _state.Config.Save();
        _results.Remove(server.Id);
        _expanded.Remove(server.Id);
        _ui.Remove(server.Id);
        Rebuild();
    }
}
