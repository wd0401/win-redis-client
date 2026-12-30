using WinRedisClient.Core.Abstractions;

namespace WinRedisClient.Presentation.ViewModels;

public partial class MainWindowViewModel
{
    private CancellationTokenSource? _idleMaintenance;
    private int _idleRevision;

    private async Task RefreshIdleAsync(IRedisSessionRetention pool)
    {
        var revision = ++_idleRevision;
        var sessions = await pool.PruneIdleSessionsAsync();
        if (revision != _idleRevision || !ReferenceEquals(pool, AppServices.Redis)) return;

        foreach (var item in Connections.Connections)
        {
            item.IdleDatabase = !item.IsConnected && !item.IsConnecting && sessions.TryGetValue(item.Id, out var db)
                ? db : null;
        }

        if (sessions.Count == 0) StopIdleMaintenance();
        else if (_idleMaintenance == null)
        {
            _idleMaintenance = new CancellationTokenSource();
            _ = MonitorIdleAsync(pool, _idleMaintenance.Token);
        }
    }

    private async Task MonitorIdleAsync(IRedisSessionRetention pool, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!ReferenceEquals(pool, AppServices.Redis)) return;
                await RefreshIdleAsync(pool);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void StopIdleMaintenance()
    {
        _idleRevision++;
        _idleMaintenance?.Cancel();
        _idleMaintenance?.Dispose();
        _idleMaintenance = null;
    }

    private async Task CloseIdleAsync(Guid? id = null)
    {
        if (AppServices.Redis is not IRedisSessionRetention pool) return;
        await pool.CloseIdleSessionsAsync(id);
        await RefreshIdleAsync(pool);
    }
}
