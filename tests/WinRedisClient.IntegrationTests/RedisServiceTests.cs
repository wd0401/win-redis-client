using System.Text;
using WinRedisClient.Core.Models;
using WinRedisClient.Core.Abstractions;
using WinRedisClient.Core.Services;
using WinRedisClient.Redis;
using WinRedisClient.Transport;

namespace WinRedisClient.IntegrationTests;

public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WINREDIS_TEST_PORT")))
            Skip = "Set WINREDIS_TEST_PORT to run against an isolated local Redis instance.";
    }
}

/// <summary>
/// 针对本机隔离 Redis（WINREDIS_TEST_PORT）的集成测试：扫描分页、读值、写入保护、TTL 保持与集合分页。
/// 每个用例使用独立前缀，结束后清理，不会修改既有业务 Key。
/// </summary>
public class RedisServiceTests
{
    private const string Host = "127.0.0.1";
    private static int Port => int.TryParse(Environment.GetEnvironmentVariable("WINREDIS_TEST_PORT"), out var port)
        && port is > 0 and <= 65535 ? port
        : throw new InvalidOperationException("Set WINREDIS_TEST_PORT to an isolated local Redis port.");

    private static RedisService CreateService()
        => new(new RedisSessionFactory(new SshTunnelService()));

    private static ConnectionProfile LocalProfile(
        bool readOnly = false,
        EnvironmentTag environment = EnvironmentTag.Development) => new()
    {
        Id = Guid.NewGuid(),
        Name = "integration-local",
        Environment = environment,
        Host = Host,
        Port = Port,
        ReadOnly = readOnly,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        CommandTimeout = TimeSpan.FromSeconds(15),
    };

    private static string NewPrefix() => "winredis:it:" + Guid.NewGuid().ToString("N")[..10];

    private sealed class CountingFactory : IRedisSessionFactory
    {
        private readonly RedisSessionFactory _inner = new(new SshTunnelService());
        public List<IRedisSession> Created { get; } = [];
        public async Task<IRedisSession> CreateAsync(ConnectionProfile profile, CancellationToken token = default)
        {
            var session = await _inner.CreateAsync(profile, token);
            Created.Add(session);
            return session;
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public long Now { get; set; }
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1000;
    }

    [RedisFact]
    public async Task WarmSwitch_ReusesSessionAndRestoresDatabase_ButInvalidatesApprovals()
    {
        var factory = new CountingFactory();
        await using var service = new RedisService(factory);
        var a = LocalProfile();
        var b = LocalProfile(readOnly: true) with { Database = 2 };
        await service.SwitchSessionAsync(a);
        Assert.True(service.SelectDatabase(4));
        var version = service.SessionVersion;
        var approval = await CommandApproval.RequestAsync(service, "SET", ["test", "value"], () => Task.FromResult(true));
        Assert.NotNull(approval);
        await service.SwitchSessionAsync(b);
        Assert.Equal(2, service.Database);
        Assert.True(service.CurrentProfile!.ReadOnly);
        Assert.Equal(4, (await service.PruneIdleSessionsAsync())[a.Id]);

        await service.SwitchSessionAsync(a with { Group = "moved" });
        Assert.Equal(2, factory.Created.Count);
        Assert.Equal(4, service.Database);
        Assert.True(service.SessionVersion > version);
        Assert.False(approval.TryConsume(service, "SET", ["test", "value"]));
        Assert.False(service.CurrentProfile!.ReadOnly);
        Assert.Equal(2, (await service.PruneIdleSessionsAsync())[b.Id]);
        await service.CloseIdleSessionsAsync(b.Id);
        Assert.Empty(await service.PruneIdleSessionsAsync());
        Assert.True(service.IsConnected);
        Assert.Equal(4, service.Database);
        await service.SwitchSessionAsync(b);
        Assert.Equal(3, factory.Created.Count);
        await service.SwitchSessionAsync(a with { ReadOnly = true });
        Assert.Equal(4, factory.Created.Count);
        Assert.True(service.CurrentProfile!.ReadOnly);
        Assert.Equal(a.Database, service.Database);
    }

    [RedisFact]
    public async Task IdleSessions_LimitAndExpireWithoutTouchingActive()
    {
        var clock = new TestClock();
        var factory = new CountingFactory();
        await using var service = new RedisService(factory, clock);
        var profiles = Enumerable.Range(0, 5).Select(_ => LocalProfile()).ToArray();
        foreach (var profile in profiles)
        {
            clock.Now += 100;
            await service.SwitchSessionAsync(profile);
        }
        var retained = await service.PruneIdleSessionsAsync();
        Assert.Equal(3, retained.Count);
        Assert.DoesNotContain(profiles[0].Id, retained.Keys);
        Assert.Contains(profiles[1].Id, retained.Keys);
        await service.SwitchSessionAsync(profiles[1]);
        Assert.Equal(5, factory.Created.Count);
        clock.Now += 600_000;
        Assert.Empty(await service.PruneIdleSessionsAsync());
        Assert.True(service.IsConnected);
        await service.SwitchSessionAsync(profiles[2]);
        Assert.Equal(6, factory.Created.Count);
        await service.DisposeAsync();
        Assert.False(service.IsConnected);
        Assert.Empty(await service.PruneIdleSessionsAsync());
    }

    [RedisFact]
    public async Task WarmSwitch_ReopensDroppedConnectionAndKeepsExplicitDisconnectCold()
    {
        var factory = new CountingFactory();
        await using var service = new RedisService(factory);
        var a = LocalProfile();
        var b = LocalProfile();
        await service.SwitchSessionAsync(a);
        await service.SwitchSessionAsync(b);
        await factory.Created[0].DisposeAsync();
        await service.SwitchSessionAsync(a);
        Assert.True(service.IsConnected);
        Assert.Equal(3, factory.Created.Count);
        await service.DisconnectAsync();
        await service.SwitchSessionAsync(a);
        Assert.Equal(4, factory.Created.Count);
    }

    [RedisFact]
    public async Task Connect_ReportsServerVersion_AndDatabaseSize()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        Assert.True(service.IsConnected);
        Assert.NotNull(service.CurrentProfile);

        var version = await service.GetServerVersionAsync();
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Contains(".", version!);

        var size = await service.GetDatabaseSizeAsync();
        Assert.True(size >= 0);

        var ping = await service.PingAsync();
        Assert.True(ping >= TimeSpan.Zero);

        await service.DisconnectAsync();
        Assert.False(service.IsConnected);
    }

    [RedisFact]
    public async Task ScanPage_PaginatesWithoutDuplicates_AndFiltersByPattern()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        var prefix = NewPrefix();
        try
        {
            for (var i = 0; i < 25; i++)
            {
                var created = await service.CreateKeyAsync($"{prefix}:{i:D2}", "string", [$"v{i}"]);
                Assert.Equal(ExecutionOutcome.Success, created.Outcome);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var cursor = 0L;
            var pages = 0;
            while (pages < 200)
            {
                var page = await service.ScanPageAsync($"{prefix}:*", 5, cursor);
                foreach (var key in page.Keys)
                    Assert.True(seen.Add(key.DisplayKey), "SCAN 返回了重复 Key：" + key.DisplayKey);

                cursor = page.NextCursor;
                pages++;
                if (page.IsComplete) break;
            }

            Assert.Equal(25, seen.Count);
            Assert.All(seen, key => Assert.StartsWith(prefix + ":", key));
        }
        finally
        {
            await CleanupPrefixAsync(service, prefix);
        }

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task Metadata_StringRead_AndPreserveTtl()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        var key = NewPrefix() + ":string";
        try
        {
            var created = await service.CreateKeyAsync(key, "string", ["v1"], TimeSpan.FromSeconds(120));
            Assert.Equal(ExecutionOutcome.Success, created.Outcome);

            var meta = await service.GetMetadataAsync(key, includeSize: true);
            Assert.NotNull(meta);
            Assert.Equal("string", meta!.Type);
            Assert.True(meta.TimeToLive is { TotalSeconds: > 60 });
            Assert.True(meta.SizeBytes is > 0);

            var read = await service.GetStringBytesAsync(key, 1024);
            Assert.NotNull(read);
            Assert.Equal("v1", Encoding.UTF8.GetString(read!.Data));

            // 不带 TTL 更新时保留剩余过期时间
            var updated = await service.SetStringAsync(key, Encoding.UTF8.GetBytes("v2"), null, preserveTtl: true);
            Assert.Equal(ExecutionOutcome.Success, updated.Outcome);

            var after = await service.GetMetadataAsync(key, includeSize: false);
            Assert.NotNull(after);
            Assert.True(after!.TimeToLive is { TotalSeconds: > 0 });
            Assert.True(after.TimeToLive <= TimeSpan.FromSeconds(120));

            var reread = await service.GetStringBytesAsync(key, 1024);
            Assert.Equal("v2", Encoding.UTF8.GetString(reread!.Data));
        }
        finally
        {
            await service.DeleteKeyAsync(key, confirmed: true);
        }

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task CollectionPage_HashPagination_CoversAllFields()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        var key = NewPrefix() + ":hash";
        try
        {
            var created = await service.CreateKeyAsync(key, "hash", ["f0", "v0"]);
            Assert.Equal(ExecutionOutcome.Success, created.Outcome);

            var set1 = await service.ExecuteArgsAsync("HSET", [key, "f1", "v1"], CommandRiskLevel.SingleWrite);
            var set2 = await service.ExecuteArgsAsync("HSET", [key, "f2", "v2"], CommandRiskLevel.SingleWrite);
            Assert.Equal(ExecutionOutcome.Success, set1.Outcome);
            Assert.Equal(ExecutionOutcome.Success, set2.Outcome);

            var seenFields = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await service.GetCollectionPageAsync(key, "hash", cursor, 2);
                Assert.Null(page.Error);
                Assert.Equal(3, page.TotalCount);
                foreach (var item in page.Items)
                    Assert.True(seenFields.Add(item.Field));

                cursor = page.NextCursor;
                pages++;
            } while (cursor is not null && pages < 20);

            Assert.Equal(3, seenFields.Count);
            Assert.Contains("f0", seenFields);
            Assert.Contains("f1", seenFields);
            Assert.Contains("f2", seenFields);
        }
        finally
        {
            await service.DeleteKeyAsync(key, confirmed: true);
        }

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task CreateKey_DoesNotOverwriteExistingKey()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        var existing = NewPrefix() + ":existing";
        var duplicate = NewPrefix() + ":duplicate";
        try
        {
            await service.CreateKeyAsync(existing, "string", ["origin"]);
            var second = await service.CreateKeyAsync(existing, "string", ["overwrite"]);
            Assert.Equal(ExecutionOutcome.Failure, second.Outcome);
            Assert.Equal("target_exists", second.ErrorCode);

            var read = await service.GetStringBytesAsync(existing, 64);
            Assert.Equal("origin", Encoding.UTF8.GetString(read!.Data));

            // RENAMENX：目标已存在时拒绝
            await service.CreateKeyAsync(duplicate, "string", ["other"]);
            var rename = await service.RenameKeyAsync(existing, duplicate, confirmed: true);
            Assert.Equal(ExecutionOutcome.Failure, rename.Outcome);
            Assert.Equal("target_exists", rename.ErrorCode);

            var renamed = await service.RenameKeyAsync(existing, existing + ":renamed", confirmed: true);
            Assert.Equal(ExecutionOutcome.Success, renamed.Outcome);
        }
        finally
        {
            foreach (var item in new[] { existing, existing + ":renamed", duplicate })
                await service.DeleteKeyAsync(item, true);
        }

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task SetTtl_AndPersist_AreReflectedInMetadata()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        var key = NewPrefix() + ":ttl";
        try
        {
            await service.CreateKeyAsync(key, "string", ["v"]);

            var expire = await service.SetTtlAsync(key, TimeSpan.FromSeconds(90));
            Assert.Equal(ExecutionOutcome.Success, expire.Outcome);

            var withTtl = await service.GetMetadataAsync(key, includeSize: false);
            Assert.True(withTtl!.TimeToLive is { TotalSeconds: > 60 });

            var persist = await service.SetTtlAsync(key, null);
            Assert.Equal(ExecutionOutcome.Success, persist.Outcome);

            var persisted = await service.GetMetadataAsync(key, includeSize: false);
            Assert.Null(persisted!.TimeToLive);
        }
        finally
        {
            await service.DeleteKeyAsync(key, confirmed: true);
        }

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task ReadOnlyProfile_BlocksWrites_AllowsReads()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile(readOnly: true));

        var info = await service.GetInfoAsync();
        Assert.Contains("redis_version", info.Fields.Keys);

        var write = await service.ExecuteArgsAsync("SET", ["ro:test", "1"], CommandRiskLevel.SingleWrite);
        Assert.Equal(ExecutionOutcome.Failure, write.Outcome);
        Assert.Equal("readonly_mode", write.ErrorCode);

        var delete = await service.DeleteKeyAsync("ro:test", confirmed: true);
        Assert.Equal(ExecutionOutcome.Failure, delete.Outcome);
        Assert.Equal("readonly_mode", delete.ErrorCode);
        var readOnlyKey = NewPrefix() + ":readonly";
        Assert.Equal("readonly_mode", (await service.SetTtlAsync(readOnlyKey, null, confirmed: true)).ErrorCode);
        Assert.Equal("readonly_mode", (await service.CreateKeyAsync(readOnlyKey, "string", ["x"],
            overwrite: true, confirmed: true)).ErrorCode);

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task ProductionProfile_RequiresConfirmationForDestructiveWrites()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile(environment: EnvironmentTag.Production));

        var key = NewPrefix() + ":prod";
        try
        {
            Assert.Equal("production_confirmation_required",
                (await service.CreateKeyAsync(key, "string", ["v"])).ErrorCode);
            var create = await service.CreateKeyAsync(key, "string", ["v"], confirmed: true);
            Assert.Equal(ExecutionOutcome.Success, create.Outcome);
            Assert.Equal("production_confirmation_required",
                (await service.SetTtlAsync(key, TimeSpan.FromMinutes(1))).ErrorCode);
            Assert.True((await service.SetTtlAsync(key, TimeSpan.FromMinutes(1), confirmed: true)).IsSuccess);

            var blocked = await service.DeleteKeyAsync(key, confirmed: false);
            Assert.Equal(ExecutionOutcome.Failure, blocked.Outcome);
            Assert.Equal("production_confirmation_required", blocked.ErrorCode);

            var confirmed = await service.DeleteKeyAsync(key, confirmed: true);
            Assert.Equal(ExecutionOutcome.Success, confirmed.Outcome);
        }
        finally
        {
            await service.DeleteKeyAsync(key, confirmed: true);
        }

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task BatchAndHighRiskCommands_RequireBoundApproval()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        var blocked = await service.ExecuteArgsAsync("FLUSHDB", [], CommandRiskLevel.BatchOrScript);
        Assert.Equal(ExecutionOutcome.Failure, blocked.Outcome);
        Assert.Equal("confirmation_required", blocked.ErrorCode);

        var eval = await service.ExecuteArgsAsync("EVAL", ["return 1", "0"], CommandRiskLevel.HighRisk);
        Assert.Equal(ExecutionOutcome.Failure, eval.Outcome);
        Assert.Equal("confirmation_required", eval.ErrorCode);

        var noBypass = await service.ExecuteArgsAsync("EVAL", ["return 1", "0"], confirmed: true);
        Assert.Equal("confirmation_required", noBypass.ErrorCode);
        var key = NewPrefix();
        Task<CommandApproval?> Permit() => CommandApproval.RequestAsync(service, "HGETALL", [key], () => Task.FromResult(true));
        var permitted = await Permit();
        Assert.True((await service.ExecuteArgsAsync("HGETALL", [key], approval: permitted)).IsSuccess);
        Assert.Equal("confirmation_required", (await service.ExecuteArgsAsync("HGETALL", [key], approval: permitted)).ErrorCode);
        Assert.Equal("confirmation_required", (await service.ExecuteArgsAsync("HGETALL", [key + "x"], approval: await Permit())).ErrorCode);
        var old = await Permit();
        service.SelectDatabase(1);
        service.SelectDatabase(0);
        Assert.Equal("confirmation_required", (await service.ExecuteArgsAsync("HGETALL", [key], approval: old)).ErrorCode);

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task ProductionChecksLimitsEvenWithConfirmation()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile(environment: EnvironmentTag.Production));
        var key = NewPrefix();
        try
        {
            Assert.Equal("command_blocked", (await service.ExecuteArgsAsync("HGETALL", [key], confirmed: true)).ErrorCode);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                service.GetMetadataBatchAsync(Enumerable.Repeat(key, 21).ToArray()));
            Assert.Equal("confirmation_required", (await service.ExecuteArgsAsync("HSET", [key, "f", "v"], confirmed: true)).ErrorCode);
            Assert.True((await service.CreateKeyAsync(key, "string", ["initial"], TimeSpan.FromMinutes(5), confirmed: true)).IsSuccess);
            Assert.True((await service.SetStringAsync(key, "new"u8.ToArray(), confirmed: true)).IsSuccess);
            Assert.True((await service.GetMetadataAsync(key))?.TimeToLive > TimeSpan.Zero);
            Assert.Equal("command_blocked", (await service.CreateKeyAsync(key, "set", ["v"], overwrite: true, confirmed: true)).ErrorCode);
            Assert.Equal("command_blocked", (await service.ListRemoveAtAsync(key, 0, true)).ErrorCode);
            Assert.Equal("new", Encoding.UTF8.GetString((await service.GetStringBytesAsync(key, 10))!.Data));
        }
        finally { await service.DeleteKeyAsync(key, true); }
    }

    [RedisFact]
    public async Task Info_And_SlowLog_AreReadable()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());

        var info = await service.GetInfoAsync();
        Assert.False(string.IsNullOrWhiteSpace(info.RawText));
        Assert.Contains("redis_version", info.Fields.Keys);
        Assert.NotEmpty(info.Sections);

        var slowLog = await service.GetSlowLogAsync(10);
        Assert.NotNull(slowLog);

        await service.DisconnectAsync();
    }

    [RedisFact]
    public async Task Disconnect_WhenNotConnected_IsNoOp()
    {
        await using var service = CreateService();
        await service.DisconnectAsync();
        Assert.False(service.IsConnected);

        var result = await service.DeleteKeyAsync("whatever", confirmed: true);
        Assert.Equal(ExecutionOutcome.Failure, result.Outcome);
        Assert.Equal("not_connected", result.ErrorCode);
    }

    [RedisFact]
    public async Task ReplacePreservesExistingKeyOnErrorAndCommitsValueAndExpiryTogether()
    {
        await using var service = CreateService();
        await service.ConnectAsync(LocalProfile());
        var key = NewPrefix() + ":replace";
        try
        {
            Assert.True((await service.CreateKeyAsync(key, "string", ["original"])).IsSuccess);
            Assert.Equal("already_persistent", (await service.SetTtlAsync(key, null)).ErrorCode);
            Assert.Equal("confirmation_required", (await service.CreateKeyAsync(key, "set", ["x"], overwrite: true)).ErrorCode);
            Assert.False((await service.CreateKeyAsync(key, "zset", ["x", "NaN"], overwrite: true, confirmed: true)).IsSuccess);
            Assert.Equal("original", System.Text.Encoding.UTF8.GetString((await service.GetStringBytesAsync(key, 128))!.Data));
            var result = await service.CreateKeyAsync(key, "set", ["a", "b"], TimeSpan.FromMinutes(1),
                overwrite: true, confirmed: true);
            Assert.True(result.IsSuccess, result.ErrorMessage);
            var meta = await service.GetMetadataAsync(key);
            Assert.Equal("set", meta!.Type);
            Assert.Equal(2, meta.ElementCount);
            Assert.True(meta.TimeToLive > TimeSpan.Zero);
            Assert.True((await service.DeleteKeyAsync(key, true)).IsSuccess);
            Assert.Equal("key_not_found", (await service.SetTtlAsync(key, TimeSpan.FromHours(1))).ErrorCode);
            Assert.Equal("key_not_found", (await service.CreateKeyAsync(key, "string", ["late"], overwrite: true, confirmed: true)).ErrorCode);
        }
        finally { await service.DeleteKeyAsync(key, true); }
    }

    private static async Task CleanupPrefixAsync(RedisService service, string prefix)
    {
        var cursor = 0L;
        var pages = 0;
        do
        {
            var page = await service.ScanPageAsync($"{prefix}:*", 200, cursor);
            foreach (var key in page.Keys)
                await service.DeleteKeyAsync(key.DisplayKey, confirmed: true);
            cursor = page.NextCursor;
            pages++;
            if (page.IsComplete) break;
        } while (pages < 50);
    }
}
