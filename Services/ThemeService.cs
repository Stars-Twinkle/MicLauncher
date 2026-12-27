using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace MicLauncher.Services;

/// <summary>
/// 启动器主题色（强调色）服务 —— 仅向已激活用户开放。
///
/// 安全设计（「加密主题色的编码」）：
///  · 自定义主题的**名称与色值不写在客户端代码里**；调色板只存在于服务端。
///  · 只有许可证校验有效时，服务端才下发 AES-256-GCM 加密主题包（key = HKDF-SHA256(许可证哈希)）。
///    客户端用本地有效许可证哈希派生同一密钥解密；未激活 / 无效许可证既拿不到密文，也没有可用密钥。
///  · 本地仅缓存该密文（ThemeVaultCache；离开有效许可证哈希无法解密）；选中的选项 key 以 DPAPI 加密保存（AccentProtected）。
///  · 未解锁时（未激活 / 许可证被撤销、替换、解绑失效）强制使用系统强调色；设置页「外观」置灰，激活后才可用。
///  · 所有颜色只覆盖本进程的 WinUI 资源，不修改 Windows 主题 / 系统强调色（「跟随系统」只读取系统强调色）。
/// </summary>
public static class ThemeService
{
    public sealed record AccentOption(string Key, string Name, string? Hex);

    /// <summary>始终可用的默认项（使用系统强调色；不涉及加密调色板）。</summary>
    public static readonly AccentOption SystemOption = new("System", "跟随系统（默认）", null);

    private const string ThemeApiUrl = "https://api.miclauncher.cn/api/license/theme.php";
    private const string AppearanceApiUrl = "https://api.miclauncher.cn/api/license/appearance.php";
    private const string VaultInfo = "MicLauncher.ThemeVault.v1";
    private static readonly byte[] VaultInfoBytes = Encoding.UTF8.GetBytes(VaultInfo);
    private const string AppearanceInfo = "MicLauncher.AppearanceVault.v1"; // 域分离：与内置调色板不同密钥上下文
    private static readonly byte[] AppearanceInfoBytes = Encoding.UTF8.GetBytes(AppearanceInfo);
    // 非机密协议参数（与 api/license/theme.php 一致）；真正的密钥来自有效许可证哈希，不在客户端保存。
    private static readonly byte[] VaultSalt = Convert.FromHexString("78e67302ee5a38ab48b962d46469c56c");
    private static readonly byte[] AppearanceSalt = Convert.FromHexString("9c1b7e2a58d4f603a1c9e7b2d4f68013");

    private static readonly object Gate = new();
    private static readonly List<AccentOption> _palette = new();
    private static Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue;
    private static bool _unlocked;
    private static string _currentKey = "System";
    private static string _licenseHash = "";
    private static string _customAccentHex = "";
    private static string _backgroundDataUrl = "";
    private static string _appearanceBlob = "";

    /// <summary>自定义强调色（#RRGGBB，来自已解密的加密外观包；空 = 未设置）。</summary>
    public static string CustomAccentHex => _customAccentHex;
    /// <summary>自定义背景图 dataURL（来自已解密的加密外观包；空 = 无背景）。</summary>
    public static string BackgroundDataUrl => _backgroundDataUrl;
    public static bool HasCustomAccent => _customAccentHex.Length > 0;
    public static bool HasBackground => _backgroundDataUrl.Length > 0;

    public static bool IsUnlocked => _unlocked;

    /// <summary>当前实际生效的主题 key（未解锁时恒为 System）。</summary>
    public static string CurrentKey => _unlocked ? NormalizeSaved(DecodeSavedKey()) : "System";

    /// <summary>可选主题（未解锁时只有「跟随系统」；解锁后为系统 + 服务端下发的调色板）。</summary>
    public static IReadOnlyList<AccentOption> Options
    {
        get
        {
            lock (Gate)
            {
                var list = new List<AccentOption> { SystemOption };
                if (_unlocked) list.AddRange(_palette);
                return list;
            }
        }
    }

    /// <summary>解锁状态 / 调色板 / 主题选择变化时触发（可能在后台线程）。</summary>
    public static event Action? StateChanged;

    /// <summary>启动时调用：默认锁定（只应用系统强调色）；待许可证服务端校验成功后由 SyncAsync 解锁。</summary>
    public static void InitializeLocked()
    {
        // 主窗口尚未创建时也要记住 UI 线程的 DispatcherQueue（用于把后台校验结果切回 UI 线程写资源）。
        try { _uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread(); } catch { }
        lock (Gate)
        {
            _unlocked = false;
            _palette.Clear();
            _currentKey = "System";
            _licenseHash = "";
            _customAccentHex = "";
            _backgroundDataUrl = "";
            _appearanceBlob = "";
        }
        Apply("System");
    }

    /// <summary>
    /// 启动时（创建主窗口之前）从本地缓存快速恢复主题色：
    /// 需要本地存在有效许可证文件 + 与该许可证绑定的加密主题包缓存；解密成功后立即应用已保存的主题色。
    /// 这样主窗口及导航选中指示条等所有控件在创建时就是主题色（不会残留系统蓝）。
    /// 随后由 MainWindow 后台向服务端刷新许可证状态；失效则立即锁定并整体重建。
    /// </summary>
    public static bool TryUnlockFromLocalCache()
    {
        try
        {
            var hash = (LicenseService.LoadLocal()?.LicenseHash ?? "").Trim().ToLowerInvariant();
            if (System.Text.RegularExpressions.Regex.IsMatch(hash, "^[a-f0-9]{64}$") != true) return false;
            var cached = App.State?.Settings?.ThemeVaultCache ?? "";
            if (cached.Length == 0 || !TryDecryptVault(cached, hash, out var options)) return false;
            TryLoadCachedAppearance(hash);
            string effective;
            lock (Gate)
            {
                _palette.Clear();
                _palette.AddRange(options);
                _unlocked = true;
                _licenseHash = hash;
                effective = NormalizeSaved(DecodeSavedKey());
                _currentKey = effective;
            }
            Apply(effective);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("从本地缓存恢复主题色失败", ex);
            return false;
        }
    }

    /// <summary>从不信任的本地值解码已保存的选项 key（DPAPI 加密），不在当前可用调色板内则回退 System。</summary>
    private static string DecodeSavedKey()
    {
        try
        {
            return SecretProtector.Unprotect(App.State?.Settings?.AccentProtected ?? "");
        }
        catch
        {
            return "";
        }
    }

    private static string NormalizeSaved(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || string.Equals(key, "System", StringComparison.OrdinalIgnoreCase)) return "System";
        if (string.Equals(key, "Custom", StringComparison.OrdinalIgnoreCase)) return _customAccentHex.Length > 0 ? "Custom" : "System";
        lock (Gate)
        {
            var m = _palette.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase));
            return m?.Key ?? "System";
        }
    }

    /// <summary>
    /// 选择主题色（仅解锁后可用）：DPAPI 加密保存选项 key 并立即应用。
    /// 未激活 / 无效选项返回 false 并给出中文提示；调用方负责保存配置。
    /// </summary>
    public static bool TrySelect(string? key, out string error)
    {
        error = "";
        if (!_unlocked)
        {
            error = "主题色仅向已激活用户开放，请先激活数字许可证。";
            return false;
        }
        var k = key?.Trim() ?? "";
        if (string.Equals(k, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            if (_customAccentHex.Length == 0)
            {
                error = "尚未设置自定义强调色，请先使用色盘选择颜色。";
                return false;
            }
            k = "Custom";
        }
        else if (!string.Equals(k, "System", StringComparison.OrdinalIgnoreCase))
        {
            lock (Gate)
            {
                var m = _palette.FirstOrDefault(o => string.Equals(o.Key, k, StringComparison.OrdinalIgnoreCase));
                if (m is null)
                {
                    error = "无效的主题色选项。";
                    return false;
                }
                k = m.Key;
            }
        }
        else
        {
            k = "System";
        }
        var enc = SecretProtector.Protect(k);
        if (enc.Length == 0)
        {
            error = "保存主题色失败，请稍后重试。";
            return false;
        }
        App.State.Settings.AccentProtected = enc;
        Apply(k);
        try { StateChanged?.Invoke(); } catch { }
        return true;
    }

    /// <summary>
    /// 与激活状态同步（由许可证刷新结果驱动）：
    ///  · licenseHash 为服务端校验有效的许可证哈希 → 解密主题包（优先本地密文缓存，否则向服务端申请）→ 解锁并应用已保存主题；
    ///  · null / 空 / 无效 → 锁定：清空调色板、强制系统强调色（设置页「外观」随之置灰）。
    /// 返回是否处于解锁状态。
    /// </summary>
    public static async Task<bool> SyncAsync(string? licenseHash, CancellationToken ct = default)
    {
        licenseHash = (licenseHash ?? "").Trim().ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(licenseHash, "^[a-f0-9]{64}$") != true)
        {
            Lock();
            return false;
        }

        // 1) 本地密文缓存（仅持有同一有效许可证哈希才能解开；离线可用）。
        TryLoadCachedAppearance(licenseHash);
        var cached = App.State?.Settings?.ThemeVaultCache ?? "";
        if (cached.Length > 0 && TryDecryptVault(cached, licenseHash, out var cachedOptions))
        {
            SetUnlocked(cachedOptions, licenseHash);
            await SyncAppearanceFromServerAsync(licenseHash, ct).ConfigureAwait(false);
            return true;
        }

        // 2) 向服务端申请加密主题包（仅有效许可证会拿到密文）。
        var blob = await FetchVaultAsync(licenseHash, ct).ConfigureAwait(false);
        if (blob is not null && TryDecryptVault(blob, licenseHash, out var options))
        {
            try
            {
                var s = App.State?.Settings;
                if (s is not null && !string.Equals(s.ThemeVaultCache, blob, StringComparison.Ordinal))
                {
                    s.ThemeVaultCache = blob;
                    App.State!.Config.Save();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("缓存加密主题包失败", ex);
            }
            SetUnlocked(options, licenseHash);
            await SyncAppearanceFromServerAsync(licenseHash, ct).ConfigureAwait(false);
            return true;
        }

        // 无效许可证 / 无缓存且服务端拒绝 → 锁定。
        Lock();
        return false;
    }

    private static async Task<string?> FetchVaultAsync(string licenseHash, CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["license_hash"] = licenseHash });
            using var request = new HttpRequestMessage(HttpMethod.Post, ThemeApiUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!(root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)) return null;
            if (!root.TryGetProperty("alg", out var algEl) || algEl.GetString() != "AES-256-GCM") return null;
            if (!root.TryGetProperty("blob", out var blobEl) || blobEl.ValueKind != JsonValueKind.String) return null;
            return blobEl.GetString();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("获取加密主题包失败", ex);
            return null;
        }
    }

    /// <summary>用许可证哈希派生密钥（HKDF-SHA256）并 AES-256-GCM 解密服务端主题包；失败返回 false。</summary>
    private static bool TryDecryptVault(string blobBase64, string licenseHash, out List<AccentOption> options)
    {
        options = new List<AccentOption>();
        try
        {
            var blob = Convert.FromBase64String(blobBase64);
            if (blob.Length < 12 + 16 + 2) return false;
            var nonce = blob.AsSpan(0, 12);
            var tag = blob.AsSpan(12, 16);
            var ct = blob.AsSpan(28);
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(licenseHash), 32, VaultSalt, VaultInfoBytes);
            var plain = new byte[ct.Length];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Decrypt(nonce, ct, tag, plain, VaultInfoBytes);
            }
            using var doc = JsonDocument.Parse(plain);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var k = el.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
                var n = el.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var h = el.TryGetProperty("hex", out var hEl) ? hEl.GetString() ?? "" : "";
                if (k.Length is 0 or > 24 || n.Length is 0 or > 24) continue;
                if (System.Text.RegularExpressions.Regex.IsMatch(h, "^#[0-9A-Fa-f]{6}$") != true) continue;
                if (string.Equals(k, "System", StringComparison.OrdinalIgnoreCase)) continue;
                if (!options.Any(o => string.Equals(o.Key, k, StringComparison.OrdinalIgnoreCase)))
                    options.Add(new AccentOption(k, n, h));
            }
            if (options.Count == 0)
            {
                options = new List<AccentOption>();
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("解密主题包失败（许可证无效或缓存损坏）", ex);
            options = new List<AccentOption>();
            return false;
        }
    }

    private static void SetUnlocked(List<AccentOption> options, string licenseHash)
    {
        // 许可证校验/主题包请求可能在后台线程完成；WinUI 资源只能在 UI 线程修改。
        RunOnUi(() =>
        {
            string effective;
            lock (Gate)
            {
                _palette.Clear();
                _palette.AddRange(options);
                _unlocked = true;
                // 解锁必须同时写入已通过在线校验的许可证哈希：
                // 首次设置自定义强调色 / 背景图时还没有外观包缓存，若这里不写入，
                // SetCustomAccentAsync / SetBackgroundAsync 会因 _licenseHash 为空而误报“未激活”。
                _licenseHash = licenseHash;
                effective = NormalizeSaved(DecodeSavedKey());
                _currentKey = effective;
            }
            Apply(effective);
            try { StateChanged?.Invoke(); } catch { }
        });
    }

    /// <summary>锁定：未激活 / 许可证失效时调用 —— 清空调色板并强制恢复系统强调色。</summary>
    public static void Lock()
    {
        RunOnUi(() =>
        {
            bool wasUnlocked;
            lock (Gate)
            {
                wasUnlocked = _unlocked;
                _unlocked = false;
                _palette.Clear();
                _currentKey = "System";
                _licenseHash = "";
                _customAccentHex = "";
                _backgroundDataUrl = "";
                _appearanceBlob = "";
            }
            Apply("System");
            if (wasUnlocked)
            {
                try { StateChanged?.Invoke(); } catch { }
            }
        });
    }

    /// <summary>把主题资源更新切回 UI 线程（后台线程不能访问 Application.Current.Resources）。</summary>
    private static void RunOnUi(Action action)
    {
        var dq = _uiQueue ?? App.Shell?.DispatcherQueue;
        if (dq is not null && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(() =>
            {
                try { action(); }
                catch (Exception ex) { Log.Warn("主题色 UI 更新失败", ex); }
            });
            return;
        }
        action();
    }

    /// <summary>解锁后主题色变更导致系统明暗主题变化时重新应用（保持当前选择）。</summary>
    public static void ReapplyForThemeChange()
    {
        Apply(_unlocked ? NormalizeSaved(DecodeSavedKey()) : "System");
    }

    /// <summary>应用主题色到本进程 WinUI 资源。未解锁时一律强制系统强调色（忽略任何传入的非 System 值）。</summary>
    public static void Apply(string? accentKey)
    {
        var app = Application.Current;
        if (app is null) return;

        Color baseColor;
        if (!_unlocked)
        {
            _currentKey = "System";
            baseColor = GetSystemAccent();
        }
        else
        {
            var key = NormalizeSaved(accentKey);
            _currentKey = key;
            string? hex;
            if (key == "Custom")
            {
                hex = _customAccentHex;
            }
            else
            {
                lock (Gate)
                {
                    hex = key == "System" ? null : _palette.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase))?.Hex;
                }
            }
            baseColor = hex is not null ? ParseHex(hex) : GetSystemAccent();
        }

        var light = IsLightTheme();
        var p = MakePalette(baseColor);

        // 写入一套强调色资源。注意：AccentButtonStyle 等 WinUI 控件的背景在 Light/Dark 主题子树里
        // 会从 ThemeDictionaries 取 AccentFillColorDefaultBrush，只写 App 顶层资源会导致按钮仍为系统蓝。
        void Populate(ResourceDictionary rd, bool isLight)
        {
            void SetColor(string name, Color c) => rd[name] = c;
            void SetBrush(string name, Color c) => rd[name] = new SolidColorBrush(c);

            // ---- 基础强调色 ----
            SetColor("SystemAccentColor", baseColor);
            SetColor("SystemAccentColorLight1", p.Light1);
            SetColor("SystemAccentColorLight2", p.Light2);
            SetColor("SystemAccentColorLight3", p.Light3);
            SetColor("SystemAccentColorDark1", p.Dark1);
            SetColor("SystemAccentColorDark2", p.Dark2);
            SetColor("SystemAccentColorDark3", p.Dark3);

            // ---- 强调填充（AccentButtonStyle / ToggleSwitch / 选中态） ----
            var fillDefault = isLight ? p.Dark1 : p.Light2;
            var fillHover = isLight ? Mix(p.Dark1, Colors.White, 0.12) : Mix(p.Light2, Colors.White, 0.12);
            var fillPressed = isLight ? p.Dark2 : p.Light1;
            var fillDisabled = isLight ? ColorHelper.FromArgb(255, 0xC5, 0xC5, 0xC5) : ColorHelper.FromArgb(255, 0x5A, 0x5A, 0x5A);
            SetBrush("AccentFillColorDefaultBrush", fillDefault);
            SetBrush("AccentFillColorSecondaryBrush", fillHover);
            SetBrush("AccentFillColorTertiaryBrush", fillPressed);
            SetBrush("AccentFillColorDisabledBrush", fillDisabled);
            // WinUI 的 AccentButtonStyle / 链接等通过 StaticResource 别名引用原始蓝色画刷实例，必须一并覆盖这些别名键。
            SetBrush("AccentButtonBackground", fillDefault);
            SetBrush("AccentButtonBackgroundPointerOver", fillHover);
            SetBrush("AccentButtonBackgroundPressed", fillPressed);
            SetBrush("AccentButtonBackgroundDisabled", fillDisabled);
            SetBrush("SystemControlBackgroundAccentBrush", fillDefault);
            SetBrush("SystemControlForegroundAccentBrush", fillDefault);
            SetBrush("SystemControlHighlightAccentBrush", fillDefault);
            SetBrush("SystemControlHighlightAltAccentBrush", fillDefault);
            SetBrush("ToggleSwitchFillOn", fillDefault);
            SetBrush("ToggleSwitchFillOnPointerOver", fillHover);
            SetBrush("ToggleSwitchFillOnPressed", fillPressed);
            SetBrush("ToggleSwitchFillOnDisabled", fillDisabled);
            SetBrush("ToggleSwitchStrokeOn", fillDefault);
            SetBrush("ToggleSwitchStrokeOnPointerOver", fillHover);
            SetBrush("ToggleSwitchStrokeOnPressed", fillPressed);
            SetBrush("ToggleSwitchStrokeOnDisabled", fillDisabled);

            // ---- 强调文字 ----
            var textPrimary = isLight ? p.Dark1 : p.Light2;
            var textSecondary = isLight ? p.Dark2 : p.Light1;
            var textTertiary = isLight ? p.Dark3 : p.Light2;
            var textDisabled = isLight ? ColorHelper.FromArgb(255, 0xA0, 0xA0, 0xA0) : ColorHelper.FromArgb(255, 0x7A, 0x7A, 0x7A);
            SetBrush("AccentTextFillColorPrimaryBrush", textPrimary);
            SetBrush("AccentTextFillColorSecondaryBrush", textSecondary);
            SetBrush("AccentTextFillColorTertiaryBrush", textTertiary);
            SetBrush("AccentTextFillColorDisabledBrush", textDisabled);
            SetBrush("HyperlinkButtonForeground", textPrimary);
            SetBrush("HyperlinkButtonForegroundPointerOver", textSecondary);
            SetBrush("HyperlinkButtonForegroundPressed", textTertiary);
            SetBrush("HyperlinkButtonForegroundDisabled", textDisabled);
            SetBrush("HyperlinkForeground", textPrimary);
            SetBrush("HyperlinkForegroundPointerOver", textSecondary);
            SetBrush("HyperlinkForegroundPressed", textTertiary);
            SetBrush("ComboBoxItemPillFillBrush", fillDefault);

            // ---- 列表 / 导航选中高亮、进度条、焦点等 ----
            SetBrush("SystemControlHighlightListAccentLowBrush", WithAlpha(fillDefault, 0x40));
            SetBrush("SystemControlHighlightListAccentMediumBrush", WithAlpha(fillDefault, 0x80));
            SetBrush("SystemControlHighlightListAccentHighBrush", WithAlpha(fillDefault, 0xCC));
            SetBrush("SystemControlHighlightListLowBrush", WithAlpha(fillDefault, 0x30));
            SetBrush("SystemControlHighlightListMediumBrush", WithAlpha(fillDefault, 0x60));
            SetBrush("SystemControlHighlightListHighBrush", WithAlpha(fillDefault, 0xA0));
            SetBrush("ProgressBarForeground", fillDefault);
            SetBrush("ProgressBarIndicator", fillDefault);
            SetBrush("FocusVisualPrimaryBrush", fillDefault);
            // WinUI 导航栏选中指示条 / 选中项背景（不同版本使用以下资源名）
            SetBrush("NavigationViewSelectionIndicatorForeground", fillDefault);
            SetBrush("NavigationViewSelectionIndicatorForegroundPointerOver", fillDefault);
            SetBrush("NavigationViewSelectionIndicatorForegroundPressed", fillDefault);
            SetBrush("NavigationViewSelectionIndicatorForegroundSelected", fillDefault);
            SetBrush("NavigationViewItemBackgroundSelected", WithAlpha(fillDefault, 0x22));
            SetBrush("NavigationViewItemBackgroundSelectedPointerOver", WithAlpha(fillDefault, 0x30));
            SetBrush("NavigationViewItemBackgroundSelectedPressed", WithAlpha(fillDefault, 0x38));
            SetBrush("NavigationViewItemForegroundSelected", textPrimary);
            SetBrush("NavigationViewItemForegroundSelectedPointerOver", textPrimary);
            SetBrush("NavigationViewItemForegroundSelectedPressed", textPrimary);
            SetBrush("ListViewItemSelectionIndicatorBrush", fillDefault);
            SetBrush("ListViewItemSelectionIndicatorPointerOverBrush", fillHover);
            SetBrush("ListViewItemSelectionIndicatorPressedBrush", fillPressed);
            SetBrush("SystemControlHighlightListAccentLowBrush", WithAlpha(fillDefault, 0x40));
            SetBrush("SystemControlHighlightListAccentMediumBrush", WithAlpha(fillDefault, 0x80));
            SetBrush("SystemControlHighlightListAccentHighBrush", WithAlpha(fillDefault, 0xCC));
            SetBrush("ProgressBarForeground", fillDefault);
            SetBrush("ProgressBarIndicator", fillDefault);
        }

        Populate(app.Resources, light);
        try
        {
            var dicts = app.Resources.ThemeDictionaries;
            void EnsureTheme(string themeKey, bool isLight)
            {
                ResourceDictionary rd;
                if (dicts.TryGetValue(themeKey, out var existing) && existing is ResourceDictionary er)
                {
                    rd = er;
                }
                else
                {
                    rd = new ResourceDictionary();
                    dicts[themeKey] = rd;
                }
                Populate(rd, isLight);
            }
            EnsureTheme("Default", light);
            EnsureTheme("Light", true);
            EnsureTheme("Dark", false);
        }
        catch (Exception ex)
        {
            Log.Warn("写入主题字典失败", ex);
        }
        ApplyBackgroundToShell();
    }

    // ======================================================================
    // 自定义外观加密包（色盘强调色 + 背景图）：与内置调色板同样走 AES-256-GCM + HKDF(license_hash)
    //  · 明文只存在于内存中的加密包解包结果；磁盘缓存 / 服务端 appearance_vault 只存密文。
    //  · 服务端只对有效许可证下发/接收密文；失效 → Lock() 清除并恢复默认。
    // ======================================================================

    private static void ApplyCurrentOnUi()
    {
        RunOnUi(() =>
        {
            var key = NormalizeSaved(DecodeSavedKey());
            _currentKey = key;
            Apply(key);
            try { StateChanged?.Invoke(); } catch { }
        });
    }

    private static bool TryLoadCachedAppearance(string hash)
    {
        try
        {
            var cached = App.State?.Settings?.AppearanceVaultCache ?? "";
            if (cached.Length == 0 || !TryDecryptAppearance(cached, hash, out var accent, out var bg))
            {
                _customAccentHex = "";
                _backgroundDataUrl = "";
                _appearanceBlob = "";
                return false;
            }
            _licenseHash = hash;
            _customAccentHex = accent;
            _backgroundDataUrl = bg;
            _appearanceBlob = cached;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("读取本地加密外观缓存失败", ex);
            return false;
        }
    }

    private static async Task SyncAppearanceFromServerAsync(string hash, CancellationToken ct)
    {
        try
        {
            var server = await FetchAppearanceAsync(hash, ct).ConfigureAwait(false);
            if (server is null) return; // 网络/服务异常：保留本地加密缓存（仍是上次已知外观）
            if (server.Length == 0)
            {
                if (_appearanceBlob.Length == 0 && _customAccentHex.Length == 0 && _backgroundDataUrl.Length == 0) return;
                _customAccentHex = "";
                _backgroundDataUrl = "";
                _appearanceBlob = "";
                try { App.State!.Settings.AppearanceVaultCache = ""; App.State.Config.Save(); } catch { }
                ApplyCurrentOnUi();
                return;
            }
            if (string.Equals(server, _appearanceBlob, StringComparison.Ordinal)) return;
            if (!TryDecryptAppearance(server, hash, out var accent, out var bg)) return;
            _licenseHash = hash;
            _customAccentHex = accent;
            _backgroundDataUrl = bg;
            _appearanceBlob = server;
            try { App.State!.Settings.AppearanceVaultCache = server; App.State.Config.Save(); } catch { }
            ApplyCurrentOnUi();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("同步服务端加密外观包失败", ex);
        }
    }

    private static async Task<string?> FetchAppearanceAsync(string hash, CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["action"] = "get", ["license_hash"] = hash });
            using var request = new HttpRequestMessage(HttpMethod.Post, AppearanceApiUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!(root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)) return null;
            return root.TryGetProperty("blob", out var blobEl) && blobEl.ValueKind == JsonValueKind.String
                ? blobEl.GetString() ?? ""
                : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("获取加密外观包失败", ex);
            return null;
        }
    }

    private static string EncryptAppearance(string plainJson, string licenseHash)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(licenseHash), 32, AppearanceSalt, AppearanceInfoBytes);
        var plain = Encoding.UTF8.GetBytes(plainJson);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var ct = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plain, ct, tag, AppearanceInfoBytes);
        }
        var blob = new byte[12 + 16 + ct.Length];
        Buffer.BlockCopy(nonce, 0, blob, 0, 12);
        Buffer.BlockCopy(tag, 0, blob, 12, 16);
        Buffer.BlockCopy(ct, 0, blob, 28, ct.Length);
        return Convert.ToBase64String(blob);
    }

    private static bool TryDecryptAppearance(string blobBase64, string licenseHash, out string accentHex, out string backgroundDataUrl)
    {
        accentHex = "";
        backgroundDataUrl = "";
        try
        {
            var blob = Convert.FromBase64String(blobBase64);
            if (blob.Length < 12 + 16 + 2) return false;
            var nonce = blob.AsSpan(0, 12);
            var tag = blob.AsSpan(12, 16);
            var ct = blob.AsSpan(28);
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(licenseHash), 32, AppearanceSalt, AppearanceInfoBytes);
            var plain = new byte[ct.Length];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Decrypt(nonce, ct, tag, plain, AppearanceInfoBytes);
            }
            using var doc = JsonDocument.Parse(plain);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt32() != 1) return false;
            var a = root.TryGetProperty("accent", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() ?? "" : "";
            var b = root.TryGetProperty("background", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() ?? "" : "";
            if (a.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(a, "^#[0-9A-Fa-f]{6}$") != true) return false;
            if (b.Length > 0 && (!b.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || b.Length > 3200000)) return false;
            accentHex = a.Length > 0 ? a.ToUpperInvariant() : "";
            backgroundDataUrl = b;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("解密自定义外观包失败（许可证无效或缓存损坏）", ex);
            accentHex = "";
            backgroundDataUrl = "";
            return false;
        }
    }

    private static async Task<string?> UploadAppearanceAsync(string hash, string accentHex, string backgroundDataUrl, CancellationToken ct)
    {
        try
        {
            var plainJson = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["v"] = 1,
                ["accent"] = accentHex ?? "",
                ["background"] = backgroundDataUrl ?? ""
            });
            var blob = EncryptAppearance(plainJson, hash);
            if (blob.Length == 0 || blob.Length > 4800000) return null;
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["action"] = "save",
                ["license_hash"] = hash,
                ["blob"] = blob
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, AppearanceApiUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True ? blob : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("上传加密外观包失败", ex);
            return null;
        }
    }

    /// <summary>设置自定义强调色（色盘，任意 #RRGGBB）：加密打包上传，仅有效许可证可用。</summary>
    public static async Task<(bool Ok, string Error)> SetCustomAccentAsync(string hex, CancellationToken ct = default)
    {
        hex = (hex ?? "").Trim().ToUpperInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(hex, "^#[0-9A-F]{6}$") != true)
            return (false, "颜色格式无效（应为 #RRGGBB）。");
        if (!_unlocked || _licenseHash.Length == 0)
            return (false, "自定义外观仅向已激活用户开放，请先激活数字许可证。");
        var prev = _customAccentHex;
        _customAccentHex = hex;
        var blob = await UploadAppearanceAsync(_licenseHash, hex, _backgroundDataUrl, ct).ConfigureAwait(false);
        if (blob is null)
        {
            _customAccentHex = prev;
            return (false, "保存自定义外观失败，请检查网络后重试。");
        }
        _appearanceBlob = blob;
        var enc = SecretProtector.Protect("Custom");
        if (enc.Length == 0)
        {
            _customAccentHex = prev;
            return (false, "保存主题色失败，请稍后重试。");
        }
        try
        {
            App.State!.Settings.AccentProtected = enc;
            App.State.Settings.AppearanceVaultCache = blob;
            App.State.Config.Save();
        }
        catch (Exception ex)
        {
            Log.Warn("保存自定义外观配置失败", ex);
        }
        RunOnUi(() =>
        {
            _currentKey = "Custom";
            Apply("Custom");
            try { StateChanged?.Invoke(); } catch { }
        });
        return (true, "");
    }

    /// <summary>设置 / 移除自定义背景图（dataURL，jpg/png/webp）：加密打包上传，仅有效许可证可用。</summary>
    public static async Task<(bool Ok, string Error)> SetBackgroundAsync(string? dataUrl, CancellationToken ct = default)
    {
        if (!_unlocked || _licenseHash.Length == 0)
            return (false, "自定义外观仅向已激活用户开放，请先激活数字许可证。");
        var bg = (dataUrl ?? "").Trim();
        if (bg.Length > 0 && (!bg.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || bg.Length > 3200000))
            return (false, "背景图片数据无效或过大（请压缩到 1.5MB 以内）。");
        var prev = _backgroundDataUrl;
        var prevBlob = _appearanceBlob;
        var blob = await UploadAppearanceAsync(_licenseHash, _customAccentHex, bg, ct).ConfigureAwait(false);
        if (blob is null)
            return (false, "保存背景失败，请检查网络后重试。");
        _backgroundDataUrl = bg;
        _appearanceBlob = blob;
        try
        {
            App.State!.Settings.AppearanceVaultCache = blob;
            App.State.Config.Save();
        }
        catch (Exception ex)
        {
            Log.Warn("保存背景配置失败", ex);
            _backgroundDataUrl = prev;
            _appearanceBlob = prevBlob;
            return (false, "保存背景配置失败，请稍后重试。");
        }
        ApplyCurrentOnUi();
        return (true, "");
    }

    private static void ApplyBackgroundToShell()
    {
        try
        {
            App.Shell?.SetAppearanceBackground(_unlocked ? _backgroundDataUrl : null);
        }
        catch (Exception ex)
        {
            Log.Warn("应用自定义背景失败", ex);
        }
    }

    private static bool IsLightTheme()
    {
        try
        {
            if (App.Shell is not null) return App.Shell.IsLightTheme;
            return Application.Current!.RequestedTheme == ApplicationTheme.Light;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>只读取 Windows 当前强调色（不修改系统设置）。</summary>
    private static Color GetSystemAccent()
    {
        try
        {
            var ui = new UISettings();
            return ui.GetColorValue(UIColorType.Accent);
        }
        catch
        {
            return ColorHelper.FromArgb(255, 0x2F, 0x7D, 0xE1);
        }
    }

    private static Color ParseHex(string hex)
    {
        var s = (hex ?? "").Trim().TrimStart('#');
        if (s.Length == 8) s = s[2..];
        if (s.Length != 6) return ColorHelper.FromArgb(255, 0x2F, 0x7D, 0xE1);
        try
        {
            return ColorHelper.FromArgb(255,
                Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16));
        }
        catch
        {
            return ColorHelper.FromArgb(255, 0x2F, 0x7D, 0xE1);
        }
    }

    private static Color Mix(Color a, Color b, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return ColorHelper.FromArgb(255,
            (byte)Math.Round(a.R + (b.R - a.R) * amount),
            (byte)Math.Round(a.G + (b.G - a.G) * amount),
            (byte)Math.Round(a.B + (b.B - a.B) * amount));
    }

    private static Color WithAlpha(Color c, byte alpha) => ColorHelper.FromArgb(alpha, c.R, c.G, c.B);

    private readonly record struct Palette(Color Light1, Color Light2, Color Light3, Color Dark1, Color Dark2, Color Dark3);

    private static Palette MakePalette(Color b) => new(
        Mix(b, Colors.White, 0.20), Mix(b, Colors.White, 0.38), Mix(b, Colors.White, 0.56),
        Mix(b, Colors.Black, 0.16), Mix(b, Colors.Black, 0.30), Mix(b, Colors.Black, 0.46));
}
