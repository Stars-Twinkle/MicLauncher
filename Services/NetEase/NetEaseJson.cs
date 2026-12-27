using System.Globalization;
using System.Text.Json;

namespace MicLauncher.Services;

/// <summary>宽松读取网易云 JSON 响应的辅助方法：字段缺失或类型不符时返回 null/默认值，而不是抛异常。</summary>
internal static class NetEaseJson
{
    public static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value)) return true;
        value = default;
        return false;
    }

    /// <summary>按优先级返回第一个非空字符串（数字/布尔会转成文本，对象与数组忽略）。</summary>
    public static string? GetString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGet(obj, name, out var value)) continue;
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    var text = value.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                    break;
                case JsonValueKind.Number:
                    return value.GetRawText();
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
            }
        }
        return null;
    }

    public static JsonElement? GetObject(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGet(obj, name, out var value) && value.ValueKind == JsonValueKind.Object) return value;
        }
        return null;
    }

    public static JsonElement? GetArray(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGet(obj, name, out var value) && value.ValueKind == JsonValueKind.Array) return value;
        }
        return null;
    }

    public static int? GetInt(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGet(obj, name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
            if (value.ValueKind == JsonValueKind.String
                && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
                return number;
        }
        return null;
    }

    public static long GetLong(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGet(obj, name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
                return number;
        }
        return 0;
    }

    public static bool GetBool(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGet(obj, name, out var value)) continue;
            switch (value.ValueKind)
            {
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Number:
                    return value.TryGetInt64(out var number) ? number != 0 : value.TryGetDouble(out var real) && real != 0;
                case JsonValueKind.String:
                    var text = value.GetString();
                    if (bool.TryParse(text, out var flag)) return flag;
                    if (text == "1") return true;
                    if (text == "0") return false;
                    break;
            }
        }
        return false;
    }

    /// <summary>按 JavaScript 的真值语义判断字段（接口的 freeTrialInfo 可能是对象或 null）。</summary>
    public static bool IsTruthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.True => true,
        JsonValueKind.Number => value.TryGetDouble(out var number) && number != 0,
        JsonValueKind.String => !string.IsNullOrEmpty(value.GetString()),
        _ => true, // 对象与数组在 JS 中恒为真
    };

    /// <summary>把 http:// 或协议相对地址升级为 https；空值保持为空。</summary>
    public static string NormalizeHttpsUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var url = raw.Trim();
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + url[7..];
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        return url;
    }
}
