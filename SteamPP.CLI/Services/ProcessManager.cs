using System.Diagnostics;

namespace SteamPP.CLI.Services;

/// <summary>
/// 进程管理 - PID 文件锁（带文件锁防竞态），支持 stop 命令。
/// PID 文件同时记录进程名与启动时间：PID 被系统复用后不会被误认成本进程，
/// 避免 stop 杀掉无关进程。
/// </summary>
public static class ProcessManager
{
    private static readonly string PidDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SteamPP");

    private static readonly string PidFile = Path.Combine(PidDir, "steampp.pid");

    // 互斥锁单独用一个文件：锁文件被独占打开时，其他进程仍然必须能读 PID 文件
    private static readonly string LockFile = Path.Combine(PidDir, "steampp.lock");
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);
    private static FileStream? _lockStream;

    private readonly record struct PidRecord(int Pid, string ProcessName, long StartTimeUtcTicks);

    public static bool TryLock()
    {
        Directory.CreateDirectory(PidDir);

        // 检查是否已有进程运行
        var existing = ReadRecord();
        if (existing is { } running && IsSameProcess(running))
        {
            Console.WriteLine($"[Process] 已有 SteamPP 进程运行 (PID={running.Pid})，请先执行 'steampp stop'");
            return false;
        }

        // 用文件锁保证原子性 - 如果其他进程已经持有锁，这里会抛 IOException
        try
        {
            _lockStream = new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            File.WriteAllText(PidFile, BuildRecord());
            return true;
        }
        catch (IOException)
        {
            // 文件被其他进程锁定
            Console.WriteLine("[Process] 另一个 SteamPP 实例正在启动，请稍后重试");
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Process] 锁定失败: {ex.Message}");
            return false;
        }
    }

    public static void Unlock()
    {
        var stream = _lockStream;
        _lockStream = null;

        try { stream?.Dispose(); } catch { }

        // 只有确实持有过锁（也就是这个 PID 文件是当前进程写的）才删除，
        // 否则可能删掉另一个实例刚写入的 PID 文件
        if (stream == null) return;

        try
        {
            var record = ReadRecord();
            if (record is { } rec && rec.Pid == Environment.ProcessId && File.Exists(PidFile))
                File.Delete(PidFile);
        }
        catch { }
    }

    /// <summary>
    /// 返回仍在运行且身份匹配的 SteamPP 进程 PID；PID 被复用或文件过期时返回 null。
    /// </summary>
    public static int? GetRunningPid()
    {
        var record = ReadRecord();
        return record is { } rec && IsSameProcess(rec) ? rec.Pid : null;
    }

    private static string BuildRecord()
    {
        long startTimeTicks = 0;
        try
        {
            using var self = Process.GetCurrentProcess();
            startTimeTicks = self.StartTime.ToUniversalTime().Ticks;
        }
        catch { }

        // 格式: pid|进程名|启动时间(UTC ticks)
        return string.Join('|', Environment.ProcessId.ToString(), GetCurrentProcessName(), startTimeTicks.ToString());
    }

    private static string GetCurrentProcessName()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return self.ProcessName;
        }
        catch
        {
            return Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "steampp";
        }
    }

    private static PidRecord? ReadRecord()
    {
        if (!File.Exists(PidFile)) return null;

        try
        {
            var content = File.ReadAllText(PidFile).Trim();
            if (content.Length == 0) return null;

            var parts = content.Split('|');
            if (parts.Length >= 3 &&
                int.TryParse(parts[0], out var pid) &&
                long.TryParse(parts[2], out var startTicks))
            {
                return new PidRecord(pid, parts[1], startTicks);
            }
        }
        catch { }

        // 旧格式（只有 PID）无法校验身份，一律当作无效记录
        return null;
    }

    private static bool IsSameProcess(PidRecord record)
    {
        try
        {
            using var process = Process.GetProcessById(record.Pid);
            if (process.HasExited) return false;

            // 进程名不同 ⇒ PID 已被系统复用，绝不能拿这个 PID 去杀进程
            if (!string.Equals(process.ProcessName, record.ProcessName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (record.StartTimeUtcTicks <= 0) return true;

            // 启动时间不同 ⇒ 同样说明 PID 已被复用
            var startTicks = process.StartTime.ToUniversalTime().Ticks;
            return Math.Abs(startTicks - record.StartTimeUtcTicks) <= StartTimeTolerance.Ticks;
        }
        catch
        {
            return false;
        }
    }
}
