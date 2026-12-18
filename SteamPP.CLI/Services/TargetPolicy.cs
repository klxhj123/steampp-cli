using System.Net;
using System.Net.Sockets;

namespace SteamPP.CLI.Services;

/// <summary>
/// 目标地址策略：默认禁止把代理当作访问本机/链路本地（含云元数据 169.254.169.254）的跳板。
/// </summary>
internal static class TargetPolicy
{
    public static bool IsBlocked(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return true;                       // 0.0.0.0/8
            if (b[0] == 169 && b[1] == 254) return true;      // 169.254.0.0/16 链路本地
            return false;
        }

        if (ip.Equals(IPAddress.IPv6Any)) return true;        // ::
        if (ip.IsIPv6LinkLocal) return true;                  // fe80::/10

        return false;
    }

    public static bool IsAllowed(IPAddress ip, bool allowLocalTargets)
        => allowLocalTargets || !IsBlocked(ip);
}

/// <summary>
/// 上游建连：按候选 IP 顺序逐个尝试，失败的 IP 交给回调记入黑名单，
/// 让“IP 不可达自动换下一个”真正生效。
/// </summary>
internal static class UpstreamConnector
{
    private static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(20);

    public static async Task<Socket?> ConnectAsync(
        IReadOnlyList<IPAddress> candidates,
        int port,
        bool allowLocalTargets,
        Action<IPAddress> onFailed,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TotalBudget;

        foreach (var ip in candidates)
        {
            ct.ThrowIfCancellationRequested();

            if (!TargetPolicy.IsAllowed(ip, allowLocalTargets)) continue;
            if (DateTime.UtcNow >= deadline) break;

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(PerAttemptTimeout);

            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, port), attemptCts.Token);
                return socket;
            }
            catch
            {
                socket.Dispose();

                if (ct.IsCancellationRequested) throw;

                onFailed(ip);
            }
        }

        return null;
    }
}
