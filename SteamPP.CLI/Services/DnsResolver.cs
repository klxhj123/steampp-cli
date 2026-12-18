using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace SteamPP.CLI.Services;

/// <summary>
/// DNS 解析服务 - 支持 DoH + 内置加速 IP 池 + 本地覆盖
/// </summary>
public class DnsResolver
{
    private readonly HttpClient _httpClient;
    private readonly List<string> _dohServers;
    private readonly ConcurrentDictionary<string, string> _domainOverrides = new();
    private readonly ConcurrentDictionary<string, (IPAddress[] Addresses, DateTime Expires)> _cache = new();
    private readonly ConcurrentDictionary<string, DateTime> _failedIps = new(); // 失败 IP 黑名单
    private readonly TimeSpan _cacheTtl = TimeSpan.FromMinutes(10);
    private readonly TimeSpan _failureBlacklistTtl = TimeSpan.FromMinutes(2); // 失败 IP 黑名单 2 分钟
    private readonly bool _useBuiltinAccelPool;
    private readonly bool _enableDoh;

    public DnsResolver(HttpClient httpClient, List<string>? dohServers = null,
        bool enableDoh = true, bool useBuiltinAccelPool = true)
    {
        _httpClient = httpClient;
        _dohServers = dohServers ?? new List<string>
        {
            "https://dns.google/dns-query",
            "https://cloudflare-dns.com/dns-query"
        };
        _enableDoh = enableDoh;
        _useBuiltinAccelPool = useBuiltinAccelPool;
    }

    /// <summary>
    /// 标记某 IP 失败（加入黑名单 2 分钟），并让包含该 IP 的缓存立即失效，
    /// 否则故障转移要等 10 分钟缓存过期才生效。
    /// </summary>
    public void MarkIpFailed(IPAddress ip)
    {
        _failedIps[ip.ToString()] = DateTime.UtcNow.Add(_failureBlacklistTtl);

        foreach (var (domain, entry) in _cache)
        {
            if (entry.Addresses.Contains(ip))
                _cache.TryRemove(domain, out _);
        }
    }

    private bool IsBlacklisted(IPAddress ip)
    {
        if (_failedIps.TryGetValue(ip.ToString(), out var expires))
        {
            if (expires > DateTime.UtcNow) return true;
            _failedIps.TryRemove(ip.ToString(), out _);
        }
        return false;
    }

    public void AddDomainOverride(string domain, string ip)
    {
        _domainOverrides[domain.ToLowerInvariant()] = ip;
        _cache.TryRemove(domain, out _);
    }

    /// <summary>
    /// 解析域名，返回按优先级排序的全部候选 IP（跳过黑名单）。
    /// 加速池全部失效时不再退回已知失败 IP，而是回落到 DoH / 系统 DNS。
    /// </summary>
    public async Task<IReadOnlyList<IPAddress>> ResolveAllAsync(string domain, CancellationToken cancellationToken = default)
    {
        domain = domain.ToLowerInvariant();

        if (_domainOverrides.TryGetValue(domain, out var overrideIp))
        {
            if (IPAddress.TryParse(overrideIp, out var addr))
                return new[] { addr };
        }

        if (_cache.TryGetValue(domain, out var cached) && cached.Expires > DateTime.UtcNow)
        {
            var usable = FilterBlacklisted(cached.Addresses);
            if (usable.Length > 0)
                return usable;

            _cache.TryRemove(domain, out _);
        }

        if (_useBuiltinAccelPool && _builtinPool.TryGetValue(domain, out var accelIps) && accelIps.Length > 0)
        {
            // 故障转移：只返回不在黑名单里的 IP
            var healthy = FilterBlacklisted(accelIps);
            if (healthy.Length > 0)
            {
                _cache[domain] = (healthy, DateTime.UtcNow.Add(_cacheTtl));
                return healthy;
            }
        }

        if (_enableDoh)
        {
            try
            {
                var result = await ResolveViaDohAsync(domain, cancellationToken);
                if (result != null && result.Length > 0)
                {
                    _cache[domain] = (result, DateTime.UtcNow.Add(_cacheTtl));
                    return result;
                }
            }
            catch { }
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(domain, cancellationToken);
            if (addresses.Length > 0)
            {
                _cache[domain] = (addresses, DateTime.UtcNow.Add(_cacheTtl));
                return addresses;
            }
        }
        catch { }

        return Array.Empty<IPAddress>();
    }

    private IPAddress[] FilterBlacklisted(IPAddress[] addresses)
        => addresses.Where(ip => !IsBlacklisted(ip)).ToArray();

    private async Task<IPAddress[]?> ResolveViaDohAsync(string domain, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(4));

        foreach (var server in _dohServers)
        {
            try
            {
                var url = $"{server}?name={domain}&type=A";
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("Accept", "application/dns-json");

                var response = await _httpClient.SendAsync(request, cts.Token);
                if (!response.IsSuccessStatusCode) continue;

                var json = await response.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);

                var answers = doc.RootElement.TryGetProperty("Answer", out var answerArr)
                    ? answerArr : default;

                if (answers.ValueKind != JsonValueKind.Array) continue;

                var ips = new List<IPAddress>();
                foreach (var ans in answers.EnumerateArray())
                {
                    if (ans.TryGetProperty("type", out var type) &&
                        type.GetInt32() == 1 &&
                        ans.TryGetProperty("data", out var data) &&
                        IPAddress.TryParse(data.GetString(), out var ip))
                    {
                        ips.Add(ip);
                    }
                }

                if (ips.Count > 0) return ips.ToArray();
            }
            catch { }
        }

        return null;
    }

    /// <summary>
    /// 获取内置加速池（供 accel 命令使用）
    /// </summary>
    public static IReadOnlyDictionary<string, IPAddress[]> GetBuiltinAccelPool() => _builtinPool;

    /// <summary>
    /// 内置加速 IP 池 - 来自 FastGithub 等社区项目的公共加速节点
    /// </summary>
    private static readonly IReadOnlyDictionary<string, IPAddress[]> _builtinPool =
        new Dictionary<string, IPAddress[]>
        {
            ["github.com"] = ParseIps("20.205.243.166", "140.82.112.4", "140.82.113.4", "140.82.121.4", "13.114.40.48", "52.69.146.43", "13.114.40.112"),
            ["www.github.com"] = ParseIps("20.205.243.166", "140.82.112.4", "13.114.40.112"),
            ["api.github.com"] = ParseIps("20.205.243.166", "140.82.112.6", "13.114.40.52", "52.69.146.43", "54.231.114.184", "20.205.243.164"),
            ["raw.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.114.4", "13.114.40.52", "52.69.146.43", "54.231.114.184", "20.205.243.164"),
            ["gist.github.com"] = ParseIps("20.205.243.166", "140.82.112.4"),
            ["gist.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.114.4", "13.114.40.52"),
            ["codeload.github.com"] = ParseIps("20.205.243.166", "140.82.112.4"),
            ["objects.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.114.4", "13.114.40.52", "52.69.146.43", "54.231.114.184", "20.205.243.164"),
            ["media.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.114.4", "13.114.40.52"),
            ["avatars.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.114.4", "13.114.40.52", "52.69.146.43", "54.231.114.184", "20.205.243.164"),
            ["user-images.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.114.4", "13.114.40.52"),
            ["cloud.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.114.4", "13.114.40.52"),
            ["uploads.github.com"] = ParseIps("20.205.243.166", "140.82.112.4"),
            ["packages.githubusercontent.com"] = ParseIps("20.205.243.166", "140.82.112.4"),
            ["npm.pkg.github.com"] = ParseIps("20.205.243.166", "140.82.112.4"),

            ["registry.npmjs.org"] = ParseIps("104.16.26.35", "104.16.27.35"),

            ["store.steampowered.com"] = ParseIps("23.45.137.89", "104.96.222.14", "185.25.180.33", "23.22.173.20", "107.154.104.34"),
            ["steamcommunity.com"] = ParseIps("23.45.137.89", "104.96.222.14", "107.154.104.34", "185.25.180.33"),
            ["help.steampowered.com"] = ParseIps("23.45.137.89", "104.96.222.14", "107.154.104.34"),
            ["api.steampowered.com"] = ParseIps("23.45.137.89", "104.96.222.14", "107.154.104.34"),
            ["steamcdn-a.akamaihd.net"] = ParseIps("23.45.137.89", "104.96.222.14", "107.154.104.34", "185.25.180.33"),
            ["cdn.cloudflare.net"] = ParseIps("104.16.132.229", "104.16.133.229", "104.16.134.229"),

            ["production.cloudflare.docker.com"] = ParseIps("104.16.132.229", "104.16.133.229"),

            ["gitee.com"] = ParseIps("180.97.125.228", "180.97.125.227"),
            ["www.gitee.com"] = ParseIps("180.97.125.228", "180.97.125.227"),
        };

        private static IPAddress[] ParseIps(params string[] ips)
        {
            var list = new List<IPAddress>(ips.Length);
            foreach (var ip in ips)
            {
                if (IPAddress.TryParse(ip, out var addr))
                    list.Add(addr);
            }
            return list.ToArray();
        }
    }
