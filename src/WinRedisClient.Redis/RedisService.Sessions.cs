using WinRedisClient.Core.Localization;
using WinRedisClient.Core.Models;

namespace WinRedisClient.Redis;

public sealed partial class RedisService
{
    private const int MaxIdleSessions = 3;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Dictionary<Guid, IdleSession> _idle = [];
    private sealed record IdleSession(RedisSession Session, long Since);
    private bool _disposed;

    public Task ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default) =>
        ActivateAsync(profile, retain: false, cancellationToken);

    public Task<TimeSpan> SwitchSessionAsync(ConnectionProfile profile, CancellationToken cancellationToken = default) =>
        ActivateAsync(profile, retain: true, cancellationToken);

    private RedisSession? Detach()
    {
        var session = _session;
        _session = null;
        // 复用物理连接也必须撤销原工作区签发的命令确认。
        Interlocked.Increment(ref _sessionVersion);
        return session;
    }

    private bool Usable(IdleSession entry) =>
        _clock.GetElapsedTime(entry.Since) < IdleTimeout && entry.Session.IsConnected;

    private async Task<TimeSpan> ActivateAsync(ConnectionProfile profile, bool retain, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var previous = Detach();
            _idle.Remove(profile.Id, out var candidate);
            if (previous != null)
            {
                if (retain && previous.IsConnected && previous.Profile.Id != profile.Id)
                    _idle.Add(previous.Profile.Id, new(previous, _clock.GetTimestamp()));
                else
                    await ReleaseAsync(previous).ConfigureAwait(false);
            }
            await PruneCoreAsync().ConfigureAwait(false);

            if (candidate != null)
            {
                // 分组是本地目录信息。其他配置（包括凭据、只读和环境）变化一律重建。
                var saved = candidate.Session.Profile;
                if (retain && Usable(candidate) && (saved with { Group = profile.Group }) == profile)
                {
                    try
                    {
                        var latency = await candidate.Session.Db.PingAsync()
                            .WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                        _session = candidate.Session;
                        Interlocked.Increment(ref _sessionVersion);
                        return latency;
                    }
                    catch (Exception ex)
                    {
                        // 仅重试连接，不重放业务命令。取消时先关闭旧会话再退出。
                        System.Diagnostics.Trace.TraceInformation("Idle Redis session probe failed: {0}", ex.GetType().Name);
                    }
                }
                await ReleaseAsync(candidate.Session).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            var created = await _factory.CreateAsync(profile, token).ConfigureAwait(false);
            if (created is not RedisSession session)
            {
                await created.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException(Loc.T("无法识别 Redis 会话实现"));
            }
            try
            {
                var latency = await session.Db.PingAsync().WaitAsync(token).ConfigureAwait(false);
                _session = session;
                Interlocked.Increment(ref _sessionVersion);
                return latency;
            }
            catch
            {
                await ReleaseAsync(session).ConfigureAwait(false);
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    private async Task PruneCoreAsync()
    {
        foreach (var pair in _idle.Where(p => !Usable(p.Value)).ToArray())
            await RemoveIdleAsync(pair.Key).ConfigureAwait(false);
        while (_idle.Count > MaxIdleSessions)
            await RemoveIdleAsync(_idle.MinBy(p => p.Value.Since).Key).ConfigureAwait(false);
    }

    // 只看本地连接状态，不向后台实例发送检测或监控命令。
    public async Task<IReadOnlyDictionary<Guid, int>> PruneIdleSessionsAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await PruneCoreAsync().ConfigureAwait(false);
            return _idle.ToDictionary(p => p.Key, p => p.Value.Session.Database);
        }
        finally { _lifecycle.Release(); }
    }

    private static async Task ReleaseAsync(RedisSession session)
    {
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Redis session disposal: {0}", ex.GetType().Name); }
    }

    private async Task RemoveIdleAsync(Guid id)
    {
        if (_idle.Remove(id, out var entry))
            await ReleaseAsync(entry.Session).ConfigureAwait(false);
    }

    public async Task CloseIdleSessionsAsync(Guid? connectionId = null)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (connectionId is { } id) await RemoveIdleAsync(id).ConfigureAwait(false);
            else await CloseAllIdleAsync().ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    private Task CloseAllIdleAsync()
    {
        var entries = _idle.Values.ToArray();
        _idle.Clear();
        return Task.WhenAll(entries.Select(e => ReleaseAsync(e.Session)));
    }

    public async Task DisconnectAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Detach() is { } session) await ReleaseAsync(session).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            var active = Detach();
            await Task.WhenAll(CloseAllIdleAsync(), active == null ? Task.CompletedTask : ReleaseAsync(active))
                .ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }
}
