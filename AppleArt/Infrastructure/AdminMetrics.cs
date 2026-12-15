using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AnimatedArtworks.Infrastructure;

public sealed record RecentRequest(DateTime At, string Path, string Query, int Status, double Milliseconds, string? Cache);

// In-memory since the last restart. Client addresses are never kept.
public sealed class AdminMetrics
{
    private const int RecentCapacity = 200;

    private readonly ConcurrentDictionary<string, long> _routes = new();
    private readonly ConcurrentDictionary<int, long> _statuses = new();
    private readonly ConcurrentDictionary<string, long> _cacheStates = new();
    private readonly ConcurrentDictionary<int, long> _appleStatuses = new();
    private readonly Queue<RecentRequest> _recent = new();
    private readonly Lock _recentLock = new();
    private long _appleFailures;
    private long _totalRequests;
    private long _totalTicks;

    public DateTime StartedAt { get; } = DateTime.UtcNow;

    public void RecordRequest(string path, string query, int status, TimeSpan elapsed, string? cacheState)
    {
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Add(ref _totalTicks, elapsed.Ticks);
        _routes.AddOrUpdate(path, 1, (_, count) => count + 1);
        _statuses.AddOrUpdate(status, 1, (_, count) => count + 1);
        if (!string.IsNullOrEmpty(cacheState))
        {
            _cacheStates.AddOrUpdate(cacheState, 1, (_, count) => count + 1);
        }

        lock (_recentLock)
        {
            _recent.Enqueue(new RecentRequest(DateTime.UtcNow, path, query, status, elapsed.TotalMilliseconds, cacheState));
            while (_recent.Count > RecentCapacity)
            {
                _recent.Dequeue();
            }
        }
    }

    public void RecordAppleResponse(int status) => _appleStatuses.AddOrUpdate(status, 1, (_, count) => count + 1);

    public void RecordAppleFailure() => Interlocked.Increment(ref _appleFailures);

    public object Snapshot()
    {
        long total = Interlocked.Read(ref _totalRequests);
        RecentRequest[] recent;
        lock (_recentLock)
        {
            recent = _recent.Reverse().ToArray();
        }

        return new
        {
            startedAt = StartedAt,
            totalRequests = total,
            averageMs = total == 0 ? 0 : TimeSpan.FromTicks(Interlocked.Read(ref _totalTicks) / total).TotalMilliseconds,
            routes = _routes.OrderByDescending(r => r.Value).ToDictionary(r => r.Key, r => r.Value),
            statuses = _statuses.OrderBy(s => s.Key).ToDictionary(s => s.Key.ToString(), s => s.Value),
            cache = _cacheStates.ToDictionary(c => c.Key, c => c.Value),
            apple = _appleStatuses.OrderBy(s => s.Key).ToDictionary(s => s.Key.ToString(), s => s.Value),
            appleFailures = Interlocked.Read(ref _appleFailures),
            recent
        };
    }
}
