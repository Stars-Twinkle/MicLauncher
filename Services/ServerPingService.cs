using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MicLauncher.Models;

namespace MicLauncher.Services;

public sealed class ServerPingResult
{
    public bool Reachable { get; set; }
    public long LatencyMs { get; set; }
    public string VersionName { get; set; } = "";
    public int Protocol { get; set; }
    public int PlayersOnline { get; set; }
    public int PlayersMax { get; set; }
    public string Motd { get; set; } = "";
    public string Error { get; set; } = "";
}

/// <summary>
/// Java 版 Server List Ping（SLP）：握手 next state=1 → Status Request → Status Response JSON。
/// 用来检测线路可达性 / 延迟，以及读取服务器版本（version.name）等信息。
/// </summary>
public static class ServerPingService
{
    // 只用于向服务器要状态；不参与真正进服的协议协商。
    private const int ProbeProtocol = 772;
    private const int TimeoutMs = 4000;
    // 部分服务器/代理只响应特定握手协议版本；首轮探测失败后并行尝试这些常见版本（1.21 / 1.20.4 / 1.20.1 / 任意）。
    private static readonly int[] FallbackProtocols = { 767, 765, 760, 0 };

    public static async Task<ServerPingResult> PingAsync(ServerAddress address, CancellationToken ct = default)
    {
        // 未显式写端口时，遵循 Minecraft 客户端规则：先解析 _minecraft._tcp.<host> SRV 记录（如 mcowo.top），
        // 连接到 SRV 目标，但握手里的服务器地址仍使用原始域名（虚拟主机/代理需要）。
        var connectHost = address.Host;
        var connectPort = address.Port;
        if (!address.ExplicitPort)
        {
            try
            {
                var srv = await SrvResolver.ResolveMinecraftAsync(address.Host, ct).ConfigureAwait(false);
                if (srv is not null)
                {
                    connectHost = srv.Target;
                    connectPort = srv.Port;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // SRV 查询失败：回退直连原始 host:port
            }
        }
        var first = await PingOnceAsync(address, connectHost, connectPort, ProbeProtocol, TimeoutMs, ct).ConfigureAwait(false);
        if (first.Reachable || ct.IsCancellationRequested) return first;
        // 元数据/状态查询（SLP）本身不需要账号凭据（正版验证发生在真正登录进服阶段）。
        // 这里只做协议版本兼容回退，避免把「特定协议才响应」的服务器误判为无响应。
        var tasks = FallbackProtocols.Select(p => PingOnceAsync(address, connectHost, connectPort, p, 2800, ct)).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(done);
            ServerPingResult r;
            try
            {
                r = await done.ConfigureAwait(false);
            }
            catch
            {
                continue;
            }
            if (r.Reachable) return r;
        }
        return first;
    }

    private static async Task<ServerPingResult> PingOnceAsync(ServerAddress address, string connectHost, int connectPort,
        int protocol, int timeoutMs, CancellationToken ct)
    {
        var result = new ServerPingResult();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var token = cts.Token;
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(connectHost, connectPort, token).ConfigureAwait(false);
            await using var stream = tcp.GetStream();

            var handshake = new List<byte>();
            WriteVarInt(handshake, 0x00);
            WriteVarInt(handshake, protocol);
            WriteString(handshake, address.Host);
            handshake.Add((byte)((address.Port >> 8) & 0xFF));
            handshake.Add((byte)(address.Port & 0xFF));
            WriteVarInt(handshake, 1); // next state: status
            await WritePacketAsync(stream, handshake, token).ConfigureAwait(false);

            await WritePacketAsync(stream, new List<byte> { 0x00 }, token).ConfigureAwait(false);

            var length = await ReadVarIntAsync(stream, token).ConfigureAwait(false);
            if (length <= 0 || length > 4 * 1024 * 1024) throw new InvalidDataException("服务器返回的数据长度异常。");
            var buf = new byte[length];
            await stream.ReadExactlyAsync(buf, token).ConfigureAwait(false);

            var reader = new ByteReader(buf);
            var packetId = reader.ReadVarInt();
            if (packetId != 0) throw new InvalidDataException("服务器返回了非预期的响应。");
            var json = reader.ReadString();
            sw.Stop();
            result.Reachable = true;
            result.LatencyMs = sw.ElapsedMilliseconds;
            ParseStatus(json, result);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Error = "超时";
        }
        catch (OperationCanceledException)
        {
            result.Error = "已取消";
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }
        return result;
    }

    /// <summary>
    /// 并行 ping 一个服务器的所有线路；每条线路一有结果就通过 <paramref name="onResult"/> 回调（用于逐条实时更新 UI）。
    /// 回调在后台线程触发，UI 侧需自行 DispatcherQueue.TryEnqueue。
    /// </summary>
    public static async Task<Dictionary<string, ServerPingResult>> PingAllAsync(GameServer server,
        Action<ServerAddress, ServerPingResult>? onResult = null, CancellationToken ct = default)
    {
        var tasks = server.Addresses.Select(async a =>
        {
            var r = await PingAsync(a, ct).ConfigureAwait(false);
            if (onResult is not null)
            {
                try { onResult(a, r); } catch { /* 回调异常不影响检测 */ }
            }
            return (Key: a.DisplayAddress, Result: r);
        }).ToList();
        var done = await Task.WhenAll(tasks).ConfigureAwait(false);
        var map = new Dictionary<string, ServerPingResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in done) map[item.Key] = item.Result;
        return map;
    }

    /// <summary>可达线路里延迟最低的那条；都不可达时返回 null。</summary>
    public static ServerAddress? PickBest(GameServer server, IReadOnlyDictionary<string, ServerPingResult> results)
        => server.Addresses
            .Where(a => results.TryGetValue(a.DisplayAddress, out var r) && r.Reachable)
            .OrderBy(a => results[a.DisplayAddress].LatencyMs)
            .FirstOrDefault();

    // ---------------- protocol helpers ----------------

    private static void WriteVarInt(List<byte> buffer, int value)
    {
        var v = (uint)value;
        do
        {
            var b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            buffer.Add(b);
        } while (v != 0);
    }

    private static void WriteString(List<byte> buffer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteVarInt(buffer, bytes.Length);
        buffer.AddRange(bytes);
    }

    private static async Task WritePacketAsync(Stream stream, List<byte> payload, CancellationToken ct)
    {
        var packet = new List<byte>(payload.Count + 5);
        WriteVarInt(packet, payload.Count);
        packet.AddRange(payload);
        await stream.WriteAsync(packet.ToArray(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
    {
        var value = 0;
        var shift = 0;
        var one = new byte[1];
        for (var i = 0; i < 5; i++)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("服务器提前关闭了连接。");
            value |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0) return value;
            shift += 7;
        }
        throw new InvalidDataException("VarInt 过长。");
    }

    private sealed class ByteReader
    {
        private readonly byte[] _data;
        private int _pos;
        public ByteReader(byte[] data) => _data = data;

        public int ReadVarInt()
        {
            var value = 0;
            var shift = 0;
            while (true)
            {
                if (_pos >= _data.Length) throw new InvalidDataException("响应数据不完整。");
                var b = _data[_pos++];
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
                shift += 7;
                if (shift > 35) throw new InvalidDataException("VarInt 过长。");
            }
        }

        public string ReadString()
        {
            var len = ReadVarInt();
            if (len < 0 || _pos + len > _data.Length) throw new InvalidDataException("响应数据不完整。");
            var s = Encoding.UTF8.GetString(_data, _pos, len);
            _pos += len;
            return s;
        }
    }

    private static void ParseStatus(string json, ServerPingResult r)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.Object)
        {
            if (ver.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String)
                r.VersionName = vn.GetString() ?? "";
            if (ver.TryGetProperty("protocol", out var vp) && vp.ValueKind == JsonValueKind.Number &&
                vp.TryGetInt32(out var p))
                r.Protocol = p;
        }
        if (root.TryGetProperty("players", out var players) && players.ValueKind == JsonValueKind.Object)
        {
            if (players.TryGetProperty("online", out var on) && on.ValueKind == JsonValueKind.Number && on.TryGetInt32(out var online))
                r.PlayersOnline = online;
            if (players.TryGetProperty("max", out var mx) && mx.ValueKind == JsonValueKind.Number && mx.TryGetInt32(out var max))
                r.PlayersMax = max;
        }
        if (root.TryGetProperty("description", out var desc)) r.Motd = FlattenText(desc);
    }

    private static string FlattenText(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                return el.GetString() ?? "";
            case JsonValueKind.Object:
            {
                var sb = new StringBuilder();
                if (el.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    sb.Append(text.GetString());
                if (el.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Array)
                    foreach (var e in extra.EnumerateArray()) sb.Append(FlattenText(e));
                return sb.ToString();
            }
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder();
                foreach (var e in el.EnumerateArray()) sb.Append(FlattenText(e));
                return sb.ToString();
            }
            default:
                return "";
        }
    }
}
