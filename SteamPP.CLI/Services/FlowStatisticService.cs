using System.Collections.Concurrent;

namespace SteamPP.CLI.Services;

/// <summary>
/// 流量统计
/// </summary>
public class FlowStatisticService
{
    private long _bytesSent;
    private long _bytesReceived;
    private long _requestsTotal;
    private long _requestsSuccess;
    private long _requestsFailed;
    private readonly ConcurrentDictionary<string, long> _domainTraffic = new();
    private DateTime _startTime = DateTime.UtcNow;

    public void AddSent(long bytes) => Interlocked.Add(ref _bytesSent, bytes);
    public void AddReceived(long bytes) => Interlocked.Add(ref _bytesReceived, bytes);
    public void IncrementTotal() => Interlocked.Increment(ref _requestsTotal);
    public void IncrementSuccess() => Interlocked.Increment(ref _requestsSuccess);
    public void IncrementFailed() => Interlocked.Increment(ref _requestsFailed);

    public void AddDomainTraffic(string domain, long bytes)
    {
        _domainTraffic.AddOrUpdate(domain, bytes, (_, v) => v + bytes);
    }

    public FlowStats GetStats() => new(
        _startTime,
        DateTime.UtcNow,
        Interlocked.Read(ref _bytesSent),
        Interlocked.Read(ref _bytesReceived),
        Interlocked.Read(ref _requestsTotal),
        Interlocked.Read(ref _requestsSuccess),
        Interlocked.Read(ref _requestsFailed),
        _domainTraffic.OrderByDescending(x => x.Value).Take(10).ToList()
    );

    public void Reset()
    {
        _bytesSent = 0;
        _bytesReceived = 0;
        _requestsTotal = 0;
        _requestsSuccess = 0;
        _requestsFailed = 0;
        _domainTraffic.Clear();
        _startTime = DateTime.UtcNow;
    }
}

public record FlowStats(
    DateTime StartTime,
    DateTime CurrentTime,
    long BytesSent,
    long BytesReceived,
    long RequestsTotal,
    long RequestsSuccess,
    long RequestsFailed,
    List<KeyValuePair<string, long>> TopDomains)
{
    public TimeSpan Uptime => CurrentTime - StartTime;
    public long TotalBytes => BytesSent + BytesReceived;

    public string BytesSentFormatted => FormatBytes(BytesSent);
    public string BytesReceivedFormatted => FormatBytes(BytesReceived);
    public string TotalBytesFormatted => FormatBytes(TotalBytes);
    public string UptimeFormatted => $"{Uptime.Hours:D2}:{Uptime.Minutes:D2}:{Uptime.Seconds:D2}";

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        int unitIndex = 0;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }
        return $"{size:F2} {units[unitIndex]}";
    }
}
