using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicLauncher.Models;

/// <summary>
/// 宽松的 <see cref="DateTime"/> 转换器。
///
/// <c>System.Text.Json</c> 只接受严格的 ISO 8601（时区必须是 <c>+00:00</c> 或 <c>Z</c>），
/// 但 Fabric 的 profile JSON 用的是 Java 风格 <c>2026-12-04T19:13:52+0000</c>（无冒号），
/// 严格解析会抛 <see cref="JsonException"/>，从而让整个加载器安装失败。
///
/// 这里改用宽松解析，解析不出来就返回默认值——一个时间字段不该毁掉整次安装。
/// </summary>
public sealed class LenientDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return default;

            case JsonTokenType.String:
            {
                var text = reader.GetString();
                if (string.IsNullOrWhiteSpace(text)) return default;

                if (DateTime.TryParse(text, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value))
                    return value;

                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var offset))
                    return offset.UtcDateTime;

                return default;
            }

            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var unix))
                    return DateTimeOffset.FromUnixTimeMilliseconds(unix).UtcDateTime;
                return default;

            default:
                reader.Skip();
                return default;
        }
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString("O", CultureInfo.InvariantCulture));
}
