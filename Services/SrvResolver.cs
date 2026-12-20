using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace MicLauncher.Services;

/// <summary>
/// Minecraft 服务器 SRV 记录解析：查询 <c>_minecraft._tcp.&lt;host&gt;</c>。
/// 很多正版/大型服务器（如 mcowo.top）域名本身没有 A 记录，只靠 SRV 指向实际入口；
/// Minecraft 客户端会在“没有显式写端口”时先解析 SRV，启动器拉取元数据/检测线路也必须遵循同样规则，
/// 否则会报「请求的名称有效，但是找不到请求的类型的数据」或一直无响应。
/// </summary>
internal static class SrvResolver
{
    public sealed record SrvRecord(string Target, int Port, int Priority, int Weight);

    /// <summary>解析 _minecraft._tcp.&lt;host&gt;；没有 SRV 记录/失败返回 null（调用方回退直连 host:port）。</summary>
    public static async Task<SrvRecord?> ResolveMinecraftAsync(string host, CancellationToken ct = default)
    {
        var raw = (host ?? "").Trim().TrimEnd('.');
        if (raw.Length == 0) return null;
        string ascii;
        try
        {
            ascii = new System.Globalization.IdnMapping().GetAscii(raw);
        }
        catch
        {
            ascii = raw;
        }
        var qname = "_minecraft._tcp." + ascii;

        foreach (var server in GetDnsServers())
        {
            try
            {
                var recs = await QuerySrvAsync(server, qname, ct).ConfigureAwait(false);
                if (recs.Count == 0) return null; // DNS 正常应答但没有 SRV：不再询问其他服务器
                var best = recs.OrderBy(r => r.Priority).ThenByDescending(r => r.Weight).First();
                if (best.Target.Length > 0 && best.Target != "." && best.Port > 0 && best.Port <= 65535)
                    return best;
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 当前 DNS 服务器查询失败：尝试下一个
            }
        }
        return null;
    }

    private static List<IPAddress> GetDnsServers()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var dns in ni.GetIPProperties().DnsAddresses)
                {
                    if (IPAddress.IsLoopback(dns)) continue;
                    if (!list.Contains(dns)) list.Add(dns);
                }
            }
        }
        catch
        {
        }
        return list;
    }

    private static async Task<List<SrvRecord>> QuerySrvAsync(IPAddress server, string qname, CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(0, 65536);
        using var ms = new MemoryStream();
        void U16(int v)
        {
            ms.WriteByte((byte)(v >> 8));
            ms.WriteByte((byte)v);
        }
        U16(id);          // ID
        U16(0x0100);      // RD=1
        U16(1);           // QDCOUNT
        U16(0); U16(0); U16(0);
        foreach (var label in qname.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length == 0 || bytes.Length > 63) return new List<SrvRecord>();
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
        U16(33); // TYPE=SRV
        U16(1);  // CLASS=IN
        var query = ms.ToArray();

        using var udp = new UdpClient(server.AddressFamily);
        await udp.SendAsync(query, query.Length, new IPEndPoint(server, 53)).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(2000);
        var res = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
        var buf = res.Buffer;
        if (buf.Length < 12 || ((buf[0] << 8) | buf[1]) != id) throw new IOException("DNS 应答 ID 不匹配");
        if ((buf[3] & 0x0F) != 0) throw new IOException("DNS 返回错误码");
        var qd = (buf[4] << 8) | buf[5];
        var an = (buf[6] << 8) | buf[7];
        var pos = 12;
        for (var i = 0; i < qd; i++)
        {
            SkipName(buf, ref pos);
            pos += 4;
        }
        var list = new List<SrvRecord>();
        for (var i = 0; i < an && pos + 10 <= buf.Length; i++)
        {
            SkipName(buf, ref pos);
            if (pos + 10 > buf.Length) break;
            var type = (buf[pos] << 8) | buf[pos + 1];
            var cls = (buf[pos + 2] << 8) | buf[pos + 3];
            var rdlen = (buf[pos + 8] << 8) | buf[pos + 9];
            pos += 10;
            if (pos + rdlen > buf.Length) break;
            if (type == 33 && cls == 1 && rdlen >= 7)
            {
                var priority = (buf[pos] << 8) | buf[pos + 1];
                var weight = (buf[pos + 2] << 8) | buf[pos + 3];
                var port = (buf[pos + 4] << 8) | buf[pos + 5];
                var tpos = pos + 6;
                var target = ReadName(buf, ref tpos);
                if (target.Length > 0)
                    list.Add(new SrvRecord(target, port, priority, weight));
            }
            pos += rdlen;
        }
        return list;
    }

    /// <summary>跳过（可能带压缩指针的）域名，pos 移到名字之后。</summary>
    private static void SkipName(byte[] buf, ref int pos)
    {
        var guard = 0;
        while (pos < buf.Length && guard++ < 128)
        {
            var len = buf[pos];
            if (len == 0) { pos++; return; }
            if ((len & 0xC0) == 0xC0) { pos += 2; return; }
            pos += 1 + len;
        }
    }

    /// <summary>读取（可能带压缩指针的）域名；处理指针后 pos 指向名字结束后的位置。</summary>
    private static string ReadName(byte[] buf, ref int pos)
    {
        var sb = new StringBuilder();
        var cur = pos;
        var jumped = false;
        var guard = 0;
        while (cur < buf.Length && guard++ < 128)
        {
            var len = buf[cur];
            if (len == 0) { cur++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (cur + 1 >= buf.Length) break;
                var ptr = ((len & 0x3F) << 8) | buf[cur + 1];
                if (!jumped) { pos = cur + 2; jumped = true; }
                cur = ptr;
                continue;
            }
            cur++;
            if (cur + len > buf.Length) break;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(buf, cur, len));
            cur += len;
        }
        if (!jumped) pos = cur;
        return sb.ToString().TrimEnd('.');
    }
}
