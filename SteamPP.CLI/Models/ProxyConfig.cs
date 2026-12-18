using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamPP.CLI.Models;

/// <summary>
/// 加速器配置
/// </summary>
public class ProxyConfig
{
    /// <summary>
    /// 代理监听 IP
    /// </summary>
    [JsonPropertyName("listen_ip")]
    public string ListenIp { get; set; } = "127.0.0.1";

    /// <summary>
    /// HTTP 代理端口（系统代理模式）
    /// </summary>
    [JsonPropertyName("http_proxy_port")]
    public int HttpProxyPort { get; set; } = 26501;

    /// <summary>
    /// HTTP 反向代理端口
    /// </summary>
    [JsonPropertyName("http_port")]
    public int HttpPort { get; set; } = 26502;

    /// <summary>
    /// HTTPS 反向代理端口
    /// </summary>
    [JsonPropertyName("https_port")]
    public int HttpsPort { get; set; } = 26503;

    /// <summary>
    /// 代理模式: proxy（系统代理）/ reverse（反向代理）
    /// </summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "proxy";

    /// <summary>
    /// 启用 HTTP 自动转发到 HTTPS
    /// </summary>
    [JsonPropertyName("enable_http_to_https")]
    public bool EnableHttpToHttps { get; set; } = true;

    /// <summary>
    /// 启用 DNS over HTTPS
    /// </summary>
    [JsonPropertyName("enable_doh")]
    public bool EnableDoh { get; set; } = true;

    /// <summary>
    /// DoH 服务器地址
    /// </summary>
    [JsonPropertyName("doh_servers")]
    public List<string> DohServers { get; set; } = new()
    {
        "https://dns.google/dns-query",
        "https://cloudflare-dns.com/dns-query",
        "https://dns.quad9.net/dns-query"
    };

    /// <summary>
    /// 加速域名列表（域名 -> 加速 IP）
    /// </summary>
    [JsonPropertyName("domain_mappings")]
    public List<DomainMapping> DomainMappings { get; set; } = new();

    /// <summary>
    /// 用户脚本目录
    /// </summary>
    [JsonPropertyName("script_dir")]
    public string ScriptDir { get; set; } = "scripts";

    /// <summary>
    /// 启用用户脚本注入
    /// </summary>
    [JsonPropertyName("enable_scripts")]
    public bool EnableScripts { get; set; } = false;

    /// <summary>
    /// 证书存储目录
    /// </summary>
    [JsonPropertyName("cert_dir")]
    public string CertDir { get; set; } = "certs";

    /// <summary>
    /// 日志级别: trace/debug/info/warn/error
    /// </summary>
    [JsonPropertyName("log_level")]
    public string LogLevel { get; set; } = "info";

    /// <summary>
    /// 二级代理（可选，用于链式代理）
    /// </summary>
    [JsonPropertyName("upstream_proxy")]
    public UpstreamProxyConfig? UpstreamProxy { get; set; }

    /// <summary>
    /// 低配模式（2核2G 服务器优化）
    /// 禁用 DoH/脚本/流量统计/反代，缩短超时，减少日志
    /// </summary>
    [JsonPropertyName("low_spec_mode")]
    public bool LowSpecMode { get; set; } = false;

    /// <summary>
    /// 最大并发连接数（0 = 不限制）
    /// </summary>
    [JsonPropertyName("max_connections")]
    public int MaxConnections { get; set; } = 0;

    /// <summary>
    /// 隧道空闲超时（秒）
    /// </summary>
    [JsonPropertyName("tunnel_idle_timeout_seconds")]
    public int TunnelIdleTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// 隧道缓冲区大小（字节）
    /// </summary>
    [JsonPropertyName("tunnel_buffer_size")]
    public int TunnelBufferSize { get; set; } = 81920;

    /// <summary>
    /// 允许代理连接本机 / 链路本地地址（默认关闭，防止被当作访问云元数据的跳板）
    /// </summary>
    [JsonPropertyName("allow_local_targets")]
    public bool AllowLocalTargets { get; set; } = false;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
}

public class DomainMapping
{
    [JsonPropertyName("domain")]
    public string Domain { get; set; } = string.Empty;

    [JsonPropertyName("target_ip")]
    public string? TargetIp { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}

public class UpstreamProxyConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "http"; // http / socks5

    [JsonPropertyName("host")]
    public string Host { get; set; } = string.Empty;

    [JsonPropertyName("port")]
    public int Port { get; set; } = 0;

    [JsonPropertyName("username")]
    public string? Username { get; set; }

    [JsonPropertyName("password")]
    public string? Password { get; set; }
}
