using System.Text.RegularExpressions;

namespace SteamPP.CLI.Services;

/// <summary>
/// 用户脚本加载器 - 加载并匹配用户脚本到目标网页
/// 支持类似 Tampermonkey 的 UserScript 格式
/// </summary>
public class ScriptLoader
{
    private readonly string _scriptDir;
    private readonly List<LoadedScript> _scripts = new();
    private readonly object _lock = new();

    public ScriptLoader(string scriptDir)
    {
        _scriptDir = scriptDir;
        Directory.CreateDirectory(_scriptDir);
    }

    /// <summary>
    /// 重新加载所有脚本
    /// </summary>
    public int Reload()
    {
        lock (_lock)
        {
            _scripts.Clear();

            if (!Directory.Exists(_scriptDir)) return 0;

            var files = Directory.GetFiles(_scriptDir, "*.js", SearchOption.AllDirectories);
            foreach (var file in files)
            {
                try
                {
                    var content = File.ReadAllText(file);
                    var script = ParseUserScript(content, file);
                    if (script != null)
                        _scripts.Add(script);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ScriptLoader] 加载脚本失败 {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            return _scripts.Count;
        }
    }

    /// <summary>
    /// 获取匹配指定 URL 的所有脚本
    /// </summary>
    public IEnumerable<LoadedScript> GetMatchingScripts(string url)
    {
        var uri = new Uri(url);
        var host = uri.Host;

        foreach (var script in _scripts)
        {
            foreach (var pattern in script.MatchPatterns)
            {
                if (IsDomainMatch(host, pattern))
                {
                    yield return script;
                    break;
                }
            }
        }
    }

    private static bool IsDomainMatch(string host, string pattern)
    {
        if (pattern.StartsWith("*."))
        {
            var suffix = pattern[1..];
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static LoadedScript? ParseUserScript(string content, string filePath)
    {
        var match = Regex.Match(content, @"==UserScript==\s*\n(?<header>[\s\S]*?)\n\s*==/UserScript==");
        if (!match.Success)
            return null;

        var header = match.Groups["header"].Value;

        var name = ExtractHeaderValue(header, "@Name") ?? Path.GetFileNameWithoutExtension(filePath);
        var version = ExtractHeaderValue(header, "@Version") ?? "1.0";
        var description = ExtractHeaderValue(header, "@Description");
        var matchLines = ExtractHeaderMultiValues(header, "@Match");
        var includeLines = ExtractHeaderMultiValues(header, "@Include");

        var patterns = new List<string>();
        foreach (var m in matchLines.Concat(includeLines))
        {
            var domain = ExtractDomainFromMatch(m);
            if (!string.IsNullOrEmpty(domain))
                patterns.Add(domain);
        }

        // 去除 UserScript header
        var scriptContent = Regex.Replace(content, @"==UserScript==[\s\S]*?==/UserScript==\s*", string.Empty);
        scriptContent = scriptContent.Trim();

        return new LoadedScript(name, version, description, patterns, scriptContent);
    }

    private static string? ExtractHeaderValue(string header, string key)
    {
        var match = Regex.Match(header, $@"{key}\s+(.+)");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static IEnumerable<string> ExtractHeaderMultiValues(string header, string key)
    {
        var matches = Regex.Matches(header, $@"{key}\s+(.+)");
        foreach (System.Text.RegularExpressions.Match m in matches)
            yield return m.Groups[1].Value.Trim();
    }

    private static string? ExtractDomainFromMatch(string match)
    {
        var domainMatch = Regex.Match(match, @"//([^/]+)");
        return domainMatch.Success ? domainMatch.Groups[1].Value : null;
    }
}

public record LoadedScript(
    string Name,
    string Version,
    string? Description,
    List<string> MatchPatterns,
    string Content);
