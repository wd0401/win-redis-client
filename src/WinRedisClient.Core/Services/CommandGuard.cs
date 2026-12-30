using System.Globalization;
using System.Text;
using WinRedisClient.Core.Abstractions;
using WinRedisClient.Core.Localization;
using WinRedisClient.Core.Models;

namespace WinRedisClient.Core.Services;

public enum CommandAction { Allow, Confirm, Block }

public sealed record CommandDecision(CommandAction Action, string Reason);

/// <summary>Workload risk is independent of read/write permission. Unknown shapes fail closed on protected endpoints.</summary>
public static class CommandGuard
{
    public static bool Protected(ConnectionProfile? profile) =>
        profile?.Environment is not (EnvironmentTag.Development or EnvironmentTag.Testing or EnvironmentTag.Staging);

    public static bool CanPreload(ConnectionProfile? profile) =>
        profile is { AutoLoadKeys: true } && !Protected(profile);

    // 自定义环境只允许按用户配置加载一页。仍使用受保护的批量上限和写入检查。
    public static bool CanLoadBrowserPage(ConnectionProfile? profile) =>
        CanPreload(profile) || profile is { Environment: EnvironmentTag.Custom, AutoLoadKeys: true };

    public static bool Oversized(IReadOnlyList<string> args) =>
        args.Count > 128 || args.Sum(a => (long)Encoding.UTF8.GetByteCount(a)) > 256 * 1024;

    public static CommandDecision Evaluate(string command, IReadOnlyList<string> args, ConnectionProfile? profile)
    {
        var name = command.Trim().ToUpperInvariant();
        var sub = args.Count > 0 ? args[0].Trim().ToUpperInvariant() : "";
        var production = Protected(profile);
        var risk = CommandRiskClassifier.Classify(name, args);
        CommandDecision Risk(string reason) => new(production ? CommandAction.Block : CommandAction.Confirm, reason);

        if (name is "BLPOP" or "BRPOP" or "BLMOVE" or "BRPOPLPUSH" or "BLMPOP" or "BZMPOP" or "BZPOPMIN"
            or "BZPOPMAX" or "WAIT" or "WAITAOF" or "SUBSCRIBE" or "PSUBSCRIBE" or "SSUBSCRIBE" or "MONITOR"
            || name is "XREAD" or "XREADGROUP" && args.Any(a => a.Equals("BLOCK", StringComparison.OrdinalIgnoreCase)))
            return new(CommandAction.Block, Loc.T("等待或订阅会占用共享连接，请使用独立连接和有限超时。"));

        if (name is "SELECT" or "AUTH" or "HELLO" or "MULTI" or "EXEC" or "WATCH" or "UNWATCH" or "DISCARD"
            or "RESET" or "QUIT" or "SYNC" or "PSYNC" or "REPLCONF" or "READONLY" or "READWRITE"
            || name == "CLIENT" && sub is "REPLY" or "TRACKING" or "CACHING" or "SETNAME")
            return new(CommandAction.Block, Loc.T("该命令会改变共享连接状态，请使用连接管理和 DB 切换入口。"));

        if (Oversized(args))
            return new(CommandAction.Block, Loc.T("参数过多或超过 256 KiB，请拆分操作。"));
        if (name == "CLIENT" && sub == "PAUSE")
            return Risk(Loc.T("该命令会暂停其他客户端的请求，影响整个实例。"));
        if (name == "KEYS")
            return Risk(Loc.T("遍历整个数据库可能阻塞其他请求。请改用数据浏览页的限量扫描。"));
        if (name is "HGETALL" or "HKEYS" or "HVALS" or "SMEMBERS" or "LRANGE" or "ZRANGE" or "ZREVRANGE"
            or "XRANGE" or "XREVRANGE" or "ZRANGEBYSCORE" or "ZRANGEBYLEX" or "MGET" or "HMGET" or "GET" or "HGET")
        {
            if (!BoundedRange(name, args))
            {
                return Risk(Loc.T("读取范围、偏移或返回大小不可控。请用限量预览、分页或先查询数量。"));
            }
        }
        else if (name is "SCAN" or "HSCAN" or "SSCAN" or "ZSCAN")
        {
            if (!BoundedScan(name, args))
                return Risk(Loc.T("扫描范围过大或参数未知，请用 COUNT 100 以内的单页扫描。"));
        }
        else if (name == "MEMORY")
        {
            if (sub != "USAGE" || !(args.Count == 2 || args.Count == 4 &&
                args[2].Equals("SAMPLES", StringComparison.OrdinalIgnoreCase) && Positive(args[3], 10)))
                return Risk(Loc.T("完整采样可能遍历整个集合，请保留默认采样。"));
        }
        else if (!SmallCommand(name, sub, args))
        {
            if (name is "DEL" or "RENAME" or "SET" or "GETSET" or "SETEX" or "PSETEX" or "GETDEL")
            {
                if (!(name == "SET" && args.Count == 3 && args[2].Equals("NX", StringComparison.OrdinalIgnoreCase)))
                    return Risk(Loc.T("覆盖或同步删除大 Key 可能造成延迟。请使用受控编辑、SET NX 或单键 UNLINK。"));
            }
            else return Risk(Loc.T("该操作可能阻塞实例、批量处理数据或执行未审查的命令。"));
        }

        if (risk >= CommandRiskLevel.BatchOrScript || name == "UNLINK" || production && risk > CommandRiskLevel.ReadOnly)
            return new(CommandAction.Confirm, Loc.T("操作会修改数据，请核对目标。"));
        return new(CommandAction.Allow, "");
    }

    private static bool Positive(string text, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 && value <= max;

    private static bool BoundedRange(string name, IReadOnlyList<string> args) =>
        args.Count == 3 && name is "LRANGE" or "ZRANGE" or "ZREVRANGE" &&
        int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var start) && start <= 1000 &&
        int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var end) &&
        end >= start && end - start < 100;

    private static bool BoundedScan(string name, IReadOnlyList<string> args)
    {
        var cursor = name == "SCAN" ? 0 : 1;
        if (args.Count <= cursor || !ulong.TryParse(args[cursor], out _)) return false;
        for (int i = cursor + 1; i < args.Count; i += 2)
        {
            if (i + 1 >= args.Count) return false;
            var option = args[i].ToUpperInvariant();
            if (option == "COUNT" && Positive(args[i + 1], 100)) continue;
            if (option == "MATCH" && args[i + 1].Length <= 128) continue;
            if (option == "TYPE" && name == "SCAN") continue;
            return false;
        }
        return true;
    }

    private static bool SmallCommand(string name, string sub, IReadOnlyList<string> args) => name switch
    {
        "PING" or "ECHO" or "DBSIZE" or "TIME" or "LASTSAVE" or "TYPE" or "TTL" or "PTTL" or "STRLEN"
            or "HLEN" or "HEXISTS" or "LLEN" or "SCARD" or "SISMEMBER" or "ZSCORE" or "ZCARD" or "ZCOUNT"
            or "ZRANK" or "ZREVRANK" or "XLEN" or "GETBIT" or "EXISTS" or "INFO" or "RANDOMKEY" => true,
        "GETRANGE" => args.Count == 3 && int.TryParse(args[1], out var start) && start >= 0 &&
            int.TryParse(args[2], out var end) && end >= start && end - start < 256 * 1024,
        "CLIENT" => sub is "ID" or "INFO" or "GETNAME",
        "ACL" => sub == "WHOAMI",
        "SLOWLOG" => sub == "LEN" || sub == "GET" && args.Count == 2 && Positive(args[1], 128),
        "UNLINK" => args.Count == 1,
        "LSET" or "LINDEX" => args.Count >= 2 && int.TryParse(args[1], out var index) && index is >= -1000 and <= 1000,
        "HSET" or "HDEL" or "SADD" or "SREM" or "ZADD" or "ZREM" or "LPUSH" or "RPUSH" or "XDEL" or "SETNX"
            or "HSETNX" or "INCR" or "DECR" or "INCRBY" or "DECRBY" or "HINCRBY" or "PERSIST" or "RENAMENX" => args.Count <= 20,
        "EXPIRE" or "PEXPIRE" => args.Count >= 2 && long.TryParse(args[1], out var n) && n > 0,
        _ => false
    };
}

/// <summary>Single-use approval scoped to a command and one connection generation.</summary>
public sealed class CommandApproval
{
    private readonly IRedisService _service;
    private readonly long _version;
    private readonly int _db;
    private readonly string _name;
    private readonly string[] _args;
    private long _approvedAt;
    private int _used;

    private CommandApproval(IRedisService service, string name, string[] args)
    {
        _service = service;
        _version = service.SessionVersion;
        _db = service.Database;
        _name = name;
        _args = [.. args];
    }

    public static async Task<CommandApproval?> RequestAsync(IRedisService service, string name, string[] args, Func<Task<bool>> prompt)
    {
        var pending = new CommandApproval(service, name, args);
        if (!await prompt() || !pending.Matches(service, name, args)) return null;
        pending._approvedAt = Environment.TickCount64;
        return pending;
    }

    private bool Matches(IRedisService service, string name, string[] args) =>
        ReferenceEquals(_service, service) && service.IsConnected && _version == service.SessionVersion &&
        _db == service.Database && _name == name && _args.SequenceEqual(args, StringComparer.Ordinal);

    public bool TryConsume(IRedisService service, string name, string[] args) =>
        Interlocked.Exchange(ref _used, 1) == 0 && Environment.TickCount64 - _approvedAt <= 30_000 && Matches(service, name, args);
}
