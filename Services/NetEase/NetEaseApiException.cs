namespace MicLauncher.Services;

/// <summary>
/// 网易云接口调用失败时抛出的异常。消息已转为面向用户的中文描述，不包含 Cookie、播放地址等敏感数据。
/// </summary>
public class NetEaseApiException : Exception
{
    /// <summary>网易云业务码；HTTP 层失败且响应没有业务码时，等于 HTTP 状态码。</summary>
    public int? Code { get; }

    /// <summary>收到响应时的 HTTP 状态码；未收到响应（网络错误、超时）时为 null。</summary>
    public int? HttpStatus { get; }

    public NetEaseApiException(string message)
        : base(message)
    {
    }

    public NetEaseApiException(string message, int? code, int? httpStatus = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        HttpStatus = httpStatus;
    }
}

/// <summary>把接口业务码与 HTTP 状态码转换为统一的中文错误消息。</summary>
internal static class NetEaseApiErrors
{
    private const int MaxServerMessageLength = 120;

    public static string DescribeCode(int code) => code switch
    {
        -462 => "接口被风控拦截，请稍后重试",
        -460 => "请求被拒绝，可能触发风控，请稍后重试",
        301 => "请先登录网易云账号",
        400 => "请求参数有误",
        404 => "接口或资源不存在",
        406 => "访问过于频繁，请稍后重试",
        408 => "请求超时，请检查网络后重试",
        502 => "服务端繁忙，请稍后重试",
        509 => "操作过于频繁，请稍后再试",
        _ => $"接口返回错误（code={code}）",
    };

    public static string DescribeHttpStatus(int status) => status switch
    {
        301 or 302 or 303 or 307 or 308 => "服务端返回了重定向，已拒绝以保护登录凭据",
        400 => "请求参数有误",
        401 or 403 => "请求被拒绝，请稍后重试",
        404 => "接口不存在",
        406 => "访问过于频繁，请稍后重试",
        429 => "请求过于频繁，请稍后重试",
        500 or 502 or 503 or 504 => "服务端暂时不可用，请稍后重试",
        _ => "服务端返回异常状态",
    };

    /// <summary>生成形如“搜索歌曲失败（code=-462）：接口被风控拦截，请稍后重试”的可读消息。</summary>
    public static string BuildMessage(string what, int? code, int? httpStatus = null, string? serverMessage = null)
    {
        string head;
        string description;
        if (httpStatus is int status && (status < 200 || status >= 300))
        {
            head = $"{what}失败（HTTP {status}）";
            description = code is int c && c != status ? DescribeCode(c) : DescribeHttpStatus(status);
        }
        else if (code is int apiCode)
        {
            head = $"{what}失败（code={apiCode}）";
            description = DescribeCode(apiCode);
        }
        else
        {
            head = $"{what}失败";
            description = "响应格式异常";
        }

        var detail = CleanServerMessage(serverMessage);
        return detail is null || description.Contains(detail, StringComparison.Ordinal)
            ? $"{head}：{description}"
            : $"{head}：{description}（{detail}）";
    }

    /// <summary>清洗服务端附带的提示语：去空白、压成单行并限制长度，避免原样拼接大段 HTML。</summary>
    public static string? CleanServerMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var line = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (line.Contains("  ", StringComparison.Ordinal))
            line = line.Replace("  ", " ", StringComparison.Ordinal);
        if (line.Length == 0) return null;
        return line.Length <= MaxServerMessageLength ? line : line[..MaxServerMessageLength] + "…";
    }
}
