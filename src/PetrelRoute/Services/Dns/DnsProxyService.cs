using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using PetrelRoute.Models;

namespace PetrelRoute.Services.Dns;

public sealed class DnsProxyOptions
{
    public bool Enabled { get; set; } = true;
    public string Listen { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 53;
    public int TimeoutMs { get; set; } = 2000;
}

/// <summary>
/// 本地 DNS 代理。命中域名规则的查询，会用「目标网卡自己的 DNS」并以该网卡源地址发出，
/// 拿到的结果计入缓存，随后被翻译成 /32 路由。系统 DNS 无需指向这里也能工作（可选）。
/// </summary>
public sealed class DnsProxyService : BackgroundService
{
    private readonly RuleStore _store;
    private readonly NetworkInfoService _nics;
    private readonly DomainCache _cache;
    private readonly DnsProxyOptions _options;
    private readonly ILogger<DnsProxyService> _log;

    private long _queries;
    private long _hits;

    public bool Running { get; private set; }
    public string? LastError { get; private set; }
    public long QueryCount => Interlocked.Read(ref _queries);
    public long HitCount => Interlocked.Read(ref _hits);

    public DnsProxyService(
        RuleStore store,
        NetworkInfoService nics,
        DomainCache cache,
        IOptions<DnsProxyOptions> options,
        ILogger<DnsProxyService> log)
    {
        _store = store;
        _nics = nics;
        _cache = cache;
        _options = options.Value;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_options.Enabled)
        {
            LastError = "未启用";
            return;
        }

        UdpClient? udp = null;
        TcpListener? tcp = null;

        try
        {
            var listen = IPAddress.Parse(_options.Listen);
            udp = new UdpClient(new IPEndPoint(listen, _options.Port));
            tcp = new TcpListener(listen, _options.Port);
            tcp.Start();
        }
        catch (Exception ex)
        {
            LastError = $"端口 {_options.Port} 绑定失败：{ex.Message}";
            _log.LogWarning("{Error}", LastError);
            udp?.Dispose();
            tcp?.Stop();
            return;
        }

        Running = true;
        LastError = null;
        _log.LogInformation("DNS 代理已监听 {Listen}:{Port}", _options.Listen, _options.Port);

        _ = Task.Run(() => TcpLoopAsync(tcp, ct), ct);
        _ = Task.Run(() => SweepLoopAsync(ct), ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                try { packet = await udp.ReceiveAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "DNS UDP 接收异常");
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    var reply = await ProcessAsync(packet.Buffer, ct);
                    try { await udp.SendAsync(reply, reply.Length, packet.RemoteEndPoint); }
                    catch { }
                }, ct);
            }
        }
        finally
        {
            Running = false;
            udp.Dispose();
            tcp.Stop();
        }
    }

    private async Task TcpLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch { continue; }

            _ = Task.Run(async () =>
            {
                try
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var lenBuf = new byte[2];
                        await stream.ReadExactlyAsync(lenBuf, ct);
                        var len = (lenBuf[0] << 8) | lenBuf[1];
                        if (len <= 0) return;

                        var buf = new byte[len];
                        await stream.ReadExactlyAsync(buf, ct);

                        var reply = await ProcessAsync(buf, ct);
                        var header = new byte[] { (byte)(reply.Length >> 8), (byte)(reply.Length & 0xFF) };
                        await stream.WriteAsync(header, ct);
                        await stream.WriteAsync(reply, ct);
                        await stream.FlushAsync(ct);
                    }
                }
                catch { }
            }, ct);
        }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
            catch { break; }
            _cache.Sweep();
        }
    }

    // ------------------------------------------------------------ 核心

    private async Task<byte[]> ProcessAsync(byte[] query, CancellationToken ct)
    {
        Interlocked.Increment(ref _queries);

        if (!DnsPacket.TryParseQuery(query, out var info))
            return BuildError(query, 1);

        var rule = FindRule(info.Name);
        NicInfo? nic = null;

        if (rule is not null)
        {
            Interlocked.Increment(ref _hits);
            nic = _nics.GetNicsCached().FirstOrDefault(n =>
                string.Equals(n.Guid, rule.NicGuid, StringComparison.OrdinalIgnoreCase));
        }

        var bindLocal = nic is not null && IPAddress.TryParse(nic.PrimaryIPv4, out var b) ? b : null;

        foreach (var upstream in DnsUpstream.ForNic(nic))
        {
            foreach (var bind in new[] { bindLocal, null })
            {
                if (ct.IsCancellationRequested) break;

                var resp = await DnsTransport.QueryAsync(query, upstream, bind, _options.TimeoutMs, ct);
                if (resp is null) continue;

                if (rule is not null &&
                    (info.QType == DnsPacket.TypeA || info.QType == DnsPacket.TypeAAAA))
                {
                    var (ips, ttl) = DnsPacket.ExtractAddresses(resp);
                    if (ips.Count > 0)
                        _cache.Record(info.Name, rule.NicGuid, ips, ttl);
                }

                return resp;
            }
        }

        return BuildError(query, 2);
    }

    private Models.Rule? FindRule(string host)
    {
        foreach (var rule in _store.All())
        {
            if (!rule.Enabled || rule.Type != "domain") continue;
            var (value, err) = rule.Normalize();
            if (err is not null) continue;
            if (DomainMatcher.IsMatch(value, host)) return rule;
        }
        return null;
    }

    private static byte[] BuildError(byte[] query, int rcode)
    {
        if (query.Length < 12) return query;
        var resp = (byte[])query.Clone();
        resp[2] = (byte)(resp[2] | 0x80);              // QR = 1
        resp[3] = (byte)((resp[3] & 0xF0) | (rcode & 0x0F));
        resp[6] = 0; resp[7] = 0;                       // ANCOUNT
        resp[8] = 0; resp[9] = 0;                       // NSCOUNT
        resp[10] = 0; resp[11] = 0;                     // ARCOUNT
        return resp;
    }
}
