using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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

    private readonly Dictionary<string, ServerUiRefs> _ui = new(StringComparer.OrdinalIgnoreCase);

    public ServersPage()
    {
        InitializeComponent();
    }

    public async Task OnShownAsync()
    {
        UpdateSyncButton();
        Rebuild();
        await ServerCatalog.RefreshAsync();
        Rebuild();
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
                Text = "还没有添加自己的服务器。点右上角「添加服务器」，可以填名称和多条线路（地址）。",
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
        // 而是把「一键进入」浮在头部的右侧（视觉上仍属于头部：名字 / 上次连接通道 / 一键进入）。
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
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 17, 60, 0)
        };
        ToolTipService.SetToolTip(enter, "自动检测所有线路，选择最快的一条并进入服务器");
        enter.Click += async (_, _) => await EnterServerAsync(server, null);
        root.Children.Add(enter);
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
        // 右侧留给 overlay 的「一键进入」按钮与 Expander 自带箭头。
        var left = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Margin = new Thickness(0, 0, 110, 0)
        };
        left.Children.Add(new TextBlock
        {
            Text = server.Name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        left.Children.Add(new TextBlock
        {
            Text = "上次连接通道：" + ServerActions.LastChannelText(_state.Settings, server),
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        return left;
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
            var del = new HyperlinkButton { Content = "删除这个服务器", FontSize = 11, Padding = new Thickness(0) };
            del.Click += async (_, _) => await DeleteServerAsync(server);
            panel.Children.Add(del);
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
                _shell.Toast("检测完成", $"{server.Name}：所有线路均未响应。", ToastKind.Error);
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
    private enum SyncChoice { Cancel, Overwrite, Merge }

    private void UpdateSyncButton()
    {
        SyncButtonText.Text = _state.MlAuth.IsSignedIn ? "同步服务器" : "登录后同步";
    }

    private static SolidColorBrush HexBrush(string hex)
    {
        var r = Convert.ToByte(hex.Substring(1, 2), 16);
        var g = Convert.ToByte(hex.Substring(3, 2), 16);
        var b = Convert.ToByte(hex.Substring(5, 2), 16);
        return new SolidColorBrush(ColorHelper.FromArgb(255, r, g, b));
    }

    /// <summary>弹窗选项说明行：左侧强调色竖条 + 标题 + 说明。</summary>
    private static UIElement BuildChoiceHint(string title, string desc, string colorHex)
    {
        var color = HexBrush(colorHex);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bar = new Border
        {
            Width = 4,
            Height = 20,
            CornerRadius = new CornerRadius(2),
            Background = color,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 0, 0)
        };
        Grid.SetColumn(bar, 0);
        var texts = new StackPanel { Spacing = 1 };
        texts.Children.Add(new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = color });
        texts.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        Grid.SetColumn(texts, 1);
        row.Children.Add(bar);
        row.Children.Add(texts);
        return row;
    }

    /// <summary>冲突弹窗：云端有本地没有的服务器时，让用户选择 取消 / 覆盖 / 合并（合并=蓝色，覆盖=红色）。</summary>
    private async Task<SyncChoice> ShowConflictDialogAsync(List<GameServer> local, List<GameServer> online, ServerSyncService.SyncDiff diff)
    {
        var onlineNames = string.Join("、", diff.OnlineOnly.Take(5).Select(s => "「" + s.Name + "」"));
        if (diff.OnlineOnly.Count > 5) onlineNames += $" 等 {diff.OnlineOnly.Count} 个";

        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = "云端有本地没有的服务器，请选择处理方式：",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"本地 {local.Count} 个 · 云端 {online.Count} 个\n仅本地有 {diff.LocalOnly.Count} 个 · 仅云端有 {diff.OnlineOnly.Count} 个：{onlineNames}",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        panel.Children.Add(BuildChoiceHint("合并", "保留本地全部服务器，并把云端独有的服务器补进来；合并结果同时保存到本地与云端。", "#2B6CF6"));
        panel.Children.Add(BuildChoiceHint("覆盖", "用云端列表替换本地：本地独有的服务器会被移除且不会上传到云端，可能造成数据丢失（需二次确认）。", "#D93F3A"));
        panel.Children.Add(BuildChoiceHint("取消", "不修改本地与云端，稍后再同步。", "#8B98A9"));

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "同步服务器 · 发现云端有本地没有的服务器",
            Content = panel,
            PrimaryButtonText = "合并",
            SecondaryButtonText = "覆盖",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None,
            PrimaryButtonStyle = (Style)Application.Current.Resources["BlueChoiceButtonStyle"],
                CloseButtonStyle = (Style)Application.Current.Resources["NeutralChoiceButtonStyle"],
            SecondaryButtonStyle = (Style)Application.Current.Resources["DangerChoiceButtonStyle"]
        };
        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => SyncChoice.Merge,
            ContentDialogResult.Secondary => SyncChoice.Overwrite,
            _ => SyncChoice.Cancel
        };
    }

    /// <summary>覆盖的二次确认：明确说明数据丢失风险（本地独有服务器将被移除且不会上传云端）。默认按钮为「取消」。</summary>
    private async Task<bool> ShowOverwriteConfirmAsync(int localTotal, int onlineTotal, int localOnlyCount)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 440 };
        panel.Children.Add(new TextBlock
        {
            Text = $"⚠ 覆盖会删除本地独有的 {localOnlyCount} 个服务器，且不会上传到云端，可能造成数据丢失且无法找回。",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
            Foreground = HexBrush("#FF8A80")
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"覆盖后，本地服务器列表将以云端为准：本地 {localTotal} 个 → 云端 {onlineTotal} 个。\n如想保留本地独有的服务器，请取消并改选「合并」。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "确认覆盖本地服务器？",
            Content = panel,
            PrimaryButtonText = "确认覆盖",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.None,
            PrimaryButtonStyle = (Style)Application.Current.Resources["DangerChoiceButtonStyle"],
            SecondaryButtonStyle = (Style)Application.Current.Resources["NeutralChoiceButtonStyle"]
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
                DefaultButton = ContentDialogButton.None,
                PrimaryButtonStyle = (Style)Application.Current.Resources["BlueChoiceButtonStyle"],
                CloseButtonStyle = (Style)Application.Current.Resources["NeutralChoiceButtonStyle"]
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
            // 1) 拉取云端列表
            var cloud = await _state.MlAuth.GetCloudServersAsync();
            if (!cloud.Ok)
            {
                await _shell.ShowMessageAsync("同步服务器失败", cloud.Error ?? "无法获取云端服务器列表。");
                return;
            }

            var local = ServerSyncService.Clone(_state.Settings.Servers.Where(s => !s.IsRecommended));
            var diff = ServerSyncService.Diff(local, cloud.Servers);

            // 情况一：云端有本地没有的 → 取消 / 覆盖 / 合并（覆盖需二次确认 + 数据丢失说明）
            if (diff.HasOnlineOnly)
            {
                var choice = await ShowConflictDialogAsync(local, cloud.Servers, diff);
                if (choice == SyncChoice.Cancel) return;

                if (choice == SyncChoice.Overwrite)
                {
                    var confirmed = await ShowOverwriteConfirmAsync(_state.Settings.Servers.Count, cloud.Servers.Count, diff.LocalOnly.Count);
                    if (!confirmed) return;

                    _state.Settings.Servers = ServerSyncService.Clone(cloud.Servers);
                    _state.Settings.RecentServers.RemoveAll(r => !_state.Settings.Servers.Any(s => string.Equals(s.Id, r.ServerId, StringComparison.OrdinalIgnoreCase)));
                    _state.Config.Save();
                    _expanded.Clear();
                    Rebuild();
                    var removed = diff.LocalOnly.Count > 0 ? $"本地原有的 {diff.LocalOnly.Count} 个服务器已移除。" : "";
                    await _shell.ShowMessageAsync("已覆盖本地服务器", $"已用云端列表覆盖本地：当前共 {_state.Settings.Servers.Count} 个服务器。{removed}");
                    return;
                }

                // 合并：保留本地 + 补入云端独有 → 保存本地并上传云端
                var merged = ServerSyncService.Merge(local, cloud.Servers);
                var savedMerge = await _state.MlAuth.SaveCloudServersAsync(merged);
                if (!savedMerge.Ok)
                {
                    await _shell.ShowMessageAsync("合并失败", "合并结果未能保存到云端：" + savedMerge.Error);
                    return;
                }
                _state.Settings.Servers = merged;
                _state.Config.Save();
                Rebuild();
                await _shell.ShowMessageAsync("已合并并同步", $"合并完成：保留本地 {local.Count} 个，补充云端独有 {diff.OnlineOnly.Count} 个，共 {merged.Count} 个；已同时保存到本地与云端。");
                return;
            }

            // 情况二：云端没有本地没有的 → 本地只比线上多（或本地有新增/修改）→ 直接补到线上
            if (diff.HasLocalChanges)
            {
                var savedPush = await _state.MlAuth.SaveCloudServersAsync(local);
                if (!savedPush.Ok)
                {
                    await _shell.ShowMessageAsync("同步失败", "本地服务器信息未能上传到云端：" + savedPush.Error);
                    return;
                }
                var parts = new List<string>();
                if (diff.LocalOnly.Count > 0) parts.Add($"新增 {diff.LocalOnly.Count} 个");
                if (diff.ChangedSameCount > 0) parts.Add($"修改 {diff.ChangedSameCount} 个");
                await _shell.ShowMessageAsync("已同步到云端", $"本地共有 {local.Count} 个服务器；已将本地{string.Join("、", parts)}补到线上（云端当前共 {local.Count} 个）。");
                return;
            }

            // 情况三：本地与云端完全一致
            await _shell.ShowMessageAsync("无需同步", $"本地与云端一致（共 {local.Count} 个服务器），无需同步。");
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
        var nameBox = new TextBox { Header = "服务器名称", PlaceholderText = "例如：我的生存服", FontSize = 12.5 };
        var addrBox = new TextBox
        {
            Header = "线路地址（每行一条，可多条）",
            PlaceholderText = "地址 或 地址 线路名，例如：frp-tip.com:46810 南方移动通道",
            FontSize = 12.5, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 110, MaxHeight = 200
        };
        var noteBox = new TextBox
        {
            Header = "备注（可选）", PlaceholderText = "例如：Java 群组服，群昵称改为 MC 用户名", FontSize = 12.5
        };
        var errorText = new TextBlock
        {
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0xB4, 0xAD))
        };
        var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
        panel.Children.Add(nameBox);
        panel.Children.Add(addrBox);
        panel.Children.Add(noteBox);
        panel.Children.Add(errorText);

        GameServer? added = null;
        var dialog = new ContentDialog
        {
            XamlRoot = _shell.XamlRoot,
            Title = "添加服务器",
            Content = panel,
            PrimaryButtonText = "添加",
            PrimaryButtonStyle = (Style)Application.Current.Resources["BlueChoiceButtonStyle"],
                CloseButtonStyle = (Style)Application.Current.Resources["NeutralChoiceButtonStyle"],
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None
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
            var addresses = ParseAddressLines(addrBox.Text, out var error);
            if (addresses.Count == 0)
            {
                args.Cancel = true;
                errorText.Text = string.IsNullOrEmpty(error) ? "请至少填写一条线路地址。" : error;
                errorText.Visibility = Visibility.Visible;
                return;
            }
            added = new GameServer { Name = name, Note = noteBox.Text.Trim(), Addresses = addresses };
            _state.Settings.Servers.Add(added);
            _state.Config.Save();
            _expanded.Add(added.Id);
        };
        await dialog.ShowAsync();
        Rebuild();
        if (added is not null) await DetectOneAsync(added);
    }

    private static List<ServerAddress> ParseAddressLines(string text, out string error)
    {
        error = "";
        var list = new List<ServerAddress>();
        foreach (var rawLine in (text ?? "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            string label;
            string addressText;
            var bar = line.IndexOf('|');
            if (bar > 0)
            {
                label = line[..bar].Trim();
                addressText = line[(bar + 1)..].Trim();
            }
            else
            {
                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && ServerAddress.TryParse(parts[^1], out _))
                {
                    addressText = parts[^1];
                    label = string.Join(" ", parts.Take(parts.Length - 1));
                }
                else if (parts.Length >= 2 && ServerAddress.TryParse(parts[0], out _))
                {
                    addressText = parts[0];
                    label = string.Join(" ", parts.Skip(1));
                }
                else
                {
                    addressText = line;
                    label = "";
                }
            }

            if (!ServerAddress.TryParse(addressText, out var addr))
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
            PrimaryButtonStyle = (Style)Application.Current.Resources["DangerChoiceButtonStyle"],
                CloseButtonStyle = (Style)Application.Current.Resources["NeutralChoiceButtonStyle"],
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None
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