using System.Runtime.CompilerServices;
using WinRedisClient.Core.Abstractions;

namespace WinRedisClient.Presentation.Support;

/// <summary>The browser and BigKey share a session. Point reads bypass this low-priority scan lane.</summary>
internal sealed class ScanBudget
{
    private static readonly ConditionalWeakTable<IRedisService, ScanBudget> Sessions = new();
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly Queue<(long Time, int Cost)> _charges = new();
    private int _recentCost;
    private long _nextBatch;

    public static ScanBudget For(IRedisService service) => Sessions.GetValue(service, _ => new());
    public IDisposable? TryBegin() => _slot.Wait(0) ? new Lease(_slot) : null;

    public async Task PaceAsync(int commands, bool restricted, CancellationToken token)
    {
        int perSecond = restricted ? 50 : 100;
        if (commands < 1 || commands > perSecond) throw new ArgumentOutOfRangeException(nameof(commands));
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long now = Environment.TickCount64;
            if (now < _nextBatch)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(_nextBatch - now), token);
                continue;
            }
            while (_charges.TryPeek(out var first) && now - first.Time >= 1000)
                _recentCost -= _charges.Dequeue().Cost;
            if (_recentCost + commands <= perSecond)
            {
                _nextBatch = now + commands * (1000 / perSecond);
                _charges.Enqueue((now, commands));
                _recentCost += commands;
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(_charges.Peek().Time + 1000 - now), token);
        }
    }

    private sealed class Lease(SemaphoreSlim slot) : IDisposable
    {
        public void Dispose() => slot.Release();
    }
}
