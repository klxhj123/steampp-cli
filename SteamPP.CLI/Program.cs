using System.CommandLine;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using SteamPP.CLI.Models;
using SteamPP.CLI.Services;

namespace SteamPP.CLI;

public static class Program
{
    private static ProxyService? _proxyService;
    private static Socks5ProxyService? _socks5Service;
    private static CancellationTokenSource? _mainCts;
    private static HttpClient? _httpClient;

    public static async Task<int> Main(string[] args)
    {
        // === 没有任何参数时（双击运行），直接启动代理 ===
        if (args.Length == 0)
        {
            ShowWelcome();
            Console.WriteLine("直接启动代理（用 Ctrl+C 停止）...");
            Console.WriteLine();
#if STEAMPP_SERVER
            return await HandleStartImpl(configPath: null, mode: null, port: null,
                noScript: false, noSocks: false, socks5Port: 1080, lowSpec: true);
#else
            return await HandleStartImpl(configPath: null, mode: null, port: null, noScript: false, noSocks: false, socks5Port: 1080);
#endif
        }

        var rootCommand = BuildRootCommand();
        return await rootCommand.InvokeAsync(args);
    }

    private static void ShowWelcome()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine();
        Console.WriteLine("╔═══════════════════════════════════════════════════╗");
        Console.WriteLine("║       Steam++ Accelerator CLI  —  GitHub/Steam    ║");
#if STEAMPP_SERVER
        Console.WriteLine("║              加速器 v1.0  ·  Server 版            ║");
#else
        Console.WriteLine("║                    加速器 v1.0                    ║");
#endif
        Console.WriteLine("╠═══════════════════════════════════════════════════╣");
        Console.WriteLine("║  内置加速 IP 池 · SOCKS5 · DoH · 用户脚本         ║");
        Console.WriteLine("╚═══════════════════════════════════════════════════╝");
        Console.ResetColor();
        Console.WriteLine();

        var runningPid = ProcessManager.GetRunningPid();
        if (runningPid != null)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"  ● 代理运行中 (PID={runningPid})");
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  ○ 代理未启动");
            Console.ResetColor();
        }
        Console.WriteLine();

        Console.WriteLine("常用命令:");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine("  steampp start               启动代理（前台运行，Ctrl+C 停止）");
        Console.WriteLine("  steampp start -p 26501      指定端口启动");
        Console.WriteLine("  steampp stop                停止代理");
        Console.WriteLine("  steampp status              查看状态");
        Console.WriteLine("  steampp accel list          查看内置加速 IP 池");
        Console.WriteLine("  steampp accel test github   测试域名/IP 延迟");
        Console.WriteLine("  steampp setup all           配置 git/npm/apt/pip 走代理");
        Console.WriteLine("  steampp cert install        安装根证书到系统信任");
#if STEAMPP_SERVER
        Console.WriteLine("  steampp service install     安装为 Windows 服务（开机自启）");
        Console.WriteLine("  steampp service start       启动服务");
        Console.WriteLine("  steampp service status      查看服务状态");
#endif
        Console.ResetColor();
        Console.WriteLine();
        Console.WriteLine("示例:");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("  steampp start                       # 启动代理（HTTP:26501 HTTPS:26503 SOCKS5:1080）");
        Console.WriteLine("  steampp setup git                   # 配置 git 走代理");
        Console.WriteLine("  git clone git@github.com:xxx.git    # SSH clone 走 SOCKS5 加速");
        Console.ResetColor();
        Console.WriteLine();
    }

    // ============================================================
    // Root Command 构建
    // ============================================================

    private static RootCommand BuildRootCommand()
    {
        var rootCommand = new RootCommand("Steam++ Accelerator CLI - GitHub/Steam 加速器");

        // === start ===
        var startCommand = new Command("start", "启动代理服务（前台运行，Ctrl+C 停止）");
        var configOpt = new Option<string?>(new[] { "-c", "--config" }, () => null, "配置文件路径");
        var modeOpt = new Option<string?>(new[] { "-m", "--mode" }, () => null, "模式: proxy / reverse");
        var portOpt = new Option<int?>(new[] { "-p", "--port" }, () => null, "HTTP 代理端口");
        var noScriptOpt = new Option<bool>("--no-script", () => false, "禁用用户脚本");
        var noSocksOpt = new Option<bool>("--no-socks5", () => false, "禁用 SOCKS5 代理");
        var socks5PortOpt = new Option<int>("--socks5-port", () => 1080, "SOCKS5 代理端口（SSH/git 使用）");
        var lowSpecOpt = new Option<bool>("--low-spec", () => false, "低配模式（2核2G 服务器，省资源）");
        startCommand.AddOption(configOpt);
        startCommand.AddOption(modeOpt);
        startCommand.AddOption(portOpt);
        startCommand.AddOption(noScriptOpt);
        startCommand.AddOption(noSocksOpt);
        startCommand.AddOption(socks5PortOpt);
        startCommand.AddOption(lowSpecOpt);
        startCommand.SetHandler(HandleStart, configOpt, modeOpt, portOpt, noScriptOpt, noSocksOpt, socks5PortOpt, lowSpecOpt);
        rootCommand.AddCommand(startCommand);

        // === stop ===
        var stopCommand = new Command("stop", "停止代理服务");
        stopCommand.SetHandler(HandleStop);
        rootCommand.AddCommand(stopCommand);

        // === status ===
        var statusCommand = new Command("status", "查看运行状态");
        statusCommand.SetHandler(HandleStatus);
        rootCommand.AddCommand(statusCommand);

        // === accel ===
        var accelCommand = new Command("accel", "加速 IP 池和测试");
        var accelList = new Command("list", "列出内置加速域名");
        var accelTest = new Command("test", "测试指定域名或 IP 的延迟");
        var accelTargetArg = new Argument<string>("target", "域名或 IP，例如 github.com");
        accelTest.AddArgument(accelTargetArg);
        accelList.SetHandler(HandleAccelList);
        accelTest.SetHandler(HandleAccelTest, accelTargetArg);
        accelCommand.AddCommand(accelList);
        accelCommand.AddCommand(accelTest);
        rootCommand.AddCommand(accelCommand);

        // === setup ===
        var setupCommand = new Command("setup", "一键配置开发工具走代理");
        var setupTypeArg = new Argument<string>("type", "配置类型: git / npm / apt / pip / all");
        var setupRemoveFlag = new Option<bool>("--remove", () => false, "移除代理配置");
        setupCommand.AddArgument(setupTypeArg);
        setupCommand.AddOption(setupRemoveFlag);
        setupCommand.SetHandler(HandleSetup, setupTypeArg, setupRemoveFlag);
        rootCommand.AddCommand(setupCommand);

        // === config ===
        var configCommand = new Command("config", "管理配置");
        var configShow = new Command("show", "显示当前配置");
        var configInit = new Command("init", "生成默认配置文件");
        var configPath = new Option<string?>(new[] { "-p", "--path" }, () => null, "配置文件路径");
        configInit.AddOption(configPath);
        configShow.AddOption(configPath);
        configShow.SetHandler(HandleConfigShow, configPath);
        configInit.SetHandler(HandleConfigInit, configPath);
        configCommand.AddCommand(configShow);
        configCommand.AddCommand(configInit);
        rootCommand.AddCommand(configCommand);

        // === cert ===
        var certCommand = new Command("cert", "证书管理");
        var certInstall = new Command("install", "安装根证书到系统信任存储");
        var certShow = new Command("show", "显示根证书信息");
        var certDirOpt = new Option<string?>(new[] { "-d", "--dir" }, () => null, "证书目录");
        certInstall.AddOption(certDirOpt);
        certShow.AddOption(certDirOpt);
        certInstall.SetHandler(HandleCertInstall, certDirOpt);
        certShow.SetHandler(HandleCertShow, certDirOpt);
        certCommand.AddCommand(certInstall);
        certCommand.AddCommand(certShow);
        rootCommand.AddCommand(certCommand);

        // === script ===
        var scriptCommand = new Command("script", "用户脚本管理");
        var scriptDirOpt = new Option<string?>(new[] { "-d", "--dir" }, () => null, "脚本目录");
        var scriptList = new Command("list", "列出已加载的脚本");
        var scriptAdd = new Command("add", "添加脚本文件");
        var scriptFileArg = new Argument<string>("file", "脚本文件路径");
        scriptAdd.AddArgument(scriptFileArg);
        scriptList.AddOption(scriptDirOpt);
        scriptAdd.AddOption(scriptDirOpt);
        scriptList.SetHandler(HandleScriptList, scriptDirOpt);
        scriptAdd.SetHandler(HandleScriptAdd, scriptFileArg, scriptDirOpt);
        scriptCommand.AddCommand(scriptList);
        scriptCommand.AddCommand(scriptAdd);
        rootCommand.AddCommand(scriptCommand);

#if STEAMPP_SERVER
        // === service ===
        var serviceCommand = new Command("service", "Windows 服务管理（Windows Server 场景）");
        var serviceConfigOpt = new Option<string?>(new[] { "-c", "--config" }, () => null, "配置文件路径");
        var serviceLowSpecOpt = new Option<bool>("--low-spec", () => true, "低配模式（默认开启）");

        var serviceInstall = new Command("install", "安装为 Windows 服务（开机自启）");
        serviceInstall.AddOption(serviceConfigOpt);
        serviceInstall.AddOption(serviceLowSpecOpt);
        serviceInstall.SetHandler(HandleServiceInstall, serviceConfigOpt, serviceLowSpecOpt);

        var serviceUninstall = new Command("uninstall", "卸载 Windows 服务");
        serviceUninstall.SetHandler(HandleServiceUninstall);

        var serviceStart = new Command("start", "启动 Windows 服务");
        serviceStart.SetHandler(HandleServiceStart);

        var serviceStopCmd = new Command("stop", "停止 Windows 服务");
        serviceStopCmd.SetHandler(HandleServiceStop);

        var serviceStatus = new Command("status", "查看 Windows 服务状态");
        serviceStatus.SetHandler(HandleServiceStatus);

        serviceCommand.AddCommand(serviceInstall);
        serviceCommand.AddCommand(serviceUninstall);
        serviceCommand.AddCommand(serviceStart);
        serviceCommand.AddCommand(serviceStopCmd);
        serviceCommand.AddCommand(serviceStatus);
        rootCommand.AddCommand(serviceCommand);

        // === __service（内部用，由 SCM 拉起，不在帮助里显示） ===
        var internalService = new Command("__service", "内部命令：以 Windows 服务方式运行") { IsHidden = true };
        internalService.AddOption(serviceConfigOpt);
        internalService.AddOption(serviceLowSpecOpt);
        internalService.SetHandler(HandleInternalService, serviceConfigOpt, serviceLowSpecOpt);
        rootCommand.AddCommand(internalService);
#endif

        return rootCommand;
    }

#if STEAMPP_SERVER
    // ============================================================
    // Windows 服务
    // ============================================================

    private static void HandleServiceInstall(string? configPath, bool lowSpec)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("[Service] Windows 服务仅支持 Windows 系统");
            return;
        }
        WindowsServiceHost.Install(configPath, lowSpec);
    }

    private static void HandleServiceUninstall()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("[Service] Windows 服务仅支持 Windows 系统");
            return;
        }
        WindowsServiceHost.Uninstall();
    }

    private static void HandleServiceStart()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("[Service] Windows 服务仅支持 Windows 系统");
            return;
        }
        WindowsServiceHost.Start();
    }

    private static void HandleServiceStop()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("[Service] Windows 服务仅支持 Windows 系统");
            return;
        }
        WindowsServiceHost.Stop();
    }

    private static void HandleServiceStatus()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("[Service] Windows 服务仅支持 Windows 系统");
            return;
        }

        var status = WindowsServiceHost.GetStatusText();
        if (status == null)
            Console.WriteLine($"[Service] 未安装（服务名 {WindowsServiceHost.ServiceName}）");
        else
            Console.WriteLine($"[Service] {WindowsServiceHost.ServiceName}: {status}   日志: {WindowsServiceHost.LogFile}");
    }

    private static void HandleInternalService(string? configPath, bool lowSpec)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("[Service] 仅支持 Windows");
            return;
        }
        WindowsServiceHost.RunAsService(configPath, lowSpec);
    }

    /// <summary>
    /// 供 Windows 服务宿主调用
    /// </summary>
    internal static Task<int> RunProxyAsync(string? configPath, bool lowSpec, CancellationToken token)
    {
        return HandleStartImpl(
            configPath: configPath,
            mode: null,
            port: null,
            noScript: true,
            noSocks: false,
            socks5Port: 1080,
            lowSpec: lowSpec,
            externalToken: token);
    }
#endif

    // ============================================================
    // start / stop / status
    // ============================================================

    private static async Task HandleStart(
        string? configPath, string? mode, int? port, bool noScript, bool noSocks, int socks5Port, bool lowSpec)
    {
        await HandleStartImpl(configPath, mode, port, noScript, noSocks, socks5Port, lowSpec);
    }

    private static async Task<int> HandleStartImpl(
        string? configPath, string? mode, int? port, bool noScript, bool noSocks, int socks5Port,
        bool lowSpec = false, CancellationToken externalToken = default)
    {
        if (!ProcessManager.TryLock()) return 1;

        try
        {
            var config = ConfigManager.Load(configPath);
            if (!string.IsNullOrEmpty(mode)) config.Mode = mode;
            if (port.HasValue)
            {
                config.HttpProxyPort = port.Value;
                config.HttpPort = port.Value + 1;
                config.HttpsPort = port.Value + 2;
            }
            if (noScript) config.EnableScripts = false;

            // === 低配模式：极限省资源 ===
            if (lowSpec)
            {
                config.LowSpecMode = true;
                config.EnableDoh = false;              // 禁用 DoH，用系统 DNS
                config.EnableScripts = false;          // 禁用脚本
                config.TunnelIdleTimeoutSeconds = 120; // 隧道 2 分钟空闲就关
                config.TunnelBufferSize = 16384;       // 缓冲区 80KB → 16KB
                config.MaxConnections = 50;            // 最多 50 并发
                config.LogLevel = "warn";              // 只输出警告和错误
                Console.WriteLine("[LowSpec] 低配模式已启用：禁用 DoH/脚本，缩短超时，限制 50 并发");
            }

            // 监听非回环地址时明确告知风险：本代理没有任何认证
            if (!IPAddress.TryParse(config.ListenIp, out var listenAddr) || !IPAddress.IsLoopback(listenAddr))
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[WARN] 监听地址 {config.ListenIp} 不是回环地址，而本代理不提供任何认证。");
                Console.WriteLine("[WARN] 同网段/公网任何人都能借它访问内网，请确认这是有意配置。");
                Console.ResetColor();
            }

            var configDir = Path.GetDirectoryName(configPath ?? ConfigManager.DefaultConfigPath) ?? ".";
            var certDir = Path.IsPathRooted(config.CertDir) ? config.CertDir : Path.Combine(configDir, config.CertDir);
            var scriptDir = Path.IsPathRooted(config.ScriptDir) ? config.ScriptDir : Path.Combine(configDir, config.ScriptDir);

            _httpClient = new HttpClient();
            var dnsResolver = new DnsResolver(_httpClient, config.DohServers, config.EnableDoh);
            var certManager = new CertificateManager(certDir);
            var flowStats = new FlowStatisticService();
            ScriptLoader? scriptLoader = config.EnableScripts ? new ScriptLoader(scriptDir) : null;

            _proxyService = new ProxyService(config, certManager, dnsResolver, flowStats, scriptLoader);
            await _proxyService.StartAsync();

            if (!noSocks)
            {
                _socks5Service = new Socks5ProxyService(
                    config.ListenIp, socks5Port, dnsResolver,
                    maxConnections: config.MaxConnections,
                    tunnelIdleTimeoutSeconds: config.TunnelIdleTimeoutSeconds,
                    allowLocalTargets: config.AllowLocalTargets);
                await _socks5Service.StartAsync();
                Console.WriteLine($"[SOCKS5] SSH/git clone:");
                Console.WriteLine($"  GIT_SSH_COMMAND=\"ssh -o 'ProxyCommand=nc -X 5 -x {config.ListenIp}:{socks5Port} %h %p'\" git clone git@github.com:xxx.git");
            }

            _mainCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            try
            {
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    _mainCts.Cancel();
                };
            }
            catch
            {
                // 无控制台（Windows 服务）时忽略
            }

            try { await Task.Delay(Timeout.Infinite, _mainCts.Token); }
            catch (OperationCanceledException) { Console.WriteLine("\n[Main] 收到退出信号..."); }
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Main] 启动失败: {ex.Message}");
            return 1;
        }
        finally
        {
            if (_socks5Service != null) { await _socks5Service.StopAsync(); await _socks5Service.DisposeAsync(); _socks5Service = null; }
            if (_proxyService != null) { await _proxyService.StopAsync(); await _proxyService.DisposeAsync(); _proxyService = null; }
            _httpClient?.Dispose();
            _httpClient = null;
            ProcessManager.Unlock();
        }
    }

    private static void HandleStop()
    {
#if STEAMPP_SERVER
        // 服务模式下走 SCM，避免被 SCM 自动重启
        if (OperatingSystem.IsWindows() && WindowsServiceHost.ServiceExists())
        {
            WindowsServiceHost.Stop();
            return;
        }
#endif

        var pid = ProcessManager.GetRunningPid();
        if (pid == null) { Console.WriteLine("[Stop] 没有正在运行的 Steam++ 进程"); return; }

        try
        {
            // PID 已通过进程名 + 启动时间校验，不会误杀被复用的 PID
            Process.GetProcessById(pid.Value).Kill(true);
            Console.WriteLine($"[Stop] 已停止进程 PID={pid.Value}");
        }
        catch (Exception ex) { Console.WriteLine($"[Stop] 停止失败: {ex.Message}"); }
    }

    private static void HandleStatus()
    {
#if STEAMPP_SERVER
        if (OperatingSystem.IsWindows())
        {
            var serviceStatus = WindowsServiceHost.GetStatusText();
            if (serviceStatus != null)
            {
                Console.WriteLine($"[Status] 服务 {WindowsServiceHost.ServiceName}: {serviceStatus}");
                return;
            }
        }
#endif

        var pid = ProcessManager.GetRunningPid();
        Console.WriteLine(pid == null ? "[Status] Steam++ 未运行" : $"[Status] Steam++ 运行中 (PID={pid})");
    }

    // ============================================================
    // accel
    // ============================================================

    private static void HandleAccelList()
    {
        var pool = DnsResolver.GetBuiltinAccelPool();
        Console.WriteLine($"内置加速 IP 池 - 共 {pool.Count} 个域名（来自 FastGithub 等社区项目）");
        Console.WriteLine();

        var byCategory = new Dictionary<string, List<string>>();
        foreach (var (domain, ips) in pool)
        {
            string cat = domain.Contains("github") || domain.Contains("gitee") ? "代码托管"
                       : domain.Contains("steam") ? "Steam 平台"
                       : domain.Contains("docker") ? "容器生态"
                       : domain.Contains("npm") ? "包管理器"
                       : "其他";
            if (!byCategory.TryGetValue(cat, out var list)) { list = new List<string>(); byCategory[cat] = list; }
            list.Add($"{domain.PadRight(45)} -> {ips[0]}");
        }

        foreach (var (cat, lines) in byCategory)
        {
            Console.WriteLine($"【{cat}】");
            foreach (var line in lines) Console.WriteLine($"  {line}");
            Console.WriteLine();
        }
        Console.WriteLine("提示: 可用 'steampp accel test <域名>' 测试延迟，config.json 里指定自定义 IP");
    }

    private static async Task HandleAccelTest(string target)
    {
        Console.WriteLine($"测试 {target} 的延迟...");
        Console.WriteLine();

        var pool = DnsResolver.GetBuiltinAccelPool();
        bool isDomain = !IPAddress.TryParse(target, out _);

        IPAddress[] candidates;
        if (isDomain && pool.TryGetValue(target.ToLowerInvariant(), out var poolIps))
        {
            candidates = poolIps.Distinct().ToArray();
            Console.WriteLine($"内置池中有 {candidates.Length} 个候选 IP");
        }
        else if (IPAddress.TryParse(target, out var parsedIp))
        {
            candidates = new[] { parsedIp };
        }
        else
        {
            try { candidates = await Dns.GetHostAddressesAsync(target); }
            catch { Console.WriteLine($"解析 {target} 失败"); return; }
        }

        Console.WriteLine("测试延迟 (ICMP Ping):");
        Console.WriteLine(new string('-', 60));

        var ping = new Ping();
        var results = new List<(string ip, int ms, bool reachable)>();

        foreach (var ip in candidates.Take(5))
        {
            try
            {
                var reply = ping.Send(ip, 3000);
                if (reply.Status == IPStatus.Success)
                {
                    results.Add((ip.ToString(), (int)reply.RoundtripTime, true));
                    Console.WriteLine($"  {ip,-20} {reply.RoundtripTime,6} ms");
                }
                else
                {
                    results.Add((ip.ToString(), 9999, false));
                    Console.WriteLine($"  {ip,-20}    超时 / 不可达");
                }
            }
            catch (Exception ex)
            {
                results.Add((ip.ToString(), 9999, false));
                Console.WriteLine($"  {ip,-20}  测试失败: {ex.Message}");
            }
        }

        Console.WriteLine(new string('-', 60));
        var best = results.Where(r => r.reachable).OrderBy(r => r.ms).FirstOrDefault();
        if (best != default)
        {
            Console.WriteLine($"推荐: {best.ip} ({best.ms} ms)");
            Console.WriteLine();
            Console.WriteLine("在 config.json 的 domain_mappings 里添加:");
            Console.WriteLine($"  {{ \"domain\": \"{target}\", \"target_ip\": \"{best.ip}\" }}");
        }
        else
        {
            Console.WriteLine("所有候选 IP 都不可达");
        }
    }

    // ============================================================
    // setup
    // ============================================================

    private static void HandleSetup(string type, bool remove)
    {
        type = type.ToLower();
        Console.WriteLine(remove ? "⚠  将移除代理配置" : "设置 Steam++ 代理配置");
        Console.WriteLine("HTTP 代理: 127.0.0.1:26501    SOCKS5: 127.0.0.1:1080");
        Console.WriteLine();

        var actions = type == "all" ? new[] { "git", "npm", "apt", "pip" } : new[] { type };
        foreach (var t in actions)
        {
            switch (t)
            {
                case "git": SetupGit(remove); break;
                case "npm": SetupNpm(remove); break;
                case "apt": SetupApt(remove); break;
                case "pip": SetupPip(remove); break;
                default: Console.WriteLine($"未知类型: {t}"); break;
            }
        }
        Console.WriteLine();
        Console.WriteLine("完成！启动代理后修改才生效: steampp start");
    }

    private static void SetupGit(bool remove)
    {
        Console.WriteLine("【Git】");
        Console.WriteLine(remove
            ? "  git config --global --unset http.proxy"
            : "  git config --global http.proxy http://127.0.0.1:26501");
        Console.WriteLine(remove
            ? "  git config --global --unset https.proxy"
            : "  git config --global https.proxy http://127.0.0.1:26501");

        if (!remove)
        {
            Console.WriteLine();
            Console.WriteLine("  # SSH clone 加速（推荐）- 在 ~/.ssh/config 添加:");
            Console.WriteLine("  Host github.com");
            Console.WriteLine("    ProxyCommand nc -X 5 -x 127.0.0.1:1080 %h %p");
            Console.WriteLine("    User git");
            Console.WriteLine("    Port 22");
            Console.WriteLine();
            Console.WriteLine("  # 或临时使用:");
            Console.WriteLine("  GIT_SSH_COMMAND=\"ssh -o ProxyCommand='nc -X 5 -x 127.0.0.1:1080 %h %p'\" git clone git@github.com:xxx.git");
        }
    }

    private static void SetupNpm(bool remove)
    {
        Console.WriteLine("【NPM】");
        Console.WriteLine(remove
            ? "  npm config delete proxy"
            : "  npm config set proxy http://127.0.0.1:26501");
        Console.WriteLine(remove
            ? "  npm config delete https-proxy"
            : "  npm config set https-proxy http://127.0.0.1:26501");
    }

    private static void SetupApt(bool remove)
    {
        Console.WriteLine("【APT (Debian/Ubuntu)】");
        if (remove)
            Console.WriteLine("  sudo rm -f /etc/apt/apt.conf.d/80proxy");
        else
        {
            Console.WriteLine("  sudo sh -c 'echo \"Acquire::http::Proxy \\\"http://127.0.0.1:26501\\\";\" > /etc/apt/apt.conf.d/80proxy'");
            Console.WriteLine("  sudo sh -c 'echo \"Acquire::https::Proxy \\\"http://127.0.0.1:26501\\\";\" >> /etc/apt/apt.conf.d/80proxy'");
        }
    }

    private static void SetupPip(bool remove)
    {
        Console.WriteLine("【Pip】");
        Console.WriteLine(remove
            ? "  pip config unset global.proxy"
            : "  pip config set global.proxy http://127.0.0.1:26501");
    }

    // ============================================================
    // config / cert / script
    // ============================================================

    private static void HandleConfigShow(string? configPath)
    {
        var path = configPath ?? ConfigManager.DefaultConfigPath;
        var config = ConfigManager.Load(path);

        Console.WriteLine($"配置文件: {path}");
        Console.WriteLine();
        Console.WriteLine($"  监听 IP:       {config.ListenIp}");
        Console.WriteLine($"  HTTP 代理端口:  {config.HttpProxyPort}");
        Console.WriteLine($"  HTTP 反代端口:  {config.HttpPort}");
        Console.WriteLine($"  HTTPS 反代端口: {config.HttpsPort}");
        Console.WriteLine($"  运行模式:       {config.Mode}");
        Console.WriteLine($"  DoH 解析:       {(config.EnableDoh ? "启用" : "禁用")}");
        Console.WriteLine($"  用户脚本:       {(config.EnableScripts ? "启用" : "禁用")}");
        Console.WriteLine($"  域名映射数:     {config.DomainMappings.Count}");

        if (config.DomainMappings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("  域名映射:");
            foreach (var m in config.DomainMappings)
            {
                var target = string.IsNullOrEmpty(m.TargetIp) ? "(自动加速池/DNS)" : m.TargetIp;
                Console.WriteLine($"    {m.Domain.PadRight(40)} -> {target}");
            }
        }
    }

    private static void HandleConfigInit(string? configPath)
    {
        var path = configPath ?? ConfigManager.DefaultConfigPath;
        if (File.Exists(path)) { Console.WriteLine($"[Config] 已存在: {path}"); return; }
        ConfigManager.Save(ConfigManager.CreateDefault(), path);
        Console.WriteLine($"[Config] 已生成: {path}");
    }

    private static void HandleCertInstall(string? certDir)
    {
        var dir = certDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamPP", "certs");

        if (!OperatingSystem.IsLinux())
        {
            Console.WriteLine("[Cert] 自动安装仅支持 Linux");
            Console.WriteLine("[Cert] Windows: 双击 certs\\root.crt -> 安装到受信任的根证书");
            Console.WriteLine("[Cert] macOS:   sudo security add-trusted-cert -d -r trustRoot -k /Library/Keychains/System.keychain certs/root.crt");
            return;
        }

        var certManager = new CertificateManager(dir);
        certManager.GetOrCreateRootCertificate();
        var certFile = Path.Combine(dir, "root.crt");

        Console.WriteLine("[Cert] 手动安装命令（需要 sudo）:");
        Console.WriteLine($"  Debian/Ubuntu:");
        Console.WriteLine($"    sudo cp {certFile} /usr/local/share/ca-certificates/steampp-root.crt");
        Console.WriteLine("    sudo update-ca-certificates");
        Console.WriteLine();
        Console.WriteLine($"  RHEL/CentOS/Fedora:");
        Console.WriteLine($"    sudo cp {certFile} /etc/pki/ca-trust/source/anchors/steampp-root.crt");
        Console.WriteLine("    sudo update-ca-trust");
    }

    private static void HandleCertShow(string? certDir)
    {
        var dir = certDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamPP", "certs");
        var certManager = new CertificateManager(dir);
        var (rootCert, _) = certManager.GetOrCreateRootCertificate();

        Console.WriteLine("根证书信息:");
        Console.WriteLine($"  Subject:    {rootCert.Subject}");
        Console.WriteLine($"  Issuer:     {rootCert.Issuer}");
        Console.WriteLine($"  NotBefore:  {rootCert.NotBefore:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"  NotAfter:   {rootCert.NotAfter:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"  Thumbprint: {rootCert.Thumbprint}");
    }

    private static void HandleScriptList(string? scriptDir)
    {
        var dir = scriptDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamPP", "scripts");
        if (!Directory.Exists(dir)) { Console.WriteLine($"[Script] 不存在: {dir}"); return; }

        var files = Directory.GetFiles(dir, "*.js", SearchOption.AllDirectories);
        Console.WriteLine($"脚本目录: {dir}  共 {files.Length} 个");
        foreach (var f in files) Console.WriteLine($"  {Path.GetFileName(f)}");
    }

    private static void HandleScriptAdd(string file, string? scriptDir)
    {
        if (!File.Exists(file)) { Console.WriteLine($"[Script] 文件不存在: {file}"); return; }

        var dir = scriptDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamPP", "scripts");
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, Path.GetFileName(file));
        File.Copy(file, dest, true);
        Console.WriteLine($"[Script] 已添加: {dest}");
    }
}
