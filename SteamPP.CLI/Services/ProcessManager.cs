namespace SteamPP.CLI.Services;

/// <summary>
/// 进程管理 - PID 文件锁（带文件锁防竞态），支持 stop 命令
/// </summary>
public static class ProcessManager
{
    private static readonly string PidDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SteamPP");

    private static readonly string PidFile = Path.Combine(PidDir, "steampp.pid");
    private static FileStream? _lockStream;

    public static bool TryLock()
    {
        Directory.CreateDirectory(PidDir);

        // 检查是否已有进程运行
        if (File.Exists(PidFile))
        {
            try
            {
                var content = File.ReadAllText(PidFile).Trim();
                if (int.TryParse(content, out var pid) && IsProcessRunning(pid))
                {
                    Console.WriteLine($"[Process] 已有 SteamPP 进程运行 (PID={pid})，请先执行 'steampp stop'");
                    return false;
                }
            }
            catch { /* 读取失败则继续尝试获取锁 */ }
        }

        // 用文件锁保证原子性 - 如果其他进程已经持有锁，这里会抛 IOException
        try
        {
            _lockStream = new FileStream(PidFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            _lockStream.SetLength(0);
            var bytes = System.Text.Encoding.ASCII.GetBytes(Environment.ProcessId.ToString());
            _lockStream.Write(bytes, 0, bytes.Length);
            _lockStream.Flush();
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
        try { _lockStream?.Dispose(); _lockStream = null; } catch { }
        try
        {
            if (File.Exists(PidFile))
                File.Delete(PidFile);
        }
        catch { }
    }

    public static int? GetRunningPid()
    {
        if (!File.Exists(PidFile)) return null;
        try
        {
            var content = File.ReadAllText(PidFile).Trim();
            if (int.TryParse(content, out var pid) && IsProcessRunning(pid))
                return pid;
        }
        catch { }

        // PID 文件过期
        Unlock();
        return null;
    }

    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
