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
    private readonly bool _allowLocalTargets;
    private int _currentConnections;

    public bool IsRunning => _running;

    public Socks5ProxyService(string listenIp, int port, DnsResolver dnsResolver,
        int maxConnections = 0, int tunnelIdleTimeoutSeconds = 300, bool allowLocalTargets = false)
    {
        _listenIp = listenIp;
        _port = port;
        _dnsResolver = dnsResolver;
        _maxConnections = maxConnections;
        _tunnelIdleTimeout = TimeSpan.FromSeconds(tunnelIdleTimeoutSeconds);
        _allowLocalTargets = allowLocalTargets;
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

            // 3. 解析目标 IP（用我们的加速解析器，返回全部候选）
            IReadOnlyList<IPAddress> candidates;
            if (IPAddress.TryParse(targetHost, out var directIp))
                candidates = new[] { directIp };
            else
                candidates = await _dnsResolver.ResolveAllAsync(targetHost, ct);

            if (candidates.Count == 0)
            {
                // 发送失败响应
                await clientStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
                client.Close();
                return;
            }

            // 4. 逐个候选 IP 尝试连接（不可达的自动进黑名单换下一个）
            using var upstream = await UpstreamConnector.ConnectAsync(
                candidates, targetPort, _allowLocalTargets, _dnsResolver.MarkIpFailed, ct);

            if (upstream == null)
            {
                // 0x02 = connection not allowed by ruleset（目标被策略拦截或全部不可用）
                await clientStream.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
                client.Close();
                return;
            }

            Console.WriteLine($"[SOCKS5] {targetHost}:{targetPort} -> {upstream.RemoteEndPoint}");

            // 5. 发送成功响应
            await clientStream.WriteAsync(
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);

            // 6. 双向转发 - 只有双方都静默超过空闲超时才关闭
            using var upstreamStream = new NetworkStream(upstream, ownsSocket: false);
            using var idle = new IdleWatchdog(_tunnelIdleTimeout, ct);

            var t1 = CopyDuplexAsync(clientStream, upstreamStream, idle);
            var t2 = CopyDuplexAsync(upstreamStream, clientStream, idle);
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

    private static async Task CopyDuplexAsync(Stream from, Stream to, IdleWatchdog idle)
    {
        var buffer = new byte[81920];
        var ct = idle.Token;

        try
        {
            int bytesRead;
            while ((bytesRead = await from.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                idle.Touch();
                await to.WriteAsync(buffer, 0, bytesRead, ct);
                await to.FlushAsync(ct);
                idle.Touch();
            }

            if (to is NetworkStream networkStream)
            {
                try { networkStream.Socket.Shutdown(SocketShutdown.Send); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            idle.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
    }
}
