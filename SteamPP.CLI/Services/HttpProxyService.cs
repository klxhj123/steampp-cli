using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SteamPP.CLI.Services;

/// <summary>
/// 原生 HTTP 代理服务器 - 支持 HTTP 转发 + HTTPS CONNECT 隧道
/// </summary>
public class HttpProxyService : IAsyncDisposable
{
    private readonly string _listenIp;
    private readonly int _port;
    private readonly DnsResolver _dnsResolver;
    private readonly FlowStatisticService _flowStats;
    private readonly int _bufferSize;
    private readonly TimeSpan _tunnelIdleTimeout;
    private readonly int _maxConnections;
    private readonly bool _allowLocalTargets;
    private int _currentConnections;
    private TcpListener? _listener;
    private bool _running;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _activeConnections = new();
    private readonly object _connectionsLock = new();

    // 超时配置
    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(30);
    private const int MaxHeaderSize = 65536;

    public bool IsRunning => _running;

    public HttpProxyService(string listenIp, int port, DnsResolver dnsResolver, FlowStatisticService flowStats,
        int bufferSize = 81920, int tunnelIdleTimeoutSeconds = 300, int maxConnections = 0,
        bool allowLocalTargets = false)
    {
        _listenIp = listenIp;
        _port = port;
        _dnsResolver = dnsResolver;
        _flowStats = flowStats;
        _bufferSize = bufferSize;
        _tunnelIdleTimeout = TimeSpan.FromSeconds(tunnelIdleTimeoutSeconds);
        _maxConnections = maxConnections;
        _allowLocalTargets = allowLocalTargets;
    }

    public async Task StartAsync()
    {
        if (_running) return;

        _listener = new TcpListener(IPAddress.Parse(_listenIp), _port);
        _listener.Start();
        _running = true;

        Console.WriteLine($"[HTTP-Proxy] 监听: {_listenIp}:{_port}");
        _ = AcceptLoopAsync(_cts.Token);
        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (!_running) return;
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _running = false;

        // 等待活跃连接结束（最多 3 秒）
        Task[] snapshot;
        lock (_connectionsLock) snapshot = _activeConnections.ToArray();
        if (snapshot.Length > 0)
        {
            try { await Task.WhenAll(snapshot).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                var task = HandleClientAsync(client, ct);
                lock (_connectionsLock)
                {
                    _activeConnections.Add(task);
                    _activeConnections.RemoveAll(t => t.IsCompleted);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[HTTP-Proxy] Accept error: {ex.Message}");
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        // 低配模式：限制并发连接数
        if (_maxConnections > 0)
        {
            if (Interlocked.Increment(ref _currentConnections) > _maxConnections)
            {
                Interlocked.Decrement(ref _currentConnections);
                try { client.Close(); } catch { }
                return;
            }
        }

        try
        {
            client.NoDelay = true;
            await using var clientStream = client.GetStream();

            // 读取请求头（带超时）
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(HeaderReadTimeout);

            var header = await ReadHttpRequestHeaderAsync(clientStream, headerCts.Token);
            if (header.Header == null || header.Header.Length == 0) return;

            var lines = Encoding.ASCII.GetString(header.Header).Split("\r\n");
            var firstLine = lines[0];
            var parts = firstLine.Split(' ');
            if (parts.Length < 3) return;

            var method = parts[0];
            var target = parts[1];
            var httpVersion = parts[2];

            // 解析 Host 和其他头
            string host = string.Empty;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
            {
                var idx = line.IndexOf(':');
                if (idx > 0)
                {
                    var k = line[..idx].Trim();
                    var v = line[(idx + 1)..].Trim();
                    headers[k] = v;
                    if (k.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        host = v;
                }
            }

            _flowStats.IncrementTotal();

            if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                await HandleConnectTunnelAsync(clientStream, target, header.Leftover, ct);
            }
            else
            {
                await HandleHttpForwardAsync(clientStream, method, target, httpVersion, host, headers, header.Leftover, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[HTTP-Proxy] 客户端错误: {ex.Message}");
        }
        finally
        {
            if (_maxConnections > 0) Interlocked.Decrement(ref _currentConnections);
            try { client.Close(); } catch { }
        }
    }

    /// <summary>
    /// HTTPS CONNECT 隧道 - 让客户端和目标服务器直接建立 TLS
    /// </summary>
    private async Task HandleConnectTunnelAsync(NetworkStream clientStream, string target, byte[] leftover, CancellationToken ct)
    {
        var (host, port) = ParseTarget(target, 443);

        if (string.IsNullOrEmpty(host))
        {
            await WriteErrorAsync(clientStream, "400 Bad Request", ct);
            return;
        }

        try
        {
            // 解析候选 IP，逐个尝试建连（不可达的 IP 自动进黑名单换下一个）
            var candidates = await ResolveCandidatesAsync(host, ct);
            if (candidates.Count == 0)
            {
                Console.WriteLine($"[CONNECT] 无法解析: {host}");
                await WriteErrorAsync(clientStream, "502 Bad Gateway", ct);
                _flowStats.IncrementFailed();
                return;
            }

            using var upstream = await UpstreamConnector.ConnectAsync(
                candidates, port, _allowLocalTargets, _dnsResolver.MarkIpFailed, ct);

            if (upstream == null)
            {
                Console.WriteLine($"[CONNECT] 所有候选 IP 均不可用: {host}:{port}");
                await WriteErrorAsync(clientStream, "502 Bad Gateway", ct);
                _flowStats.IncrementFailed();
                return;
            }

            Console.WriteLine($"[CONNECT] {host}:{port} -> {upstream.RemoteEndPoint}");

            using var upstreamStream = new NetworkStream(upstream, ownsSocket: false);

            // 回复 200 Connection Established
            var okResponse = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\nProxy-Agent: Steam++\r\n\r\n");
            await clientStream.WriteAsync(okResponse, ct);
            await clientStream.FlushAsync(ct);

            _flowStats.IncrementSuccess();

            // 客户端可能把 TLS ClientHello 和 CONNECT 一起发过来，这些已读字节必须转发
            if (leftover.Length > 0)
            {
                await upstreamStream.WriteAsync(leftover, ct);
                await upstreamStream.FlushAsync(ct);
            }

            // 双向转发 - 只有双方都静默超过空闲超时才关闭
            using var idle = new IdleWatchdog(_tunnelIdleTimeout, ct);
            var t1 = TunnelCopyAsync(clientStream, upstreamStream, "C->U", idle);
            var t2 = TunnelCopyAsync(upstreamStream, clientStream, "U->C", idle);
            await Task.WhenAll(t1, t2);
        }
        catch (OperationCanceledException)
        {
            _flowStats.IncrementFailed();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CONNECT] 隧道失败: {host}:{port} - {ex.Message}");
            _flowStats.IncrementFailed();
            try { await WriteErrorAsync(clientStream, "502 Bad Gateway", ct); } catch { }
        }
    }

    private async Task TunnelCopyAsync(NetworkStream from, NetworkStream to, string dir, IdleWatchdog idle)
    {
        var buffer = new byte[_bufferSize];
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
                if (dir == "C->U") _flowStats.AddSent(bytesRead);
                else _flowStats.AddReceived(bytesRead);
            }

            // 一侧读到 EOF：半关闭对端的写方向，另一侧仍可继续收数据
            try { to.Socket.Shutdown(SocketShutdown.Send); } catch { }
        }
        catch (OperationCanceledException) { }
        catch
        {
            // 真正的 IO 错误：结束整条隧道，避免另一方向空等到空闲超时
            idle.Cancel();
        }
    }

    /// <summary>
    /// HTTP 直接转发 - 支持所有 HTTP 方法（GET/POST/PUT/DELETE 等）
    /// </summary>
    private async Task HandleHttpForwardAsync(NetworkStream clientStream, string method, string targetUrl,
        string httpVersion, string host, Dictionary<string, string> headers, byte[] leftover, CancellationToken ct)
    {
        Console.WriteLine($"[HTTP] {method} {targetUrl}");

        try
        {
            // 解析目标 URL
            Uri uri;
            if (!targetUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(host))
                {
                    await WriteErrorAsync(clientStream, "400 Bad Request", ct);
                    return;
                }
                uri = new Uri($"http://{host}{targetUrl}");
            }
            else
            {
                uri = new Uri(targetUrl);
            }

            var targetHost = uri.Host;
            var targetPort = uri.Port;

            var candidates = await ResolveCandidatesAsync(targetHost, ct);
            if (candidates.Count == 0)
            {
                Console.WriteLine($"[HTTP] 无法解析: {targetHost}");
                await WriteErrorAsync(clientStream, "502 Bad Gateway", ct);
                _flowStats.IncrementFailed();
                return;
            }

            using var upstream = await UpstreamConnector.ConnectAsync(
                candidates, targetPort, _allowLocalTargets, _dnsResolver.MarkIpFailed, ct);

            if (upstream == null)
            {
                Console.WriteLine($"[HTTP] 所有候选 IP 均不可用: {targetHost}:{targetPort}");
                await WriteErrorAsync(clientStream, "502 Bad Gateway", ct);
                _flowStats.IncrementFailed();
                return;
            }

            using var upstreamStream = new NetworkStream(upstream, ownsSocket: false);

            // 构建转发请求 - 保留原始方法
            var sb = new StringBuilder();
            var pathAndQuery = uri.AbsolutePath + (uri.Query ?? "");
            if (pathAndQuery.Length == 0) pathAndQuery = "/";
            sb.Append($"{method} {pathAndQuery} {httpVersion}\r\n");

            foreach (var kv in headers)
            {
                if (kv.Key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
                if (kv.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append($"{kv.Key}: {kv.Value}\r\n");
            }
            sb.Append("Connection: close\r\n\r\n");

            var requestBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await upstreamStream.WriteAsync(requestBytes, ct);

            // 与请求头一起读进来的请求体必须补发，否则 POST 会被截断
            if (leftover.Length > 0)
                await upstreamStream.WriteAsync(leftover, ct);

            await upstreamStream.FlushAsync(ct);

            _flowStats.IncrementSuccess();

            // 双向转发（POST 等方法客户端可能继续发送请求体）
            using var idle = new IdleWatchdog(_tunnelIdleTimeout, ct);
            var t1 = TunnelCopyAsync(clientStream, upstreamStream, "C->U", idle);
            var t2 = TunnelCopyAsync(upstreamStream, clientStream, "U->C", idle);
            await Task.WhenAll(t1, t2);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HTTP] 转发失败: {method} {targetUrl} - {ex.Message}");
            _flowStats.IncrementFailed();
            try { await WriteErrorAsync(clientStream, "502 Bad Gateway", ct); } catch { }
        }
    }

    /// <summary>
    /// 解析主机名，返回全部候选 IP（失败时返回空列表）
    /// </summary>
    private async Task<IReadOnlyList<IPAddress>> ResolveCandidatesAsync(string host, CancellationToken ct)
    {
        // 先尝试当 IP 解析
        if (IPAddress.TryParse(host, out var direct))
            return new[] { direct };

        // 用 DNS 解析器
        return await _dnsResolver.ResolveAllAsync(host, ct);
    }

    /// <summary>
    /// 解析 CONNECT / Host 里的 host:port，兼容 IPv6 字面量 [::1]:443
    /// </summary>
    private static (string Host, int Port) ParseTarget(string target, int defaultPort)
    {
        if (target.StartsWith('['))
        {
            var end = target.IndexOf(']');
            if (end > 0)
            {
                var ipv6Host = target[1..end];
                var rest = target[(end + 1)..];
                if (rest.StartsWith(':') && int.TryParse(rest[1..], out var ipv6Port) && ipv6Port is > 0 and <= 65535)
                    return (ipv6Host, ipv6Port);
                return (ipv6Host, defaultPort);
            }
            return (string.Empty, defaultPort);
        }

        var idx = target.LastIndexOf(':');
        if (idx > 0 && int.TryParse(target[(idx + 1)..], out var port) && port is > 0 and <= 65535)
            return (target[..idx], port);

        return (target, defaultPort);
    }

    private static async Task WriteErrorAsync(NetworkStream stream, string status, CancellationToken ct)
    {
        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\n\r\n");
        await stream.WriteAsync(response, ct);
    }

    /// <summary>
    /// 读取 HTTP 请求头直到 \r\n\r\n
    /// 返回头部字节，以及“和头部一起读进缓冲区、但属于请求体”的剩余字节，
    /// 后者必须补发给上游，否则 POST 请求体会被截断。
    /// </summary>
    private static async Task<(byte[]? Header, byte[] Leftover)> ReadHttpRequestHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var ms = new MemoryStream();
        int scanStart = 0; // 上次扫描到的位置（保留前 3 字节用于边界匹配）

        while (ms.Length < MaxHeaderSize)
        {
            int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
            if (bytesRead == 0) break;

            ms.Write(buffer, 0, bytesRead);

            // 在累计缓冲中扫描 \r\n\r\n（只扫新数据附近，处理跨界）
            var bytes = ms.GetBuffer();
            var len = (int)ms.Length;
            var start = Math.Max(0, scanStart - 3);
            for (int i = start; i <= len - 4; i++)
            {
                if (bytes[i] == 0x0D && bytes[i + 1] == 0x0A && bytes[i + 2] == 0x0D && bytes[i + 3] == 0x0A)
                {
                    var headerEnd = i + 4;
                    var header = new byte[headerEnd];
                    Buffer.BlockCopy(bytes, 0, header, 0, headerEnd);

                    var leftover = Array.Empty<byte>();
                    if (len > headerEnd)
                    {
                        leftover = new byte[len - headerEnd];
                        Buffer.BlockCopy(bytes, headerEnd, leftover, 0, leftover.Length);
                    }

                    return (header, leftover);
                }
            }
            scanStart = len;
        }

        return (ms.Length > 0 ? ms.ToArray() : null, Array.Empty<byte>());
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
    }
}
