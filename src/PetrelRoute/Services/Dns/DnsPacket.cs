using System.Buffers.Binary;
using System.Text;

namespace PetrelRoute.Services.Dns;

public sealed record DnsQueryInfo(ushort Id, string Name, ushort QType, bool RecursionDesired);

public sealed record DnsRecord(string Name, ushort Type, int Ttl, byte[] Data);

/// <summary>DNS 报文的最小实现：够解析问题/答案，够构造查询。</summary>
public static class DnsPacket
{
    public const ushort TypeA = 1;
    public const ushort TypeCname = 5;
    public const ushort TypeAAAA = 28;

    // ---------------------------------------------------------------- 解析

    public static bool TryParseQuery(ReadOnlySpan<byte> data, out DnsQueryInfo info)
    {
        info = new DnsQueryInfo(0, "", 0, false);
        if (data.Length < 12) return false;

        var id = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var qd = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        if (qd == 0) return false;

        var pos = 12;
        var name = ReadName(data, ref pos);
        if (name is null || pos + 4 > data.Length) return false;

        var qtype = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        info = new DnsQueryInfo(id, name, qtype, (flags & 0x0100) != 0);
        return true;
    }

    public static List<DnsRecord> ParseRecords(ReadOnlySpan<byte> data)
    {
        var list = new List<DnsRecord>();
        if (data.Length < 12) return list;

        var qd = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        var an = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2));
        var pos = 12;

        for (var i = 0; i < qd; i++)
        {
            if (ReadName(data, ref pos) is null) return list;
            pos += 4;
        }

        for (var i = 0; i < an; i++)
        {
            var name = ReadName(data, ref pos);
            if (name is null || pos + 10 > data.Length) break;

            var type = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            var ttl = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
            var rdlen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 8, 2));
            pos += 10;

            if (pos + rdlen > data.Length) break;
            var rd = data.Slice(pos, rdlen).ToArray();
            pos += rdlen;

            list.Add(new DnsRecord(name, type, ttl, rd));
        }

        return list;
    }

    private static string? ReadName(ReadOnlySpan<byte> data, ref int pos)
    {
        var labels = new List<string>();
        int? returnPos = null;
        var guard = 0;

        while (pos >= 0 && pos < data.Length)
        {
            if (++guard > 64) { pos = returnPos ?? pos; return labels.Count == 0 ? null : string.Join('.', labels); }

            var len = data[pos];
            if (len == 0)
            {
                pos++;
                break;
            }

            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= data.Length) { pos = returnPos ?? pos; return null; }
                var target = ((len & 0x3F) << 8) | data[pos + 1];
                returnPos ??= pos + 2;
                pos = target;
                continue;
            }

            if (pos + 1 + len > data.Length) { pos = returnPos ?? pos; return null; }
            labels.Add(Encoding.ASCII.GetString(data.Slice(pos + 1, len)));
            pos += 1 + len;
        }

        if (returnPos.HasValue) pos = returnPos.Value;
        return labels.Count == 0 ? null : string.Join('.', labels);
    }

    // ---------------------------------------------------------------- 构造

    public static byte[] BuildQuery(string name, ushort qtype, ushort id, bool recursionDesired = true)
    {
        var buffer = new List<byte>(64);
        void U16(ushort v)
        {
            buffer.Add((byte)(v >> 8));
            buffer.Add((byte)(v & 0xFF));
        }

        U16(id);
        U16(recursionDesired ? (ushort)0x0100 : (ushort)0x0000);
        U16(1); // QDCOUNT
        U16(0); // ANCOUNT
        U16(0); // NSCOUNT
        U16(0); // ARCOUNT

        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            buffer.Add((byte)bytes.Length);
            buffer.AddRange(bytes);
        }
        buffer.Add(0);
        U16(qtype);
        U16(1); // IN

        return buffer.ToArray();
    }

    // ---------------------------------------------------------------- 提取

    /// <summary>从应答里取出 A / AAAA 地址与最小 TTL。</summary>
    public static (List<string> Ips, int Ttl) ExtractAddresses(ReadOnlySpan<byte> data)
    {
        var ips = new List<string>();
        var ttl = int.MaxValue;

        foreach (var r in ParseRecords(data))
        {
            if (r.Type == TypeA && r.Data.Length == 4)
            {
                ips.Add($"{r.Data[0]}.{r.Data[1]}.{r.Data[2]}.{r.Data[3]}");
                if (r.Ttl < ttl) ttl = r.Ttl;
            }
            else if (r.Type == TypeAAAA && r.Data.Length == 16)
            {
                ips.Add(new System.Net.IPAddress(r.Data).ToString());
                if (r.Ttl < ttl) ttl = r.Ttl;
            }
        }

        if (ips.Count == 0) ttl = 0;
        if (ttl == int.MaxValue) ttl = 0;
        return (ips, ttl);
    }

    /// <summary>响应是否被截断（TC 位），此时应改用 TCP 重查。</summary>
    public static bool IsTruncated(ReadOnlySpan<byte> data)
        => data.Length >= 4 && (data[2] & 0x02) != 0;
}
