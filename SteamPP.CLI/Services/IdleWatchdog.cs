namespace SteamPP.CLI.Services;

/// <summary>
/// 隧道空闲看门狗：任一方有数据流动就重置计时，
/// 只有两个方向都静默超过 idle 才取消，避免长下载被误杀。
/// </summary>
internal sealed class IdleWatchdog : IDisposable
{
    private readonly TimeSpan _idle;
    private readonly CancellationTokenSource _cts;
    private volatile bool _disposed;

    public IdleWatchdog(TimeSpan idle, CancellationToken outerToken)
    {
        _idle = idle > TimeSpan.Zero ? idle : Timeout.InfiniteTimeSpan;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        Touch();
    }

    public CancellationToken Token => _cts.Token;

    /// <summary>
    /// 读到 / 写出数据后调用，重置空闲计时。
    /// </summary>
    public void Touch()
    {
        if (_disposed) return;
        try { _cts.CancelAfter(_idle); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// 隧道出现 IO 错误时立即结束两个方向，避免另一方向空等到超时。
    /// </summary>
    public void Cancel()
    {
        if (_disposed) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _cts.Dispose();
    }
}
