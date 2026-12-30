using System.Reflection;
using WinRedisClient.Core.Abstractions;
using WinRedisClient.Core.Models;
using WinRedisClient.Infrastructure;
using WinRedisClient.Presentation;
using WinRedisClient.Presentation.ViewModels;

namespace WinRedisClient.Core.Tests;

[Collection("AppServicesSequential")]
public sealed class BrowserWorkflowTests : IDisposable
{
    private readonly IRedisService? _previous = AppServices.Redis;
    private readonly MainWindowViewModel _shell = new();
    private readonly BrowserRedis _redis;
    private KeyBrowserViewModel Browser => _shell.Browser;

    public BrowserWorkflowTests()
    {
        AppServices.Redis = DispatchProxy.Create<IRedisService, BrowserRedis>();
        _redis = (BrowserRedis)AppServices.Redis;
        Browser.Configure(true, "test", 0, false, ":", true, true, false, Guid.NewGuid());
    }

    public void Dispose()
    {
        Browser.Reset();
        AppServices.Redis = _previous;
    }

    private static KeyMetadata Meta(string name) => new(name, "string", null, DateTimeOffset.UtcNow);

    private KeyItemViewModel Add(string name)
    {
        var item = new KeyItemViewModel(Meta(name));
        Browser.Keys.Add(item);
        Browser.ApplyLocalSearchNow();
        return item;
    }

    [Fact]
    public void SwitchingDatabaseInvalidatesSearchSnapshot()
    {
        Browser.SelectedKey = Add("only:db0");
        Browser.SearchMode = "全匹配";
        Browser.UpdateDatabase(1);
        Browser.Reset();
        Add("only:db1");
        Browser.SearchMode = "模糊匹配";
        Assert.Equal("only:db1", Assert.Single(Browser.Keys).Name);
        Assert.Null(Browser.SelectedKey);
    }

    [Fact]
    public async Task StaleOpenCannotReturnAfterRoundTripToSameDb()
    {
        var pending = new TaskCompletionSource<KeyMetadata?>();
        _redis.Read = _ => pending.Task;
        var open = Browser.OpenKeyAsync("old");
        Browser.UpdateDatabase(1);
        Browser.Reset();
        Browser.UpdateDatabase(0);
        Browser.Reset();
        pending.SetResult(Meta("old"));
        await open;
        Assert.Empty(Browser.Keys);
        Assert.Null(Browser.SelectedKey);
    }

    [Fact]
    public void FilteringDoesNotDiscardEditor()
    {
        Browser.SelectedKey = Add("draft");
        _shell.Detail.EditorText = "unsaved";
        Browser.TypeFilter = "hash";
        Assert.True(_shell.Detail.IsDirty);
        Assert.Equal("unsaved", _shell.Detail.EditorText);
    }

    [Fact]
    public async Task LatestSelectionWinsDuringLoad()
    {
        var pending = new TaskCompletionSource<KeyMetadata?>();
        _redis.Read = name => name == "a" ? pending.Task : Task.FromResult<KeyMetadata?>(Meta(name));
        Browser.SelectedKey = Add("a");
        Browser.SelectedKey = Add("b");
        Browser.SelectedKey = Add("c");
        pending.SetResult(Meta("a"));
        await Task.Yield();
        Assert.Equal("c", _shell.Detail.KeyName);
        Assert.Equal("c", _shell.Detail.EditorText);
    }

    [Fact]
    public void EmptySegmentDoesNotCollideWithDisplayLabel()
    {
        Add("a::b");
        Add("a:(空):b");
        Assert.Equal(2, Assert.Single(Browser.TreeRoots).LeafCount);
    }

    [Fact]
    public async Task CancelAndRetryDoesNotDropUncommittedPage()
    {
        Browser.HasMore = true;
        _redis.OnBatch = () => Browser.CancelScanCommand.Execute(null);
        await Browser.LoadMoreCommand.ExecuteAsync(null);
        Assert.Empty(Browser.Keys);
        _redis.OnBatch = null;
        await Browser.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal("retry", Assert.Single(Browser.Keys).Name);
    }

    [Theory]
    [InlineData(" 你好:?[*] ")]
    [InlineData("User:42")]
    [InlineData(" ")]
    public async Task ExactLookupIsLiteralAndRestoresFilters(string key)
    {
        var previous = Add("before");
        Browser.SelectedKey = previous;
        Browser.TypeFilter = "string";
        Browser.HasMore = true;
        Browser.BeginExactSearch();
        Browser.SearchText = key;
        Assert.True(await Browser.OpenKeyAsync(key));
        Assert.Equal(key, Browser.SelectedKey?.Name);
        Assert.Equal(key, _shell.Detail.KeyName);
        Assert.Equal(0, _redis.Scans);
        Browser.ReturnFromExact();
        Assert.Same(previous, Browser.SelectedKey);
        Assert.True(Browser.HasMore);
        Assert.Equal("string", Browser.TypeFilter);
        Assert.Empty(Browser.SearchText);
        Assert.Equal(0, _redis.Scans);
    }

    [Fact]
    public async Task EmptyExactLookupAndTypingDoNotScan()
    {
        Browser.BeginExactSearch();
        await Browser.RefreshCommand.ExecuteAsync(null);
        Browser.SearchText = "x*";
        await Task.Delay(400);
        Assert.Empty(Browser.Keys);
        Assert.Equal(0, _redis.Scans);
    }

    [Fact]
    public async Task NewLookupSupersedesOldResultAndError()
    {
        var pending = new TaskCompletionSource<KeyMetadata?>();
        _redis.Read = key => key == "first" ? pending.Task : Task.FromResult<KeyMetadata?>(Meta(key));
        var first = Browser.OpenKeyAsync("first");
        await Browser.OpenKeyAsync("second");
        pending.SetException(new Exception("late failure"));
        Assert.False(await first);
        Assert.Equal("second", Browser.SelectedKey?.Name);
        Assert.Empty(Browser.ErrorText);
    }

    [Fact]
    public async Task CopyRawOnlyCopiesCompleteText()
    {
        var item = Add("source");
        Browser.SelectedKey = item;
        _shell.Detail.EditorText = "draft";
        var copies = new List<string>();
        Browser.CopyRequested += (_, text) => copies.Add(text);
        await Browser.CopyValueCommand.ExecuteAsync(item);
        _redis.Preview = new(999999, [65], 0, true, false);
        await Browser.CopyValueCommand.ExecuteAsync(item);
        _redis.Preview = new(2, [0, 1], 0, false, false);
        await Browser.CopyValueCommand.ExecuteAsync(item);
        Assert.Equal("source", Assert.Single(copies));
        Assert.Equal("draft", _shell.Detail.EditorText);
    }

    [Fact]
    public void DirectoryAndKeyHaveIndependentTargets()
    {
        Add("user");
        Add("user:1");
        var node = Assert.Single(Browser.TreeRoots);
        Assert.Null(node.Key);
        Assert.Equal(new[] { "user", "user:1" }, node.Children.Select(c => c.Key?.Name));
    }

    [Fact]
    public async Task FavoritesStaySeparateAcrossDatabasesAndPersist()
    {
        var old = AppServices.Settings;
        var oldStore = AppServices.SettingsStore;
        var path = Path.Combine(Path.GetTempPath(), $"wr-favorites-{Guid.NewGuid():N}.json");
        try
        {
            AppServices.SettingsStore = new JsonSettingsStore(path);
            AppServices.Settings = new AppSettings { RecentKeysEnabled = false };
            Browser.ToggleFavoriteCommand.Execute(Add("same"));
            Browser.UpdateDatabase(1);
            Browser.Reset();
            Browser.ToggleFavoriteCommand.Execute(Add("same"));
            var loaded = await AppServices.SettingsStore.LoadAsync();
            Assert.Equal(new[] { 1, 0 }, loaded.Favorites.Select(f => f.Database));
            await _shell.ClearFavoritesCommand.ExecuteAsync(null);
            Assert.Equal(2, AppServices.Settings.Favorites.Length); // no confirmation handler
        }
        finally
        {
            AppServices.SettingsStore = oldStore;
            AppServices.Settings = old;
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ExactLookupKeepsDraftOnCancelAndSaveFailure()
    {
        var original = Add("old");
        Browser.SelectedKey = original;
        _shell.Detail.EditorText = "draft";
        var save = false;
        _shell.ConfirmationRequested += (_, request) =>
        {
            request.SaveRequested = save;
            request.Complete(save);
        };
        Assert.False(await Browser.OpenKeyAsync("cancel"));
        Assert.Same(original, Browser.SelectedKey);
        save = true;
        Assert.False(await Browser.OpenKeyAsync("failed"));
        Assert.Same(original, Browser.SelectedKey);
        Assert.True(_shell.Detail.IsDirty);
        Assert.Equal("draft", _shell.Detail.EditorText);
        Assert.Equal("old", _redis.LastWrite);
    }

    [Fact]
    public async Task AppendingPageKeepsExistingBranchesAndMergesNewChildren()
    {
        Add("kept:1");
        Add("retry:child");
        var kept = Browser.TreeRoots.Single(r => r.Name == "kept");
        Browser.HasMore = true;
        await Browser.LoadMoreCommand.ExecuteAsync(null);
        Assert.Same(kept, Browser.TreeRoots.Single(r => r.Name == "kept"));
        var changed = Browser.TreeRoots.Single(r => r.Name == "retry");
        Assert.Equal(new[] { "retry", "retry:child" }, changed.Children.Select(c => c.Key?.Name));
        Assert.Equal(new[] { "kept:1", "retry", "retry:child" }, Browser.VisibleKeys.Select(k => k.Name));
    }

    [Fact]
    public async Task DeletionDuringExactLookupCannotResurrectFromSnapshot()
    {
        Add("old");
        Assert.True(await Browser.OpenKeyAsync("old"));
        await Browser.DeleteAsync(Browser.SelectedKey!, true);
        Browser.ReturnFromExact();
        Assert.Empty(Browser.Keys);
        Assert.Empty(Browser.TreeRoots);
    }

    [Fact]
    public async Task ExcessNamesStayAvailableWithoutRepeatingScan()
    {
        UseProduction();
        _redis.Page = new ScanPage(Enumerable.Range(0, 45)
            .Select(i => new KeyScanResult([], $"item:{i}")).ToArray(), 0, true);
        await Browser.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(20, Browser.Keys.Count);
        Assert.True(Browser.HasMore);
        Assert.True(await Browser.OpenKeyAsync("unloaded"));
        Browser.ReturnFromExact();
        await Browser.LoadMoreCommand.ExecuteAsync(null);
        await Browser.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(45, Browser.Keys.Count);
        Assert.False(Browser.HasMore);
        Assert.Equal(1, _redis.Scans);
        Assert.Equal([20,20,5], _redis.Batches);
    }

    [Theory]
    [InlineData("TYPE k")]
    [InlineData("GETRANGE k 0 1023")]
    [InlineData("SCAN 0 COUNT 20")]
    [InlineData("LRANGE list 0 9")]
    [InlineData("MEMORY USAGE k SAMPLES 5")]
    public async Task SmallBoundedCommandsAreNotInterrupted(string command)
    {
        UseProduction();
        var cli = new CliViewModel { IsConnected = true, Input = command };
        cli.ConfirmationRequested += (_, _) => throw new InvalidOperationException("Unexpected dialog");
        await cli.ExecuteCommand.ExecuteAsync(null);
        Assert.Equal(1, _redis.Executions);
    }

    [Fact]
    public async Task MissingConsentOrChangedSessionInvalidatesPermission()
    {
        UseProduction();
        _redis.Profile = _redis.Profile! with { Environment = EnvironmentTag.Development };
        var cli = new CliViewModel { IsConnected = true, Input = "HGETALL k" };
        await cli.ExecuteCommand.ExecuteAsync(null);
        Assert.Equal(0, _redis.Executions);
        cli.ConfirmationRequested += (_, request) =>
        {
            _redis.Generation++;
            request.Complete(true);
        };
        await cli.ExecuteCommand.ExecuteAsync(null);
        Assert.Equal(0, _redis.Executions);
    }

    [Theory]
    [InlineData("KEYS *", "one page")]
    [InlineData("HGETALL exact", "exact")]
    public async Task ChoosingSaferAlternativeDoesNotSendOriginal(string command, string expected)
    {
        UseProduction();
        string? opened = null;
        var cli = new CliViewModel
        {
            IsConnected = true, Input = command,
            PreviewKeyAsync = key => { opened = key; return Task.CompletedTask; },
            BrowsePageAsync = () => { opened = "one page"; return Task.CompletedTask; }
        };
        cli.ConfirmationRequested += (_, request) => request.Complete(true);
        await cli.ExecuteCommand.ExecuteAsync(null);
        Assert.Equal(expected, opened);
        Assert.Equal(0, _redis.Executions);
    }

    private void UseProduction()
    {
        _redis.Profile = new ConnectionProfile
        {
            Name = "isolated", Host = "localhost", Id = Guid.NewGuid(), Port = 1,
            Environment = EnvironmentTag.Production
        };
    }

    [Theory]
    [InlineData("HGETALL large")]
    [InlineData("SMEMBERS large")]
    [InlineData("LRANGE items 0 -1")]
    [InlineData("CLIENT PAUSE 1")]
    [InlineData("SCAN 0 COUNT 999999")]
    [InlineData("MEMORY USAGE data SAMPLES 0")]
    [InlineData("KEYS *")]
    [InlineData("BLPOP q 0")]
    [InlineData("XREAD BLOCK 500 STREAMS s $")]
    [InlineData("Zrange k 0 -1")]
    [InlineData("lrange k 100001 100002")]
    [InlineData("sAvE")]
    [InlineData("FLUSHALL")]
    [InlineData("client unknown")]
    [InlineData("SLOWLOG RESET")]
    [InlineData("EVAL script 0")]
    [InlineData("DEL large")]
    [InlineData("mget a b c")]
    public async Task ProductionConsoleNeverSendsBlockedCommands(string command)
    {
        UseProduction();
        var cli = new CliViewModel { IsConnected = true, Input = command };
        int prompts = 0;
        cli.ConfirmationRequested += (_, request) => { prompts++; request.Complete(true); };
        await cli.ExecuteCommand.ExecuteAsync(null);
        Assert.Equal(1, prompts);
        Assert.Equal(0, _redis.Executions);
        Assert.Equal(command, cli.Input);
    }

    [Theory]
    [InlineData(EnvironmentTag.Production, true, 0)]
    [InlineData(EnvironmentTag.Custom, false, 0)]
    [InlineData(EnvironmentTag.Custom, true, 20)]
    [InlineData(EnvironmentTag.Development, true, 35)]
    public async Task ScrollLoadsOnlyOneAllowedBatch(EnvironmentTag environment, bool enabled, int count)
    {
        UseProduction();
        _redis.Profile = _redis.Profile! with { Environment = environment, AutoLoadKeys = enabled };
        Browser.AutoLoadKeys = enabled;
        Browser.HasMore = true;
        _redis.Page = new ScanPage(Enumerable.Range(0, 35).Select(i => new KeyScanResult([], $"key:{i}")).ToList(), 0, true);
        await Browser.LoadNextOnScrollAsync();
        Assert.Equal(count, Browser.Keys.Count);
        Assert.Equal(count > 0 ? 1 : 0, _redis.Scans);
        if (count == 20)
        {
            await Browser.AutoLoadAsync();
            Assert.Equal(20, Browser.Keys.Count);
            Assert.True(Browser.HasMore);
            Browser.SearchText = "key";
            await Browser.LoadNextOnScrollAsync();
            Assert.Equal(20, Browser.Keys.Count);
        }
    }

    [Fact]
    public async Task LocalMiss_RequiresConsentAndEscapesLiteralPatternAcrossPages()
    {
        UseProduction();
        var browser = new KeyBrowserViewModel();
        browser.Configure(true, "test", 0, false, ":", false, false);
        browser.Keys.Add(new KeyItemViewModel(Meta("original")));
        browser.SearchText = "a*?[";
        browser.ApplyLocalSearchNow();
        Assert.True(browser.OfferDatabaseSearch);
        Assert.Equal(0, _redis.Scans);
        var prompts = 0;
        browser.ConfirmationRequested += (_, request) => request.Complete(++prompts == 2);
        await browser.SearchCurrentDatabaseCommand.ExecuteAsync(null);
        Assert.True(browser.IsLocalSearchMode);
        Assert.Equal(0, _redis.Scans);

        _redis.Pages.Enqueue(new ScanPage([], 123, false));
        _redis.Pages.Enqueue(new ScanPage([new([], "found:a*?[")], 0, true));
        await browser.SearchCurrentDatabaseCommand.ExecuteAsync(null);
        Assert.Equal("found:a*?[", Assert.Single(browser.VisibleKeys).Name);
        Assert.Equal(2, _redis.Scans);
        Assert.Equal(@"*a\*\?\[*", _redis.LastPattern);
        Assert.False(browser.HasMore);
        browser.SearchMode = browser.SearchModes[0];
        Assert.Equal("original", Assert.Single(browser.Keys).Name);
        Assert.Equal("a*?[", browser.SearchText);
    }

    [Fact]
    public async Task LocalMiss_ChangingQueryWhileConfirmingNeverScans()
    {
        UseProduction();
        var browser = new KeyBrowserViewModel();
        browser.Configure(true, "test", 0, false, ":", true, false);
        browser.SearchText = "abc";
        browser.ApplyLocalSearchNow();
        browser.ConfirmationRequested += (_, request) =>
        {
            browser.SearchText = "new query";
            request.Complete(true);
        };
        await browser.SearchCurrentDatabaseCommand.ExecuteAsync(null);
        Assert.Equal(0, _redis.Scans);
        Assert.True(browser.IsLocalSearchMode);
    }

    [Fact]
    public async Task ProductionNeverAutoScans()
    {
        UseProduction();
        Browser.AutoLoadKeys = true;
        Browser.HasMore = true;
        await Browser.AutoLoadAsync();
        Assert.Equal(0, _redis.Scans);
    }

    [Fact]
    public async Task DatabasePatternRequiresExplicitSubmissionAndRefusesEmpty()
    {
        Browser.SearchMode = Browser.SearchModes[2];
        await Task.Delay(60);
        await Browser.RefreshCommand.ExecuteAsync(null);
        Browser.SearchText = "orders";
        await Task.Delay(450);
        Assert.Equal(0, _redis.Scans);
    }

    [Fact]
    public async Task BigKeyRefreshAndMissingDialogNeverStartWork()
    {
        var big = new BigKeyViewModel { IsConnected = true };
        big.RefreshCommand.Execute(null);
        await big.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(0, _redis.Scans);
    }

    [Fact]
    public async Task BigKeyTrimsBeforeFetchingAndNeverReusesApproval()
    {
        UseProduction();
        _redis.Page = new ScanPage(Enumerable.Range(0, 1000)
            .Select(i => new KeyScanResult([], $"sample:{i / 2}")).ToArray(), 0, true);
        var big = new BigKeyViewModel { IsConnected = true, ScanLimitText = "100" };
        var approvals = 0;
        big.ConfirmationRequested += (_, request) => request.Complete(++approvals == 1);
        await big.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(100, big.ScannedCount);
        Assert.Equal(100, big.Rows.DistinctBy(r => r.Key).Count());
        Assert.True(big.HitScanLimit);
        Assert.Equal(20, _redis.Batches.Count);
        Assert.All(_redis.Batches, count => Assert.Equal(5, count));
        big.RefreshCommand.Execute(null);
        await big.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(2, approvals);
        Assert.Equal(1, _redis.Scans);
    }

    [Fact]
    public async Task CancelBigKeyPreventsNewWorkAndConcurrentScan()
    {
        UseProduction();
        _redis.Page = new ScanPage(Enumerable.Range(0, 60)
            .Select(i => new KeyScanResult([], $"item:{i}")).ToArray(), 2, false);
        var big = new BigKeyViewModel { IsConnected = true };
        big.ConfirmationRequested += (_, request) => request.Complete(true);
        _redis.OnBatch = () => big.CancelCommand.Execute(null);
        var run = big.AnalyzeCommand.ExecuteAsync(null);
        await Browser.RefreshCommand.ExecuteAsync(null);
        await run;
        Assert.Equal(1, _redis.Scans);
        Assert.Single(_redis.Batches);
        Assert.Empty(big.Rows);
    }

    [Fact]
    public async Task SearchOnlyScansOnePagePerApprovalAndDiscardsChangedQuery()
    {
        UseProduction();
        var browser = new KeyBrowserViewModel();
        browser.Configure(true, "test", 0, false, ":", false, true);
        browser.SearchMode = browser.SearchModes[2];
        browser.SearchText = "order";
        _redis.Page = new ScanPage([], 123, false);
        var prompts = 0;
        browser.ConfirmationRequested += (_, request) =>
        {
            if (++prompts == 1) browser.SearchText = "different";
            request.Complete(prompts != 3);
        };
        await browser.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(0, _redis.Scans);
        await browser.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1, _redis.Scans);
        Assert.True(browser.HasMore);
        await browser.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(3, prompts);
        Assert.Equal(1, _redis.Scans);
    }

    [Fact]
    public async Task ExpensiveReadStaysReadOnlyAndRequiresConsentEvenOnDevelopment()
    {
        UseProduction();
        _redis.Profile = _redis.Profile! with { Environment = EnvironmentTag.Development, ReadOnly = true };
        var cli = new CliViewModel { IsConnected = true, Input = "HGETALL collection" };
        int prompts = 0;
        cli.ConfirmationRequested += (_, request) =>
        {
            Assert.False(request.IsNotice);
            request.Complete(++prompts == 2);
        };
        await cli.ExecuteCommand.ExecuteAsync(null);
        Assert.Equal(0, _redis.Executions);
        await cli.ExecuteCommand.ExecuteAsync(null);
        Assert.Equal(1, _redis.Executions);
        Assert.Equal(2, prompts);
    }

    public class BrowserRedis : DispatchProxy
    {
        public Func<string, Task<KeyMetadata?>> Read { get; set; } = name => Task.FromResult<KeyMetadata?>(Meta(name));
        public Action? OnBatch { get; set; }
        public string? LastWrite { get; private set; }
        public ValuePreview? Preview { get; set; }
        public int Scans { get; private set; }
        public long Generation { get; set; }
        public ConnectionProfile? Profile { get; set; }
        public int Executions { get; private set; }
        public ScanPage? Page { get; set; }
        public Queue<ScanPage> Pages { get; } = new();
        public string? LastPattern { get; private set; }
        public List<int> Batches { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var args = arguments!;
            switch (method!.Name)
            {
                case "get_IsConnected": return true;
                case "get_CurrentProfile": return Profile;
                case "get_SessionVersion": return Generation;
                case "ExecuteArgsAsync":
                    Executions++;
                    return Task.FromResult(new CommandResult { Outcome = ExecutionOutcome.Success });
                case "get_Database": return 0;
                case "GetMetadataAsync": return Read((string)args[0]!);
                case "GetStringBytesAsync":
                    var data = System.Text.Encoding.UTF8.GetBytes((string)args[0]!);
                    return Task.FromResult<ValuePreview?>(Preview ?? new(data.Length, data, 0, false, false));
                case "SetStringAsync":
                    LastWrite = (string)args[0]!;
                    return Task.FromResult(new CommandResult { Outcome = ExecutionOutcome.Failure, ErrorCode = "failed" });
                case "DeleteKeyAsync":
                    return Task.FromResult(new CommandResult { Outcome = ExecutionOutcome.Success });
                case "ScanPageAsync":
                    Scans++;
                    LastPattern = (string?)args[0];
                    if (Pages.TryDequeue(out var page)) return Task.FromResult(page);
                    ((CancellationToken)args[^1]!).ThrowIfCancellationRequested();
                    return Task.FromResult(Page ?? new ScanPage([new([], "retry"), new([], "retry")], 0, true));
                case "GetMetadataBatchAsync":
                    OnBatch?.Invoke();
                    var keys = (IReadOnlyList<string>)args[0]!;
                    Batches.Add(keys.Count);
                    return Task.FromResult<IReadOnlyList<KeyMetadata>>(keys.Select(Meta).ToArray());
                default: throw new NotSupportedException(method.Name);
            }
        }
    }
}
