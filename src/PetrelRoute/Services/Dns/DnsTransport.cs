using System.Net;
using System.Net.Sockets;

namespace PetrelRoute.Services.Dns;

/// <summary>带源地址绑定的 DNS 查询，用于"用目标网卡自己的 DNS 去解析"。</summary>
public static class DnsTransport
{
    /// <summary>先 UDP；响应被截断（TC=1）或 UDP 失败时，用同一份报文改走 TCP。</summary>
    public static async Task<byte[]?> QueryAsync(
        byte[] query, IPAddress upstream, IPAddress? bindLocal, int timeoutMs, CancellationToken ct)
    {
        var udp = await QueryUdpAsync(query, upstream, bindLocal, timeoutMs, ct);
        if (udp is not null && !DnsPacket.IsTruncated(udp)) return udp;

        var tcp = await QueryTcpAsync(query, upstream, bindLocal, timeoutMs, ct);
        return tcp ?? udp;
    }

    public static async Task<byte[]?> QueryUdpAsync(
        byte[] query, IPAddress upstream, IPAddress? bindLocal, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var udp = bindLocal is not null
                ? new UdpClient(new IPEndPoint(bindLocal, 0))
                : new UdpClient(0);

            await udp.SendAsync(query, query.Length, new IPEndPoint(upstream, 53));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            var result = await udp.ReceiveAsync(cts.Token);
            return result.Buffer;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<byte[]?> QueryTcpAsync(
        byte[] query, IPAddress upstream, IPAddress? bindLocal, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = bindLocal is not null
                ? new TcpClient(new IPEndPoint(bindLocal, 0))
                : new TcpClient();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            await tcp.ConnectAsync(upstream, 53, cts.Token);
            var stream = tcp.GetStream();

            var header = new byte[] { (byte)(query.Length >> 8), (byte)(query.Length & 0xFF) };
            await stream.WriteAsync(header, cts.Token);
            await stream.WriteAsync(query, cts.Token);
            await stream.FlushAsync(cts.Token);

            var lenBuf = new byte[2];
            await stream.ReadExactlyAsync(lenBuf, cts.Token);
            var len = (lenBuf[0] << 8) | lenBuf[1];
            if (len <= 0 || len > 65535) return null;

            var resp = new byte[len];
            await stream.ReadExactlyAsync(resp, cts.Token);
            return resp;
        }
        catch
        {
            return null;
        }
    }
}
