using System.Net;
using System.Text.Json;
using SteamPP.CLI.Models;

namespace SteamPP.CLI.Services;

/// <summary>
/// 配置加载 / 保存
/// </summary>
public static class ConfigManager
{
    public static readonly string DefaultConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SteamPP",
        "config.json");

    /// <summary>
    /// 机器级配置目录（Windows 服务使用，%ProgramData%\SteamPP）
    /// </summary>
    public static string MachineConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "SteamPP");

    public static ProxyConfig Load(string? configPath = null)
    {
        var path = configPath ?? DefaultConfigPath;

        if (!File.Exists(path))
        {
            var config = CreateDefault();
            Save(config, path);
            Console.WriteLine($"[Config] 配置文件不存在，已生成默认配置: {path}");
            return config;
        }

        try
        {
            var json = File.ReadAllText(path);
            var config = JsonSerializer.Deserialize<ProxyConfig>(json, ProxyConfig.JsonOptions);
            return config ?? CreateDefault();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Config] 配置文件读取失败: {ex.Message}，使用默认配置");
            return CreateDefault();
        }
    }

    public static void Save(ProxyConfig config, string? configPath = null)
    {
        var path = configPath ?? DefaultConfigPath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(config, ProxyConfig.JsonOptions);
        File.WriteAllText(path, json);
    }

    public static ProxyConfig CreateDefault()
    {
        return new ProxyConfig
        {
            ListenIp = "127.0.0.1",
            HttpProxyPort = 26501,
            HttpPort = 26502,
            HttpsPort = 26503,
            Mode = "proxy",
            EnableHttpToHttps = true,
            EnableDoh = true,
            DohServers = new List<string>
            {
                "https://dns.google/dns-query",
                "https://cloudflare-dns.com/dns-query"
            },
            DomainMappings = new List<DomainMapping>
            {
                new() { Domain = "store.steampowered.com", TargetIp = "", Notes = "Steam 商店" },
                new() { Domain = "steamcommunity.com", TargetIp = "", Notes = "Steam 社区" },
                new() { Domain = "github.com", TargetIp = "", Notes = "GitHub" },
                new() { Domain = "cdnjs.cloudflare.com", TargetIp = "", Notes = "Cloudflare CDN" },
            },
            ScriptDir = "scripts",
            EnableScripts = false,
            CertDir = "certs",
            LogLevel = "info",
            UpstreamProxy = null,
            AllowLocalTargets = false
        };
    }
}
