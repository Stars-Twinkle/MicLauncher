using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicLauncher.Models;

namespace MicLauncher.Services;

/// <summary>本机激活状态（由本地 license.json 与服务端校验共同得出）。</summary>
public enum LicenseStatus
{
    NotActivated,
    Activated,
    Bound
}

/// <summary>
/// 本机明文保存的许可证信息（data/license.json，与 config.json 同级）。
/// 注意：文件为明文，仅用于本机展示 / 重新激活 / 关联账户；有效性以服务端为准。
/// 不要提交到仓库或打进安装包（data/ 已在 .gitignore）。
/// </summary>
public sealed class LocalLicense
{
    [JsonPropertyName("license_hash")] public string LicenseHash { get; set; } = "";
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    /// <summary>许可证类型：developer | owner | sponsor | tester | special（旧本地文件可能缺省，联网校验后回写）。</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("activated_at")] public string ActivatedAt { get; set; } = "";
    /// <summary>code = 本机输入激活码激活；account = 登录账户后由账户关联带入。</summary>
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("bound")] public bool Bound { get; set; }
    [JsonPropertyName("bound_at")] public string BoundAt { get; set; } = "";
    [JsonPropertyName("account_email")] public string AccountEmail { get; set; } = "";
}

public sealed record ActivateOutcome(
    bool Ok,
    string LicenseHash,
    string Status,
    bool Already,
    string Error,
    string Message,
    string Kind = "");

public sealed record VerifyOutcome(
    bool Ok,
    bool Valid,
    string Status,
    bool Bound,
    string LicenseHash,
    string Reason,
    string Error,
    string Message,
    string Kind = "");

/// <summary>一次刷新激活状态的结果。</summary>
public sealed record LicenseRefreshResult(
    LicenseStatus Status,
    LocalLicense? Local,
    bool WasInvalid,
    string? Notice);

/// <summary>
/// 激活码 / 数字许可证（客户端侧）。
///  - 激活：直连 api.miclauncher.cn（X-ML-Key + 激活码 + 设备 ID），一码只能成功激活一次；
///  - 校验：本地 license_hash → api verify；
///  - 关联账户：经由 MiclauncherAuthService 调 auth（Cookie + X-ML-Key）；
///  - 已关联后其他设备登录同账户：auth info 取账户哈希 → api verify → 自动带着。
/// </summary>
public static class LicenseService
{
    public const string ApiBaseUrl = "https://api.miclauncher.cn";
    private const string ActivateUrl = ApiBaseUrl + "/api/license/activate.php";
    private const string VerifyUrl = ApiBaseUrl + "/api/license/verify.php";

    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>本机许可证文件：用户数据目录下的 license.json（明文）。</summary>
    public static string LicenseFile => Path.Combine(ConfigService.RootDirectory, "license.json");

    /// <summary>规范化激活码：大写、去掉空格/横线等非字母数字；不足或超过 25 位返回空串。</summary>
    public static string NormalizeCode(string? raw)
    {
        var compact = CompactCode(raw);
        return compact.Length == 25 ? FormatCompact(compact) : "";
    }

    /// <summary>只保留大写字母与数字（去掉横线、空格等）。</summary>
    public static string CompactCode(string? raw)
    {
        var s = (raw ?? "").ToUpperInvariant();
        var sb = new StringBuilder(25);
        foreach (var c in s)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>把连续的字母数字按 5 位一组格式化为 XXXXX-XXXXX-XXXXX-XXXXX-XXXXX。</summary>
    public static string FormatCompact(string compact)
    {
        if (string.IsNullOrEmpty(compact)) return "";
        var parts = new List<string>();
        for (var i = 0; i < compact.Length; i += 5)
        {
            parts.Add(compact.Substring(i, Math.Min(5, compact.Length - i)));
        }
        return string.Join("-", parts);
    }

    /// <summary>规范化许可证 hash：仅接受 64 位小写十六进制；不合法返回空串。</summary>
    public static string NormalizeLicenseHash(string? hash)
    {
        var h = (hash ?? "").Trim().ToLowerInvariant();
        if (h.Length != 64) return "";
        foreach (var c in h)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return "";
        }
        return h;
    }

    public static LocalLicense? LoadLocal()
    {
        try
        {
            if (!File.Exists(LicenseFile)) return null;
            var json = File.ReadAllText(LicenseFile);
            var l = JsonSerializer.Deserialize<LocalLicense>(json, FileJson);
            return l is null || string.IsNullOrWhiteSpace(l.LicenseHash) ? null : l;
        }
        catch (Exception ex)
        {
            Log.Warn("读取本地许可证失败", ex);
            return null;
        }
    }

    public static void SaveLocal(LocalLicense license)
    {
        Directory.CreateDirectory(ConfigService.RootDirectory);
        File.WriteAllText(LicenseFile, JsonSerializer.Serialize(license, FileJson), new UTF8Encoding(false));
    }

    public static void DeleteLocal()
    {
        try
        {
            if (File.Exists(LicenseFile)) File.Delete(LicenseFile);
        }
        catch (Exception ex)
        {
            Log.Warn("删除本地许可证失败", ex);
        }
    }

    /// <summary>读取（或生成并保存）本机安装实例 ID，供一码一机激活使用。</summary>
    public static string EnsureDeviceId(AppState state)
    {
        var id = state.Settings.LicenseDeviceId;
        if (string.IsNullOrWhiteSpace(id))
        {
            id = Guid.NewGuid().ToString("N");
            state.Settings.LicenseDeviceId = id;
            state.Config.Save();
        }
        return id;
    }

    // ------------------------------------------------------------------ kind helpers

    /// <summary>规范化许可证类型；只接受 developer | owner | sponsor | tester | special，其余返回空串。</summary>
    public static string NormalizeKind(string? kind)
    {
        var k = (kind ?? "").Trim().ToLowerInvariant();
        return k is "developer" or "owner" or "sponsor" or "tester" or "special" ? k : "";
    }

    public static string KindLabel(string? kind) => NormalizeKind(kind) switch
    {
        "developer" => "开发者",
        "owner" => "服主",
        "tester" => "测试人员",
        "sponsor" => "赞助者",
        "special" => "特别鸣谢",
        _ => ""
    };

    /// <summary>钩子素材（SVG：Assets/Hooks/hook-{kind}.svg，SvgImageSource 直接加载）；无效类型返回空串。</summary>
    public static string KindHookUri(string? kind)
    {
        var k = NormalizeKind(kind);
        return k.Length == 0 ? "" : "ms-appx:///Assets/Hooks/hook-" + k + ".svg";
    }

    // ------------------------------------------------------------------ api calls

    /// <summary>激活：POST api /api/license/activate.php。</summary>
    /// <param name="replacesHash">更改激活码时传入当前本地许可证的 license_hash（旧码）；首次激活传 null。
    /// 仅当它是合法的 64 位十六进制 hash 时才随请求发送（服务端据此把旧码置为 replaced）。</param>
    public static async Task<ActivateOutcome> ActivateAsync(string code, string deviceId, string? replacesHash = null,
        string? micookie = null, CancellationToken ct = default)
    {
        var normalized = NormalizeCode(code);
        if (normalized.Length == 0)
            return new ActivateOutcome(false, "", "", false, "bad_request", "激活码格式不正确：应为 25 位大写字母与数字（XXXXX-XXXXX-XXXXX-XXXXX-XXXXX）。");
        try
        {
            var fields = new Dictionary<string, object?>
            {
                ["code"] = normalized,
                ["device_id"] = deviceId
            };
            // 更改激活码：把旧许可证 hash 交给服务端——本机已激活未关联且同设备的旧码会被置为 replaced（永久失效）。
            // 首次激活不传 replaces；旧 hash 不合法时不发送（已关联场景由 auth attach 新码时迁移并替换旧码）。
            var replace = NormalizeLicenseHash(replacesHash);
            if (replace.Length > 0) fields["replaces"] = replace;
            var payload = JsonSerializer.Serialize(fields);
            using var request = new HttpRequestMessage(HttpMethod.Post, ActivateUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            // 服主（owner）激活码：携带当前登录账号的 MICCOOKIE；未登录时服务端返回 account_required 且不消耗激活码。
            if (!string.IsNullOrWhiteSpace(micookie))
                request.Headers.TryAddWithoutValidation("X-ML-MICCOOKIE", micookie.Trim());
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseActivate(body, response.IsSuccessStatusCode, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("激活请求失败（网络）", ex);
            return new ActivateOutcome(false, "", "", false, "network", "无法连接到激活服务器，请检查网络后重试。");
        }
    }

    private static ActivateOutcome ParseActivate(string body, bool httpOk, int status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var hash = root.TryGetProperty("license_hash", out var hEl) && hEl.ValueKind == JsonValueKind.String ? hEl.GetString() ?? "" : "";
            var st = root.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
            var already = root.TryGetProperty("already", out var aEl) && aEl.ValueKind == JsonValueKind.True;
            var error = root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() ?? "" : "";
            var message = root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
            var kind = root.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() ?? "" : "";
            if (httpOk && ok && hash.Length > 0)
                return new ActivateOutcome(true, hash, st.Length > 0 ? st : "activated", already, "", message, NormalizeKind(kind));
            if (string.IsNullOrWhiteSpace(message))
                message = error switch
                {
                    "invalid_code" => "激活码无效，请检查后重试。",
                    "revoked" => "该激活码已被撤销，无法激活。",
                    "replaced" => "该激活码已被使用过，无法再次使用。",
                    "used_other_device" => "该激活码已在其他设备上激活，无法在本机使用。请登录已关联该许可证的 MicLauncher 账户。",
                    "bound_other_account" => "该激活码已关联其他 MicLauncher 账户，无法使用。",
                    "account_required" => "该激活码为服主身份：请先登录 MicLauncher 账户（没有账号请先注册/用 Microsoft 创建）后再激活；激活码未被消耗。",
                    "bad_request" => "激活请求参数有误，请稍后重试。",
                    _ => $"激活失败（HTTP {status}），请稍后重试。"
                };
            return new ActivateOutcome(false, "", "", false, error.Length > 0 ? error : "activate_failed", message);
        }
        catch (JsonException)
        {
            return new ActivateOutcome(false, "", "", false, "bad_response", $"激活服务器返回异常（HTTP {status}），请稍后重试。");
        }
    }

    /// <summary>校验许可证是否有效：POST api /api/license/verify.php（api 存状态，为权威）。</summary>
    public static async Task<VerifyOutcome> VerifyAsync(string licenseHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(licenseHash))
            return new VerifyOutcome(true, false, "", false, "", "not_found", "", "许可证无效。");
        try
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["license_hash"] = licenseHash.Trim()
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, VerifyUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-ML-Key", MiclauncherAuthService.ApiKey);
            using var response = await HttpService.Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseVerify(body, response.IsSuccessStatusCode, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn("校验许可证失败（网络）", ex);
            return new VerifyOutcome(false, false, "", false, "", "network", "network", "无法连接激活服务器，请稍后重试。");
        }
    }

    private static VerifyOutcome ParseVerify(string body, bool httpOk, int status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var valid = root.TryGetProperty("valid", out var vEl) && vEl.ValueKind == JsonValueKind.True;
            var st = root.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
            var bound = root.TryGetProperty("bound", out var bEl) && bEl.ValueKind == JsonValueKind.True;
            var hash = root.TryGetProperty("license_hash", out var hEl) && hEl.ValueKind == JsonValueKind.String ? hEl.GetString() ?? "" : "";
            var reason = root.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() ?? "" : "";
            var revoked = root.TryGetProperty("revoked", out var rvEl) && rvEl.ValueKind == JsonValueKind.True;
            if (revoked) { valid = false; if (reason.Length == 0) reason = "revoked"; }
            var error = root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() ?? "" : "";
            var message = root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
            var kind = root.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() ?? "" : "";
            if (httpOk && ok)
                return new VerifyOutcome(true, valid, st, bound, hash.Length > 0 ? hash : "", reason, "", message, NormalizeKind(kind));
            return new VerifyOutcome(false, false, "", false, "", error, error, string.IsNullOrWhiteSpace(message) ? $"校验许可证失败（HTTP {status}）。" : message);
        }
        catch (JsonException)
        {
            return new VerifyOutcome(false, false, "", false, "", "bad_response", "bad_response", $"校验许可证返回异常（HTTP {status}）。");
        }
    }

    // ------------------------------------------------------------------ state refresh / helpers

    /// <summary>
    /// 刷新激活状态（供激活页 / 更新资格校验使用）：
    ///  1. 本地有 license_hash → api verify；有效按本地状态显示（Bound / Activated）；明确无效（撤销等）→ 清本地并按未激活处理；
    ///     网络异常 → 保留本地记录并提示"上次已知状态"。
    ///  2. 本地无有效许可证 → 若已登录 → auth info 取账户关联的哈希 → api verify → 有效则写入本地（source=account，自动带着）。
    ///  3. 否则未激活。
    /// </summary>
    public static async Task<LicenseRefreshResult> RefreshAsync(AppState state, CancellationToken ct = default)
    {
        var local = LoadLocal();
        var wasInvalid = false;
        string? notice = null;

        if (local is not null)
        {
            var v = await VerifyAsync(local.LicenseHash, ct).ConfigureAwait(false);
            if (v.Ok && v.Valid)
            {
                // api 为权威：同步绑定状态与许可证类型（旧本地文件缺 kind 时以 verify 为准并回写）
                var dirty = false;
                if (local.Bound != v.Bound)
                {
                    local.Bound = v.Bound;
                    if (!v.Bound) { local.BoundAt = ""; local.AccountEmail = ""; }
                    dirty = true;
                }
                var verifiedKind = NormalizeKind(v.Kind);
                if (verifiedKind.Length > 0 && !string.Equals(local.Kind, verifiedKind, StringComparison.Ordinal))
                {
                    local.Kind = verifiedKind;
                    dirty = true;
                }
                if (dirty) { try { SaveLocal(local); } catch { } }
                return new LicenseRefreshResult(v.Bound ? LicenseStatus.Bound : LicenseStatus.Activated, local, false, null);
            }
            if (v.Ok && !v.Valid)
            {
                wasInvalid = true;
                DeleteLocal();
                local = null;
                notice = v.Reason switch
                {
                    "revoked" => "原激活码已被撤销，已按未激活处理。",
                    "replaced" => "原激活码已变为「已替换」，已按未激活处理。",
                    "bound_other" => "原许可证已关联到其他账户，已按未激活处理。",
                    _ => "原激活码已失效（可能已被更换或解绑），已按未激活处理。"
                };
            }
            else
            {
                // 网络/服务端异常：保留本地状态（上次已知），给提示；不清除明文文件
                notice = "暂时无法连接激活服务器，当前显示的是上次已知的激活状态；联网后会自动重新校验。";
                return new LicenseRefreshResult(local.Bound ? LicenseStatus.Bound : LicenseStatus.Activated, local, false, notice);
            }
        }

        // 本地无有效许可证：若已登录，尝试使用账户关联的数字许可证（其他设备自动带着）
        if (state.MlAuth.IsSignedIn)
        {
            var info = await state.MlAuth.GetLicenseInfoAsync(ct).ConfigureAwait(false);
            if (info.Ok && !string.IsNullOrWhiteSpace(info.LicenseHash))
            {
                var v = await VerifyAsync(info.LicenseHash, ct).ConfigureAwait(false);
                if (v.Ok && v.Valid)
                {
                    var adopted = new LocalLicense
                    {
                        LicenseHash = info.LicenseHash.Trim(),
                        Code = "",
                        Kind = NormalizeKind(v.Kind),
                        DeviceId = EnsureDeviceId(state),
                        ActivatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Source = "account",
                        Bound = true,
                        BoundAt = info.BoundAt,
                        AccountEmail = state.MlAuth.Email
                    };
                    try { SaveLocal(adopted); } catch (Exception ex) { Log.Warn("缓存账户许可证失败", ex); }
                    return new LicenseRefreshResult(LicenseStatus.Bound, adopted, wasInvalid, notice);
                }
            }
        }

        return new LicenseRefreshResult(LicenseStatus.NotActivated, null, wasInvalid, notice);
    }

    /// <summary>
    /// Priority Beta 更新资格校验：优先用本地凭据（license_hash）对 api；
    /// 本地缺失/无效时，若已登录 → auth 取账户哈希 → api 校验；有效则缓存到本地。返回有效哈希或 null。
    /// </summary>
    public static async Task<string?> ResolvePriorityLicenseAsync(AppState state, CancellationToken ct = default)
    {
        var local = LoadLocal();
        if (local is not null && !string.IsNullOrWhiteSpace(local.LicenseHash))
        {
            var v = await VerifyAsync(local.LicenseHash, ct).ConfigureAwait(false);
            if (v.Ok && v.Valid)
            {
                var verifiedKind = NormalizeKind(v.Kind);
                if (verifiedKind.Length > 0 && !string.Equals(local.Kind, verifiedKind, StringComparison.Ordinal))
                {
                    local.Kind = verifiedKind;
                    try { SaveLocal(local); } catch { }
                }
                return local.LicenseHash;
            }
        }

        if (state.MlAuth.IsSignedIn)
        {
            var info = await state.MlAuth.GetLicenseInfoAsync(ct).ConfigureAwait(false);
            if (info.Ok && !string.IsNullOrWhiteSpace(info.LicenseHash))
            {
                var v = await VerifyAsync(info.LicenseHash, ct).ConfigureAwait(false);
                if (v.Ok && v.Valid)
                {
                    try
                    {
                        SaveLocal(new LocalLicense
                        {
                            LicenseHash = info.LicenseHash.Trim(),
                            Code = "",
                            Kind = NormalizeKind(v.Kind),
                            DeviceId = EnsureDeviceId(state),
                            ActivatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                            Source = "account",
                            Bound = true,
                            BoundAt = info.BoundAt,
                            AccountEmail = state.MlAuth.Email
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("缓存账户许可证失败", ex);
                    }
                    return info.LicenseHash.Trim();
                }
            }
        }
        return null;
    }

    /// <summary>把本机许可证关联到当前登录账户（调 auth attach）；成功后更新本地 bound 状态。</summary>
    public static async Task<(bool Ok, string Error)> AttachLocalToAccountAsync(AppState state, CancellationToken ct = default)
    {
        var local = LoadLocal();
        if (local is null || string.IsNullOrWhiteSpace(local.LicenseHash))
            return (false, "本机尚未激活，请先输入激活码。");
        if (!state.MlAuth.IsSignedIn)
            return (false, "请先登录 MicLauncher 账户。");
        var r = await state.MlAuth.AttachLicenseAsync(local.LicenseHash, ct).ConfigureAwait(false);
        if (!r.Ok) return (false, string.IsNullOrWhiteSpace(r.Error) ? "关联账户失败，请稍后重试。" : r.Error);
        local.Bound = true;
        local.BoundAt = string.IsNullOrWhiteSpace(r.BoundAt) ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") : r.BoundAt;
        local.AccountEmail = state.MlAuth.Email;
        if (!string.IsNullOrWhiteSpace(r.LicenseHash)) local.LicenseHash = r.LicenseHash;
        SaveLocal(local);
        return (true, "");
    }
}
