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
    private int _currentConnections;
    private TcpListener? _listener;
    private bool _running;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _activeConnections = new();
    private readonly object _connectionsLock = new();

    // 超时配置
    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private const int MaxHeaderSize = 65536;

    public bool IsRunning => _running;

    public HttpProxyService(string listenIp, int port, DnsResolver dnsResolver, FlowStatisticService flowStats,
        int bufferSize = 81920, int tunnelIdleTimeoutSeconds = 300, int maxConnections = 0)
    {
        _listenIp = listenIp;
        _port = port;
        _dnsResolver = dnsResolver;
        _flowStats = flowStats;
        _bufferSize = bufferSize;
        _tunnelIdleTimeout = TimeSpan.FromSeconds(tunnelIdleTimeoutSeconds);
        _maxConnections = maxConnections;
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
            if (header == null || header.Length == 0) return;

            var lines = Encoding.ASCII.GetString(header).Split("\r\n");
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
                await HandleConnectTunnelAsync(client, clientStream, target, ct);
            }
            else
            {
                await HandleHttpForwardAsync(clientStream, method, target, httpVersion, host, headers, ct);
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
    private async Task HandleConnectTunnelAsync(TcpClient client, NetworkStream clientStream, string target, CancellationToken ct)
    {
        var segments = target.Split(':');
        var host = segments[0];
        var port = segments.Length > 1 && int.TryParse(segments[1], out var p) ? p : 443;

        try
        {
            // 解析目标 IP（失败则尝试当 IP 解析，再失败则报错）
            var resolvedIp = await ResolveHostAsync(host, ct);
            if (resolvedIp == null)
            {
                Console.WriteLine($"[CONNECT] 无法解析: {host}");
                await WriteErrorAsync(clientStream, "502 Bad Gateway", ct);
                _flowStats.IncrementFailed();
                return;
            }

            Console.WriteLine($"[CONNECT] {host}:{port} -> {resolvedIp}");

            using var upstream = new TcpClient();
            upstream.NoDelay = true;

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            await upstream.ConnectAsync(resolvedIp, port, connectCts.Token);

            using var upstreamStream = upstream.GetStream();

            // 回复 200 Connection Established
            var okResponse = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\nProxy-Agent: Steam++\r\n\r\n");
            await clientStream.WriteAsync(okResponse, ct);
            await clientStream.FlushAsync(ct);

            _flowStats.IncrementSuccess();

            // 双向转发 - 等双方都完成才关闭（带空闲超时）
            using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tunnelCts.CancelAfter(_tunnelIdleTimeout);

            var t1 = TunnelCopyAsync(clientStream, upstreamStream, "C->U", tunnelCts.Token);
            var t2 = TunnelCopyAsync(upstreamStream, clientStream, "U->C", tunnelCts.Token);
            await Task.WhenAll(t1, t2);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CONNECT] 隧道失败: {host}:{port} - {ex.Message}");
            // 连接失败时把 IP 加入黑名单，下次换其他 IP
            if (ex is SocketException or TimeoutException or OperationCanceledException)
            {
                var failedIp = await ResolveHostAsync(host, CancellationToken.None);
                if (failedIp != null) _dnsResolver.MarkIpFailed(failedIp);
            }
            _flowStats.IncrementFailed();
            try { await WriteErrorAsync(clientStream, "502 Bad Gateway", ct); } catch { }
        }
    }

    private async Task TunnelCopyAsync(NetworkStream from, NetworkStream to, string dir, CancellationToken ct)
    {
        var buffer = new byte[_bufferSize];
        try
        {
            int bytesRead;
            while ((bytesRead = await from.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                await to.WriteAsync(buffer, 0, bytesRead, ct);
                await to.FlushAsync(ct);
                if (dir == "C->U") _flowStats.AddSent(bytesRead);
                else _flowStats.AddReceived(bytesRead);
            }
        }
        catch when (!ct.IsCancellationRequested) { }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// HTTP 直接转发 - 支持所有 HTTP 方法（GET/POST/PUT/DELETE 等）
    /// </summary>
    private async Task HandleHttpForwardAsync(NetworkStream clientStream, string method, string targetUrl,
        string httpVersion, string host, Dictionary<string, string> headers, CancellationToken ct)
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

            var resolvedIp = await ResolveHostAsync(targetHost, ct);
            if (resolvedIp == null)
            {
                Console.WriteLine($"[HTTP] 无法解析: {targetHost}");
                await WriteErrorAsync(clientStream, "502 Bad Gateway", ct);
                _flowStats.IncrementFailed();
                return;
            }

            using var upstream = new TcpClient();
            upstream.NoDelay = true;

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            await upstream.ConnectAsync(resolvedIp, targetPort, connectCts.Token);

            using var upstreamStream = upstream.GetStream();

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
            await upstreamStream.FlushAsync(ct);

            _flowStats.IncrementSuccess();

            // 双向转发（POST 等方法客户端可能继续发送请求体）
            using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tunnelCts.CancelAfter(_tunnelIdleTimeout);

            var t1 = TunnelCopyAsync(clientStream, upstreamStream, "C->U", tunnelCts.Token);
            var t2 = TunnelCopyAsync(upstreamStream, clientStream, "U->C", tunnelCts.Token);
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
    /// 解析主机名 - 失败时尝试当 IP 解析，都失败返回 null
    /// </summary>
    private async Task<IPAddress?> ResolveHostAsync(string host, CancellationToken ct)
    {
        // 先尝试当 IP 解析
        if (IPAddress.TryParse(host, out var direct))
            return direct;

        // 用 DNS 解析器
        return await _dnsResolver.ResolveAsync(host, ct);
    }

    private static async Task WriteErrorAsync(NetworkStream stream, string status, CancellationToken ct)
    {
        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\n\r\n");
        await stream.WriteAsync(response, ct);
    }

    /// <summary>
    /// 读取 HTTP 请求头直到 \r\n\r\n
    /// 使用 MemoryStream.GetBuffer 避免重复拷贝，只扫描新读取区域附近
    /// </summary>
    private static async Task<byte[]?> ReadHttpRequestHeaderAsync(NetworkStream stream, CancellationToken ct)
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
                    return ms.ToArray();
            }
            scanStart = len;
        }

        return ms.Length > 0 ? ms.ToArray() : null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
    }
}
