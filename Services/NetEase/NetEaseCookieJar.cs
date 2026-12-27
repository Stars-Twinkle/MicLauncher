using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>
/// 网易云接口专用的线程安全 Cookie 容器。Cookie 名区分大小写；空值或 "deleted" 视为删除该 Cookie。
/// 除登录票据外，容器也保存设备指纹（deviceId、os、appver 等），请和 Cookie 一起持久化。
/// </summary>
public sealed class NetEaseCookieJar
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private readonly object _sync = new();
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();

    /// <summary>存在非空的 MUSIC_U 即视为已登录（票据是否仍有效以服务端为准）。</summary>
    public bool IsLoggedIn
    {
        get
        {
            lock (_sync)
                return _values.TryGetValue("MUSIC_U", out var value) && !string.IsNullOrWhiteSpace(value);
        }
    }

    public int Count
    {
        get { lock (_sync) return _values.Count; }
    }

    public bool IsEmpty
    {
        get { lock (_sync) return _values.Count == 0; }
    }

    /// <summary>读取 Cookie；不存在时返回 null。</summary>
    public string? Get(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_sync) return _values.TryGetValue(name, out var value) ? value : null;
    }

    public bool Has(string name) => !string.IsNullOrWhiteSpace(name) && Get(name) is not null;

    public bool TryGetValue(string name, out string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_sync)
        {
            if (_values.TryGetValue(name, out var found))
            {
                value = found;
                return true;
            }
        }
        value = "";
        return false;
    }

    /// <summary>写入 Cookie；值为空或 "deleted" 时改为删除。</summary>
    public void Set(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Cookie 名称不能为空。", nameof(name));
        var key = name.Trim();
        lock (_sync)
        {
            if (string.IsNullOrEmpty(value) || string.Equals(value, "deleted", StringComparison.OrdinalIgnoreCase))
            {
                RemoveNoLock(key);
                return;
            }
            if (!_values.ContainsKey(key)) _order.Add(key);
            _values[key] = value;
        }
    }

    public bool Remove(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_sync) return RemoveNoLock(name.Trim());
    }

    private bool RemoveNoLock(string name)
    {
        if (!_values.Remove(name)) return false;
        _order.Remove(name);
        return true;
    }

    public void Clear()
    {
        lock (_sync)
        {
            _values.Clear();
            _order.Clear();
        }
    }

    /// <summary>返回当前 Cookie 的副本（保持插入顺序）。</summary>
    public IReadOnlyDictionary<string, string> Snapshot()
    {
        lock (_sync)
        {
            var copy = new Dictionary<string, string>(_values.Count, StringComparer.Ordinal);
            foreach (var name in _order) copy[name] = _values[name];
            return copy;
        }
    }

    /// <summary>拼成 Cookie 请求头的值（原样，不做 URL 编码）。</summary>
    public string Header()
    {
        lock (_sync)
            return string.Join("; ", _order.Select(name => $"{name}={_values[name]}"));
    }

    /// <summary>合并一段 Cookie 头（形如 "a=1; b=2"）。</summary>
    public void MergeCookieHeader(string? cookieHeader)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader)) return;
        foreach (var part in cookieHeader.Split(';'))
        {
            var index = part.IndexOf('=');
            if (index <= 0) continue;
            var name = part[..index].Trim();
            var value = part[(index + 1)..].Trim();
            if (name.Length == 0) continue;
            Set(name, value);
        }
    }

    /// <summary>吸收响应里的 Set-Cookie 列表，返回容器是否发生变化。</summary>
    public bool AbsorbSetCookie(IEnumerable<string> setCookieHeaders)
    {
        ArgumentNullException.ThrowIfNull(setCookieHeaders);
        var changed = false;
        lock (_sync)
        {
            foreach (var line in setCookieHeaders)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var first = line.Split(';', 2)[0];
                var index = first.IndexOf('=');
                if (index <= 0) continue;
                var name = first[..index].Trim();
                var value = first[(index + 1)..].Trim();
                if (name.Length == 0) continue;

                if (IsExpiredCookie(line)
                    || string.IsNullOrEmpty(value)
                    || string.Equals(value, "deleted", StringComparison.OrdinalIgnoreCase))
                {
                    changed |= RemoveNoLock(name);
                    continue;
                }

                if (!_values.TryGetValue(name, out var old) || !string.Equals(old, value, StringComparison.Ordinal))
                {
                    if (!_values.ContainsKey(name)) _order.Add(name);
                    _values[name] = value;
                    changed = true;
                }
            }
        }
        return changed;
    }

    private static bool IsExpiredCookie(string setCookieLine)
    {
        if (setCookieLine.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var attr in setCookieLine.Split(';').Skip(1))
        {
            var item = attr.Trim();
            if (!item.StartsWith("max-age=", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = item[8..].Trim().Trim('"');
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds <= 0)
                return true;
        }
        return false;
    }

    /// <summary>序列化为只含名称与字符串值的 JSON 对象。</summary>
    public string ToJson()
    {
        lock (_sync)
        {
            var snapshot = new Dictionary<string, string>(_values.Count, StringComparer.Ordinal);
            foreach (var name in _order) snapshot[name] = _values[name];
            return JsonSerializer.Serialize(snapshot, JsonOptions);
        }
    }

    /// <summary>从 ToJson() 的输出恢复一个独立容器；数据无效时抛 FormatException（消息为中文）。</summary>
    public static NetEaseCookieJar FromJson(string json)
    {
        var jar = new NetEaseCookieJar();
        jar.LoadJson(json);
        return jar;
    }

    /// <summary>用 JSON 内容替换当前容器；解析失败时保持原容器不变。</summary>
    public void LoadJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new FormatException("Cookie 数据为空，无法恢复登录状态。");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException("Cookie 数据不是有效的 JSON。", ex);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("Cookie 数据必须是 JSON 对象（键为 Cookie 名，值为字符串）。");

            var parsed = new List<KeyValuePair<string, string>>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String) continue;
                var name = property.Name.Trim();
                var value = property.Value.GetString();
                if (name.Length == 0 || string.IsNullOrEmpty(value) || value == "deleted") continue;
                parsed.Add(new KeyValuePair<string, string>(name, value));
            }

            lock (_sync)
            {
                _values.Clear();
                _order.Clear();
                foreach (var (name, value) in parsed)
                {
                    if (!_values.ContainsKey(name)) _order.Add(name);
                    _values[name] = value;
                }
            }
        }
    }
}
