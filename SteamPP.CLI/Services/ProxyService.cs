using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SteamPP.CLI.Models;

namespace SteamPP.CLI.Services;

/// <summary>
/// 核心反向代理服务 - 基于 ASP.NET Core
/// </summary>
public class ProxyService : IAsyncDisposable
{
    private readonly ProxyConfig _config;
    private readonly CertificateManager _certManager;
    private readonly DnsResolver _dnsResolver;
    private readonly ScriptLoader? _scriptLoader;
    private readonly FlowStatisticService _flowStats;
    private WebApplication? _app;
    private HttpProxyService? _httpProxy;
    private bool _running;
    private readonly CancellationTokenSource _cts = new();

    public bool IsRunning => _running;
    public FlowStatisticService FlowStats => _flowStats;

    public ProxyService(
        ProxyConfig config,
        CertificateManager certManager,
        DnsResolver dnsResolver,
        FlowStatisticService flowStats,
        ScriptLoader? scriptLoader = null)
    {
        _config = config;
        _certManager = certManager;
        _dnsResolver = dnsResolver;
        _flowStats = flowStats;
        _scriptLoader = scriptLoader;
    }

    public async Task StartAsync()
    {
        if (_running)
        {
            Console.WriteLine("[Proxy] 代理服务已在运行中");
            return;
        }

        Console.WriteLine("[Proxy] 正在初始化代理服务...");

        try
        {
            if (_config.Mode == "reverse" || _config.EnableHttpToHttps)
            {
                var (rootCert, _) = _certManager.GetOrCreateRootCertificate();
                Console.WriteLine($"[Proxy] 根证书已准备: CN={rootCert.Subject}, 有效期至={rootCert.NotAfter:yyyy-MM-dd}");
            }

            foreach (var mapping in _config.DomainMappings)
            {
                if (!string.IsNullOrEmpty(mapping.TargetIp))
                    _dnsResolver.AddDomainOverride(mapping.Domain, mapping.TargetIp);
            }

            if (_config.EnableScripts && _scriptLoader != null)
            {
                var count = _scriptLoader.Reload();
                Console.WriteLine($"[Proxy] 已加载 {count} 个用户脚本");
            }

            _app = BuildWebApp();
            await _app.StartAsync(_cts.Token);

            // proxy 模式下，用原生 TCP 代理处理 CONNECT 隧道
            if (_config.Mode == "proxy")
            {
                _httpProxy = new HttpProxyService(
                    _config.ListenIp,
                    _config.HttpProxyPort,
                    _dnsResolver,
                    _flowStats,
                    _config.TunnelBufferSize,
                    _config.TunnelIdleTimeoutSeconds,
                    _config.MaxConnections);
                await _httpProxy.StartAsync();
            }

            _running = true;
            PrintStartupInfo();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Proxy] 启动失败: {ex.Message}");
            await CleanupAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        if (!_running)
        {
            Console.WriteLine("[Proxy] 代理服务未运行");
            return;
        }

        Console.WriteLine("[Proxy] 正在停止代理服务...");
        _cts.Cancel();
        await CleanupAsync();
        Console.WriteLine("[Proxy] 代理服务已停止");
    }

    private async Task CleanupAsync()
    {
        if (_app != null)
        {
            try
            {
                await _app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                await _app.DisposeAsync();
            }
            catch { }
            _app = null;
        }
        _running = false;
    }

    private WebApplication BuildWebApp()
    {
        var builder = WebApplication.CreateBuilder();

        builder.Logging.ClearProviders();
        builder.Logging.AddConsole();
        builder.Logging.SetMinimumLevel(ParseLogLevel(_config.LogLevel));

        builder.Services.AddSingleton(_dnsResolver);
        builder.Services.AddSingleton(_flowStats);
        if (_scriptLoader != null)
            builder.Services.AddSingleton(_scriptLoader);

        builder.Services.AddHttpClient("proxy-client", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(60);
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                return new SocketsHttpHandler
                {
                    MaxConnectionsPerServer = 100,
                    EnableMultipleHttp2Connections = true,
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = (_, _, _, _) => true
                    }
                };
            });

        builder.WebHost.UseKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = null;

            // 注意：proxy 模式下 HttpProxyPort 由原生 HttpProxyService 监听（支持 CONNECT 隧道）
            // Kestrel 只负责反代端口（26502/26503）

            options.Listen(IPAddress.Parse(_config.ListenIp), _config.HttpPort);
            Console.WriteLine($"[Proxy] HTTP 反代监听: {_config.ListenIp}:{_config.HttpPort}");

            options.Listen(IPAddress.Parse(_config.ListenIp), _config.HttpsPort, listenOptions =>
            {
                listenOptions.UseHttps(httpsOptions =>
                {
                    httpsOptions.ServerCertificateSelector = (context, domain) =>
                    {
                        // 使用 SNI 域名，如果为空则生成一个通用证书
                        var certDomain = !string.IsNullOrEmpty(domain) ? domain : "localhost";
                        return _certManager.GetOrCreateDomainCertificate(certDomain);
                    };
                });
            });
            Console.WriteLine($"[Proxy] HTTPS 反代监听: {_config.ListenIp}:{_config.HttpsPort}");
        });

        var app = builder.Build();

        // 请求日志
        app.Use(async (context, next) =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _flowStats.IncrementTotal();
            try
            {
                await next.Invoke(context);
                _flowStats.IncrementSuccess();
            }
            catch (Exception ex)
            {
                _flowStats.IncrementFailed();
                if (!context.Response.HasStarted)
                    await context.Response.WriteAsync($"SteamPP 错误: {ex.Message}");
            }
            finally
            {
                sw.Stop();
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {context.Request.Method} {GetRequestUrl(context.Request)} -> {context.Response.StatusCode} ({sw.ElapsedMilliseconds}ms)");
            }
        });

        // 路由处理
        if (_config.Mode == "proxy")
        {
            app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                if (context.Request.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                    await HandleConnectAsync(context);
                else
                    await ForwardHttpRequestAsync(context);
            });
        }
        else
        {
            app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                await ForwardHttpRequestAsync(context);
            });
        }

        return app;
    }

    private static string GetRequestUrl(HttpRequest request)
    {
        if (request.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            return request.Path;

        var scheme = request.Scheme;
        var host = request.Host.Value;
        var path = request.Path;
        var query = request.QueryString.Value ?? "";
        return $"{scheme}://{host}{path}{query}";
    }

    private async Task HandleConnectAsync(HttpContext context)
    {
        // 在 Kestrel 的 HTTPS 监听中，CONNECT 不会走这里
        // 这个方法主要用于纯 HTTP 代理模式下的 CONNECT 处理
        // 但 Kestrel 不直接支持 HTTP CONNECT 隧道，这里仅返回一个占位响应
        Console.WriteLine($"[CONNECT] {context.Request.Path}");
        context.Response.StatusCode = 200;
        await context.Response.WriteAsync("Connection Established");
    }

    private async Task ForwardHttpRequestAsync(HttpContext context)
    {
        var originalUrl = GetRequestUrl(context.Request);
        var targetUrl = BuildTargetUrl(context);

        Console.WriteLine($"[HTTP] {context.Request.Method} {originalUrl} -> {targetUrl}");

        var clientFactory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
        using var client = clientFactory.CreateClient("proxy-client");

        using var requestMessage = new HttpRequestMessage(
            new HttpMethod(context.Request.Method),
            targetUrl);

        var hopByHopHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Host", "Proxy-Connection", "Connection", "Transfer-Encoding", "Upgrade"
        };

        foreach (var header in context.Request.Headers)
        {
            if (!hopByHopHeaders.Contains(header.Key) &&
                !header.Key.StartsWith("X-Proxy", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var value in header.Value)
                {
                    requestMessage.Headers.TryAddWithoutValidation(header.Key, value);
                }
            }
        }

        requestMessage.Headers.TryAddWithoutValidation("X-Forwarded-For", context.Connection.RemoteIpAddress?.ToString());
        requestMessage.Headers.TryAddWithoutValidation("X-Forwarded-Proto", context.Request.Scheme);

        // 读取请求体
        byte[] requestBody = Array.Empty<byte>();
        if (context.Request.ContentLength > 0 || context.Request.Body != null)
        {
            using var ms = new MemoryStream();
            await context.Request.Body.CopyToAsync(ms);
            requestBody = ms.ToArray();
        }

        if (requestBody.Length > 0)
        {
            requestMessage.Content = new ByteArrayContent(requestBody);
            if (!string.IsNullOrEmpty(context.Request.ContentType))
            {
                try
                {
                    requestMessage.Content.Headers.ContentType =
                        System.Net.Http.Headers.MediaTypeHeaderValue.Parse(context.Request.ContentType);
                }
                catch { }
            }
        }

        try
        {
            using var response = await client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead);

            context.Response.StatusCode = (int)response.StatusCode;

            // 响应头
            foreach (var header in response.Headers)
            {
                if (!IsHopByHop(header.Key))
                    context.Response.Headers.Append(header.Key, header.Value.ToArray());
            }
            foreach (var header in response.Content.Headers)
            {
                if (!IsHopByHop(header.Key))
                    context.Response.Headers.Append(header.Key, header.Value.ToArray());
            }

            using var responseStream = await response.Content.ReadAsStreamAsync();
            var contentType = context.Response.ContentType ?? "";

            if (_scriptLoader != null && _config.EnableScripts && contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                using var buffer = new MemoryStream();
                await responseStream.CopyToAsync(buffer);
                var html = Encoding.UTF8.GetString(buffer.ToArray());
                var modifiedHtml = InjectScripts(originalUrl, html);
                var modifiedBytes = Encoding.UTF8.GetBytes(modifiedHtml);

                context.Response.ContentLength = modifiedBytes.Length;
                _flowStats.AddReceived(modifiedBytes.Length);
                await context.Response.Body.WriteAsync(modifiedBytes);
            }
            else
            {
                long totalBytes = 0;
                var buffer = new byte[81920];
                int bytesRead;
                while ((bytesRead = await responseStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await context.Response.Body.WriteAsync(buffer, 0, bytesRead);
                    totalBytes += bytesRead;
                }
                _flowStats.AddReceived(totalBytes);
            }
        }
        catch (HttpRequestException ex)
        {
            Console.WriteLine($"[Error] 上游请求失败: {ex.Message}");
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 502;
                await context.Response.WriteAsync($"Bad Gateway: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Error] 代理错误: {ex.Message}");
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 500;
                await context.Response.WriteAsync($"SteamPP Error: {ex.Message}");
            }
        }
    }

    private static bool IsHopByHop(string name)
    {
        return name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Connection", StringComparison.OrdinalIgnoreCase);
    }

    private string BuildTargetUrl(HttpContext context)
    {
        var url = GetRequestUrl(context.Request);

        if (_config.Mode == "reverse")
        {
            var host = context.Request.Host.Host;
            foreach (var mapping in _config.DomainMappings)
            {
                if (mapping.Domain.Equals(host, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(mapping.TargetIp))
                {
                    url = url.Replace(host, mapping.TargetIp);
                    break;
                }
            }
        }

        return url;
    }

    private string InjectScripts(string url, string html)
    {
        var scripts = _scriptLoader!.GetMatchingScripts(url).ToList();
        if (scripts.Count == 0) return html;

        var sb = new StringBuilder();
        foreach (var script in scripts)
        {
            sb.AppendLine($"<!-- Steam++ Script: {script.Name} v{script.Version} -->");
            sb.AppendLine("<script>");
            sb.AppendLine(script.Content);
            sb.AppendLine("</script>");
        }

        var bodyClose = html.IndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (bodyClose > 0)
            return html.Insert(bodyClose, sb.ToString());

        return html + sb.ToString();
    }

    private LogLevel ParseLogLevel(string level)
    {
        return level.ToLower() switch
        {
            "trace" => LogLevel.Trace,
            "debug" => LogLevel.Debug,
            "info" => LogLevel.Information,
            "warn" => LogLevel.Warning,
            "error" => LogLevel.Error,
            _ => LogLevel.Information
        };
    }

    private void PrintStartupInfo()
    {
        Console.WriteLine();
        Console.WriteLine("╔══════════════════════════════════════════╗");
        Console.WriteLine("║     Steam++ Accelerator CLI 已启动        ║");
        Console.WriteLine("╠══════════════════════════════════════════╣");
        Console.WriteLine($"║  运行模式:   {_config.Mode.ToUpper()}");
        Console.WriteLine($"║  HTTP 端口:  {_config.HttpProxyPort} / {_config.HttpPort}");
        Console.WriteLine($"║  HTTPS 端口: {_config.HttpsPort}");
        Console.WriteLine($"║  域名映射:   {_config.DomainMappings.Count}");
        Console.WriteLine($"║  DoH 解析:   {(_config.EnableDoh ? "启用" : "禁用")}");
        Console.WriteLine($"║  用户脚本:   {(_config.EnableScripts ? "启用" : "禁用")}");
        Console.WriteLine("╠══════════════════════════════════════════╣");
        Console.WriteLine("║  Ctrl+C 停止代理                           ║");
        Console.WriteLine("╚══════════════════════════════════════════╝");
        Console.WriteLine();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
    }
}
