using System.Collections.Concurrent;
using Toobit.Agent.Core.Services;
using Toobit.Net.Enums;

namespace Toobit.Agent.Web;

/// <summary>
/// Caches the last 3000 futures klines per (symbol, timeframe) for 5 seconds
/// and pages backwards through Toobit (max 1000 candles per request) so the
/// chart gets limit+1500 warm-up bars for its indicators.
/// </summary>
public sealed class KlineCache
{
    private const int TargetBars = 3000;
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FullRefresh = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<(string Symbol, string Tf), (DateTimeOffset At, List<Bar> Bars)> _cache = new();
    private readonly ConcurrentDictionary<(string Symbol, string Tf), DateTimeOffset> _fullAt = new();
    private readonly SemaphoreSlim _fetchLock = new(1, 1);

    public async Task<List<Bar>> GetAsync(IExchangeService exchange, string symbol, KlineInterval interval, string tfKey, CancellationToken ct = default)
    {
        var key = (symbol, tfKey);
        if (_cache.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < Ttl)
            return hit.Bars;

        await _fetchLock.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit) && DateTimeOffset.UtcNow - hit.At < Ttl)
                return hit.Bars;

            // Incremental refresh: only the newest page is re-fetched every few
            // seconds; the full 3000-bar history (3 REST calls) is
            // rebuilt every 10 minutes instead of on every 5-second miss.
            List<Bar> bars;
            var hasHistory = hit.Bars is { Count: > 0 } &&
                             _fullAt.TryGetValue(key, out var fullAt) &&
                             DateTimeOffset.UtcNow - fullAt < FullRefresh;
            if (hasHistory)
            {
                var latest = await FetchPageAsync(exchange, symbol, interval, null, 200, ct);
                bars = latest.Count == 0 ? hit.Bars : Merge(hit.Bars, latest);
            }
            else
            {
                bars = await FetchAsync(exchange, symbol, interval, ct);
                if (bars.Count > 0)
                    _fullAt[key] = DateTimeOffset.UtcNow;
                else if (hit.Bars is { Count: > 0 })
                    bars = hit.Bars; // keep the last good series on an exchange hiccup
            }
            _cache[key] = (DateTimeOffset.UtcNow, bars);
            return bars;
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    private static List<Bar> Merge(List<Bar> existing, List<Bar> latest)
    {
        var firstNew = latest[0].T;
        var merged = existing.Where(b => b.T < firstNew).ToList();
        merged.AddRange(latest);
        if (merged.Count > TargetBars + 500)
            merged = merged.Skip(merged.Count - TargetBars).ToList();
        return merged;
    }

    private static async Task<List<Bar>> FetchPageAsync(IExchangeService exchange, string symbol, KlineInterval interval, DateTime? endTime, int limit, CancellationToken ct)
    {
        var result = await exchange.GetFuturesKlinesAsync(symbol, interval, startTime: null, endTime: endTime, limit: limit, ct: ct);
        if (!result.Success || result.Data is null)
            return new List<Bar>();
        return result.Data
            .Select(k =>
            {
                var openUtc = k.OpenTime.Kind == DateTimeKind.Local
                    ? k.OpenTime.ToUniversalTime()
                    : DateTime.SpecifyKind(k.OpenTime, DateTimeKind.Utc);
                return new Bar((long)(openUtc - DateTime.UnixEpoch).TotalSeconds,
                    (double)k.OpenPrice, (double)k.HighPrice, (double)k.LowPrice, (double)k.ClosePrice, (double)k.Volume);
            })
            .GroupBy(b => b.T)
            .Select(g => g.Last())
            .OrderBy(b => b.T)
            .ToList();
    }

    private static async Task<List<Bar>> FetchAsync(IExchangeService exchange, string symbol, KlineInterval interval, CancellationToken ct)
    {
        var bars = new List<Bar>();
        DateTime? endTime = null;
        while (bars.Count < TargetBars)
        {
            var result = await exchange.GetFuturesKlinesAsync(symbol, interval, startTime: null, endTime: endTime, limit: 1000, ct: ct);
            if (!result.Success || result.Data is null || result.Data.Length == 0)
                break;
            foreach (var k in result.Data)
            {
                var openUtc = k.OpenTime.Kind == DateTimeKind.Local
                    ? k.OpenTime.ToUniversalTime()
                    : DateTime.SpecifyKind(k.OpenTime, DateTimeKind.Utc);
                bars.Add(new Bar(
                    (long)(openUtc - DateTime.UnixEpoch).TotalSeconds,
                    (double)k.OpenPrice, (double)k.HighPrice, (double)k.LowPrice, (double)k.ClosePrice, (double)k.Volume));
            }
            if (result.Data.Length < 1000)
                break;
            var earliest = result.Data.Min(k => k.OpenTime);
            var earliestUtc = earliest.Kind == DateTimeKind.Local
                ? earliest.ToUniversalTime()
                : DateTime.SpecifyKind(earliest, DateTimeKind.Utc);
            endTime = earliestUtc.AddMilliseconds(-1);
        }
        return bars
            .GroupBy(b => b.T)
            .Select(g => g.First())
            .OrderBy(b => b.T)
            .ToList();
    }
}

/// <summary>Fan-out of per-user SSE messages (drawings/view changes from the agent).</summary>
public sealed class SseHub
{
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<Guid, System.Threading.Channels.Channel<string>>> _subs = new();

    public IDisposable Subscribe(long userId, System.Threading.Channels.Channel<string> channel)
    {
        var id = Guid.NewGuid();
        var map = _subs.GetOrAdd(userId, _ => new ConcurrentDictionary<Guid, System.Threading.Channels.Channel<string>>());
        map[id] = channel;
        return new Unsubscriber(() =>
        {
            map.TryRemove(id, out _);
            channel.Writer.TryComplete();
        });
    }

    public void Publish(long userId, string json)
    {
        if (!_subs.TryGetValue(userId, out var map)) return;
        foreach (var channel in map.Values)
            channel.Writer.TryWrite(json);
    }

    private sealed class Unsubscriber(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
