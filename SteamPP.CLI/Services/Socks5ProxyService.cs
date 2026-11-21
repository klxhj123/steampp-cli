using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SteamPP.CLI.Services;

/// <summary>
/// SOCKS5 代理服务 - 让 SSH 等非 HTTP 协议也能走代理加速
/// 支持 git clone git@github.com:xxx.git 这类场景
/// </summary>
public class Socks5ProxyService : IAsyncDisposable
{
    private readonly string _listenIp;
    private readonly int _port;
    private TcpListener? _listener;
    private bool _running;
    private readonly CancellationTokenSource _cts = new();
    private readonly DnsResolver _dnsResolver;
    private readonly int _maxConnections;
    private readonly TimeSpan _tunnelIdleTimeout;
    private int _currentConnections;

    public bool IsRunning => _running;

    public Socks5ProxyService(string listenIp, int port, DnsResolver dnsResolver,
        int maxConnections = 0, int tunnelIdleTimeoutSeconds = 300)
    {
        _listenIp = listenIp;
        _port = port;
        _dnsResolver = dnsResolver;
        _maxConnections = maxConnections;
        _tunnelIdleTimeout = TimeSpan.FromSeconds(tunnelIdleTimeoutSeconds);
    }

    public async Task StartAsync()
    {
        if (_running) return;

        _listener = new TcpListener(IPAddress.Parse(_listenIp), _port);
        _listener.Start();
        _running = true;

        Console.WriteLine($"[SOCKS5] 代理监听: {_listenIp}:{_port}");

        _ = AcceptLoopAsync(_cts.Token);
    }

    public async Task StopAsync()
    {
        if (!_running) return;
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _running = false;
        await Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = HandleClientAsync(client, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[SOCKS5] Accept error: {ex.Message}");
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        // 并发上限（服务器版防护：防止 1080 端口被无限连接打满）
        bool counted = false;
        if (_maxConnections > 0)
        {
            if (Interlocked.Increment(ref _currentConnections) > _maxConnections)
            {
                Interlocked.Decrement(ref _currentConnections);
                try { client.Close(); } catch { }
                return;
            }
            counted = true;
        }

        try
        {
            using var clientStream = client.GetStream();

            // 1. SOCKS5 握手
            var greeting = new byte[2];
            if (await ReadExactAsync(clientStream, greeting, 2, ct) != 2) { client.Close(); return; }
            if (greeting[0] != 0x05) { client.Close(); return; }

            int numMethods = greeting[1];
            var methods = new byte[numMethods];
            if (await ReadExactAsync(clientStream, methods, numMethods, ct) != numMethods) { client.Close(); return; }

            // 选择 NO AUTH
            await clientStream.WriteAsync(new byte[] { 0x05, 0x00 }, ct);

            // 2. 解析 CONNECT 请求
            var requestHeader = new byte[4];
            if (await ReadExactAsync(clientStream, requestHeader, 4, ct) != 4) { client.Close(); return; }
            if (requestHeader[0] != 0x05 || requestHeader[1] != 0x01) { client.Close(); return; }

            string targetHost;
            int targetPort;

            switch (requestHeader[3]) // atyp
            {
                case 0x01: // IPv4
                    var ipBytes = new byte[4];
                    await ReadExactAsync(clientStream, ipBytes, 4, ct);
                    targetHost = new IPAddress(ipBytes).ToString();
                    break;

                case 0x03: // 域名
                    var lenBuf = new byte[1];
                    await ReadExactAsync(clientStream, lenBuf, 1, ct);
                    var len = lenBuf[0];
                    var domainBytes = new byte[len];
                    await ReadExactAsync(clientStream, domainBytes, len, ct);
                    targetHost = Encoding.ASCII.GetString(domainBytes);
                    break;

                case 0x04: // IPv6
                    var ipv6 = new byte[16];
                    await ReadExactAsync(clientStream, ipv6, 16, ct);
                    targetHost = new IPAddress(ipv6).ToString();
                    break;

                default:
                    client.Close();
                    return;
            }

            var portBytes = new byte[2];
            await ReadExactAsync(clientStream, portBytes, 2, ct);
            targetPort = (portBytes[0] << 8) | portBytes[1];

            // 3. 解析目标 IP（用我们的加速解析器）
            IPAddress? resolvedIp = null;
            if (!IPAddress.TryParse(targetHost, out _))
            {
                resolvedIp = await _dnsResolver.ResolveAsync(targetHost, ct);
            }
            else
            {
                resolvedIp = IPAddress.Parse(targetHost);
            }

            if (resolvedIp == null)
            {
                // 发送失败响应
                await clientStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
                client.Close();
                return;
            }

            Console.WriteLine($"[SOCKS5] {targetHost}:{targetPort} -> {resolvedIp}");

            // 4. 连接目标
            using var upstream = new TcpClient();
            await upstream.ConnectAsync(resolvedIp, targetPort, ct);

            // 5. 发送成功响应
            await clientStream.WriteAsync(
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);

            // 6. 双向转发 - 等双方都完成，带空闲超时
            using var upstreamStream = upstream.GetStream();
            using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tunnelCts.CancelAfter(_tunnelIdleTimeout);

            var t1 = CopyDuplexAsync(clientStream, upstreamStream, tunnelCts.Token);
            var t2 = CopyDuplexAsync(upstreamStream, clientStream, tunnelCts.Token);
            await Task.WhenAll(t1, t2);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SOCKS5] 客户端错误: {ex.Message}");
        }
        finally
        {
            try { client.Close(); } catch { }
            if (counted) Interlocked.Decrement(ref _currentConnections);
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer, total, count - total, ct);
            if (read == 0) return total;
            total += read;
        }
        return total;
    }

    private static async Task CopyDuplexAsync(Stream from, Stream to, CancellationToken ct)
    {
        try
        {
            await from.CopyToAsync(to, 81920, ct);
        }
        catch when (!ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
    }
}
