using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace SteamPP.CLI.Services;

/// <summary>
/// Windows 服务宿主：把代理注册成 Windows 服务运行（Windows Server 场景）
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsServiceHost
{
    public const string ServiceName = "SteamPP";
    public const string DisplayName = "SteamPP CLI Accelerator";
    public const string Description =
        "Headless developer accelerator: HTTP proxy + SOCKS5 + reverse proxy. Binds to 127.0.0.1 by default.";

    private const long MaxLogBytes = 10 * 1024 * 1024;

    public static string LogDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SteamPP", "logs");

    public static string LogFile => Path.Combine(LogDir, "service.log");

    // ============================================================
    // 服务模式运行
    // ============================================================

    /// <summary>
    /// 由 SCM 拉起的入口（对应 __service 命令）
    /// </summary>
    public static void RunAsService(string? configPath, bool lowSpec)
    {
        RedirectConsole();
        Log($"===== 服务进程启动 PID={Environment.ProcessId} =====");

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"[FATAL] {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log($"[TASK] {e.Exception}");
            e.SetObserved();
        };

        SteamPPWindowsService.Configure(configPath, lowSpec);
        ServiceBase.Run(new SteamPPWindowsService());
        Log("===== 服务进程退出 =====");
    }

    /// <summary>
    /// 服务没有控制台，把 stdout/stderr 重定向到日志文件
    /// </summary>
    public static void RedirectConsole()
    {
        try
        {
            Directory.CreateDirectory(LogDir);

            var file = new FileInfo(LogFile);
            if (file.Exists && file.Length > MaxLogBytes)
            {
                var old = LogFile + ".1";
                if (File.Exists(old)) File.Delete(old);
                File.Move(LogFile, old);
            }

            var stream = new FileStream(LogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var writer = new StreamWriter(stream) { AutoFlush = true };
            Console.SetOut(writer);
            Console.SetError(writer);
        }
        catch
        {
            // 日志文件不可写时保持静默，不影响代理运行
        }
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }

    // ============================================================
    // 安装 / 卸载 / 启停
    // ============================================================

    public static bool ServiceExists()
    {
        try
        {
            return ServiceController.GetServices().Any(s => s.ServiceName == ServiceName);
        }
        catch { return false; }
    }

    public static string? GetStatusText()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            return sc.Status.ToString();
        }
        catch { return null; }
    }

    public static int Install(string? configPath, bool lowSpec, bool autoStart = true)
    {
        if (ServiceExists())
        {
            Console.WriteLine($"[Service] 服务 {ServiceName} 已存在，先执行 'steampp service uninstall'");
            return 1;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            Console.WriteLine("[Service] 无法获取自身可执行文件路径");
            return 1;
        }

        // 机器级配置，服务账户（LocalSystem）也能读写
        var cfg = configPath ?? Path.Combine(ConfigManager.MachineConfigDir, "config.json");
        if (!File.Exists(cfg))
        {
            ConfigManager.Save(ConfigManager.CreateDefault(), cfg);
            Console.WriteLine($"[Service] 已生成配置文件: {cfg}");
        }

        // binPath 里内层引号必须保留，路径含空格时 SCM 才能正确解析
        var binPath = $"\"{exe}\" __service -c \"{cfg}\"" + (lowSpec ? " --low-spec" : "");

        var (code, output) = RunSc(
            "create", ServiceName,
            "binPath=", binPath,
            "start=", autoStart ? "auto" : "demand",
            "DisplayName=", DisplayName);

        Console.WriteLine($"[Service] sc create => {output}");
        if (code != 0) return code;

        RunSc("description", ServiceName, Description);
        RunSc("failure", ServiceName, "reset=", "86400",
            "actions=", "restart/5000/restart/10000/restart/30000");

        Console.WriteLine();
        Console.WriteLine($"[Service] 安装完成，服务名: {ServiceName}");
        Console.WriteLine($"  配置文件: {cfg}");
        Console.WriteLine($"  日志文件: {LogFile}");
        Console.WriteLine($"  启动:     steampp service start");
        Console.WriteLine($"  开机自启: {(autoStart ? "已启用" : "未启用（demand 模式）")}");
        return 0;
    }

    public static int Uninstall()
    {
        if (!ServiceExists())
        {
            Console.WriteLine($"[Service] 服务 {ServiceName} 不存在");
            return 1;
        }

        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                Console.WriteLine("[Service] 已停止服务");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Service] 停止服务失败: {ex.Message}");
        }

        var (code, output) = RunSc("delete", ServiceName);
        Console.WriteLine($"[Service] sc delete => {output}");
        return code;
    }

    public static int Start()
    {
        if (!ServiceExists())
        {
            Console.WriteLine($"[Service] 服务 {ServiceName} 不存在，先执行 'steampp service install'");
            return 1;
        }

        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status == ServiceControllerStatus.Running)
            {
                Console.WriteLine("[Service] 服务已在运行");
                return 0;
            }

            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            Console.WriteLine($"[Service] 已启动（HTTP:26501 SOCKS5:1080），日志: {LogFile}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Service] 启动失败: {ex.Message}");
            return 1;
        }
    }

    public static int Stop()
    {
        if (!ServiceExists())
        {
            Console.WriteLine($"[Service] 服务 {ServiceName} 不存在");
            return 1;
        }

        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status == ServiceControllerStatus.Stopped)
            {
                Console.WriteLine("[Service] 服务已停止");
                return 0;
            }

            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            Console.WriteLine("[Service] 已停止");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Service] 停止失败: {ex.Message}");
            return 1;
        }
    }

    private static (int code, string output) RunSc(params string[] args)
    {
        var psi = new ProcessStartInfo("sc.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, (stdout + stderr).Trim());
    }
}

/// <summary>
/// ServiceBase 实现：OnStart 里跑代理，OnStop 里取消
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SteamPPWindowsService : ServiceBase
{
    private static string? _configPath;
    private static bool _lowSpec;

    private readonly CancellationTokenSource _cts = new();
    private Task? _proxyTask;

    public static void Configure(string? configPath, bool lowSpec)
    {
        _configPath = configPath;
        _lowSpec = lowSpec;
    }

    public SteamPPWindowsService()
    {
        ServiceName = WindowsServiceHost.ServiceName;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        WindowsServiceHost.Log("OnStart: 启动代理");
        _proxyTask = Task.Run(async () =>
        {
            try
            {
                await Program.RunProxyAsync(_configPath, _lowSpec, _cts.Token);
            }
            catch (Exception ex)
            {
                WindowsServiceHost.Log($"代理异常退出: {ex}");
            }
        });
    }

    protected override void OnStop()
    {
        WindowsServiceHost.Log("OnStop: 正在停止代理");
        try
        {
            _cts.Cancel();
            _proxyTask?.Wait(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            WindowsServiceHost.Log($"停止时异常: {ex.Message}");
        }
    }

    protected override void OnShutdown()
    {
        OnStop();
        base.OnShutdown();
    }
}
