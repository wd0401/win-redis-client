using WinRedisClient.Core.Abstractions;
using WinRedisClient.Core.Models;
using WinRedisClient.Presentation;
using WinRedisClient.Presentation.ViewModels;

namespace WinRedisClient.Core.Tests;

/// <summary>左侧连接目录（分组折叠/展开、预置分组快速选择）的行为验证。</summary>
[Collection("AppServicesSequential")]
public sealed class ConnectionDirectoryTests
{
    [Fact]
    public void DirectoryItems_GroupsConnectionsAndShowsHeaders()
    {
        var vm = CreateList(("a-prod", "生产"), ("b-prod", "生产"), ("c-local", null));

        var headers = vm.DirectoryItems.Where(d => d.IsGroupHeader).ToList();
        Assert.Equal(2, headers.Count);
        Assert.Equal(3, vm.DirectoryItems.Count - headers.Count); // 3 张连接卡片

        var prod = Assert.Single(headers, h => h.Group.Name == "生产");
        Assert.Equal(2, prod.Group.Count);
        Assert.All(vm.DirectoryItems.Where(d => !d.IsGroupHeader && d.Group == prod.Group),
            d => Assert.Contains("prod", d.Connection!.Name, StringComparison.Ordinal));

        // 未分组卡片仍然展示
        Assert.Contains(vm.DirectoryItems, d => !d.IsGroupHeader && d.Group.Name == "未分组");
    }

    [Fact]
    public async Task ToggleGroup_CollapsesAndPersistsState()
    {
        var settingsStore = new MemorySettingsStore();
        AppServices.SettingsStore = settingsStore;
        AppServices.Settings = AppSettings.Default;
        try
        {
            var vm = CreateList(("a-prod", "生产"), ("b-prod", "生产"), ("c-local", null));
            var header = vm.DirectoryItems.First(d => d.IsGroupHeader && d.Group.Name == "生产");
            var prodGroup = header.Group;

            vm.ToggleGroupCommand.Execute(prodGroup);

            Assert.False(prodGroup.IsExpanded);
            Assert.DoesNotContain(vm.DirectoryItems,
                d => !d.IsGroupHeader && d.Group == prodGroup);

            await Task.Delay(600); // 等待防抖持久化
            Assert.NotNull(settingsStore.Saved);
            Assert.Equal(["生产"], settingsStore.Saved.CollapsedConnectionGroups);

            // 重新加载后折叠状态恢复
            var vm2 = new ConnectionListViewModel();
            await vm2.LoadAsync();
            Assert.Contains(vm2.DirectoryItems,
                d => d.IsGroupHeader && d.Group.Name == "生产" && !d.Group.IsExpanded);
        }
        finally
        {
            AppServices.ConnectionStore = null;
            AppServices.SettingsStore = null;
            AppServices.Settings = AppSettings.Default;
        }
    }

    [Fact]
    public void Search_IgnoresCollapsedState()
    {
        var vm = CreateList(("a-prod", "生产"), ("b-prod", "生产"));
        var prodGroup = vm.DirectoryItems.First(d => d.IsGroupHeader).Group;
        vm.ToggleGroupCommand.Execute(prodGroup);
        Assert.DoesNotContain(vm.DirectoryItems, d => !d.IsGroupHeader && d.Group == prodGroup);

        vm.SearchText = "prod";

        Assert.Equal(3, vm.DirectoryItems.Count); // 标题 + 2 张卡片（搜索时忽略折叠）
        Assert.All(vm.DirectoryItems.Skip(1), d => Assert.False(d.IsGroupHeader));
        vm.ToggleGroupCommand.Execute(prodGroup);
        Assert.Single(vm.DirectoryItems);
        vm.ToggleGroupCommand.Execute(prodGroup);
        Assert.Equal(3, vm.DirectoryItems.Count);
        vm.SearchText = "";
        Assert.Single(vm.DirectoryItems);
        Assert.False(prodGroup.IsExpanded);
    }

    [Fact]
    public async Task EmptyGroup_IsRemovedFromDirectory()
    {
        var vm = CreateList(("a-x", "临时"));
        Assert.Contains(vm.DirectoryItems, d => d.IsGroupHeader && d.Group.Name == "临时");

        var item = vm.Connections.Single();
        Assert.True(await vm.MoveToGroupAsync(item, null));

        Assert.DoesNotContain(vm.DirectoryItems, d => d.IsGroupHeader && d.Group.Name == "临时");
        Assert.Contains(vm.DirectoryItems, d => d.IsGroupHeader && d.Group.Name == "未分组");
    }

    [Fact]
    public void GetGroupOptions_ExistingGroupsFirstThenPresets()
    {
        var vm = CreateList(("a-z", "自定义组"), ("b-a", "另一个"));

        var options = vm.GetGroupOptions();

        Assert.Equal(["另一个", "自定义组", .. ConnectionGroupPresets.All], options);
        Assert.Equal(options, options.Distinct().ToList()); // 无重复
        Assert.Equal(["生产", "预发", "测试", "开发"], ConnectionGroupPresets.All);
    }

    [Fact]
    public async Task DirectoryOrder_AndEmptyGroups_SurviveReload()
    {
        AppServices.SettingsStore = new MemorySettingsStore();
        AppServices.Settings = AppSettings.Default;
        try
        {
            var vm = CreateList(("alpha", "A"), ("beta", "A"), ("gamma", "B"));
            Assert.Null(vm.SelectedConnection);
            await vm.ChangeGroupAsync(null, " C ");
            await vm.MoveAsync(vm.DirectoryItems.Single(d => d.IsGroupHeader && d.Group.Name == "B"), -1);
            await vm.MoveAsync(vm.DirectoryItems.Single(d => d.Connection?.Name == "beta"), -1);
            var loaded = new ConnectionListViewModel();
            AppServices.Settings = await AppServices.SettingsStore.LoadAsync();
            await loaded.LoadAsync();
            Assert.Equal(["B", "A", "C"], loaded.DirectoryItems.Where(d => d.IsGroupHeader).Select(d => d.Group.Name));
            Assert.Equal(["gamma", "beta", "alpha"], loaded.DirectoryItems.Where(d => !d.IsGroupHeader).Select(d => d.Connection!.Name));
            Assert.Contains("C", loaded.GetGroupOptions());
            Assert.False(loaded.CanMove(loaded.DirectoryItems[0], -1));
            Assert.Empty(loaded.DirectoryItems.Last().Group.Items);
        }
        finally
        {
            AppServices.ConnectionStore = null;
            AppServices.SettingsStore = null;
            AppServices.Settings = AppSettings.Default;
        }
    }

    [Fact]
    public async Task DragReorder_MovesInBothDirections_AndIgnoresFilteredDrops()
    {
        AppServices.SettingsStore = new MemorySettingsStore();
        AppServices.Settings = AppSettings.Default;
        try
        {
            var vm = CreateList(("one", "A"), ("two", "A"), ("three", "A"), ("four", "B"));
            var first = vm.Connections.Single(c => c.Name == "one");
            var last = vm.Connections.Single(c => c.Name == "two");
            string[] Names() => vm.DirectoryItems.Where(d => d.Group.Name == "A" && !d.IsGroupHeader)
                .Select(d => d.Connection!.Name).ToArray();
            await vm.ReorderAsync(first, last);
            Assert.Equal(["three", "two", "one"], Names());
            await vm.ReorderAsync(first, last);
            Assert.Equal(["three", "one", "two"], Names());
            vm.SearchText = "o";
            await vm.ReorderAsync(first, last);
            vm.SearchText = "";
            Assert.Equal(["three", "one", "two"], Names());
            Assert.Null(vm.SelectedConnection);
        }
        finally
        {
            AppServices.ConnectionStore = null;
            AppServices.SettingsStore = null;
            AppServices.Settings = AppSettings.Default;
        }
    }

    [Fact]
    public async Task RenameAndDeleteGroup_IncludeFilteredMembers_KeepConnections()
    {
        AppServices.SettingsStore = new MemorySettingsStore();
        AppServices.Settings = AppSettings.Default;
        try
        {
            var vm = CreateList(("first", "A"), ("second", "A"), ("third", "B"));
            vm.SearchText = "first";
            await vm.ChangeGroupAsync("A", "B");
            Assert.Equal(2, vm.Connections.Count(c => c.Group == "A"));
            await vm.ChangeGroupAsync("A", "New");
            Assert.Equal(2, vm.Connections.Count(c => c.Group == "New"));
            await vm.ChangeGroupAsync("New", null);
            var loaded = new ConnectionListViewModel();
            await loaded.LoadAsync();
            Assert.Equal(3, loaded.Connections.Count);
            Assert.Equal(2, loaded.Connections.Count(c => c.Group == ""));
            Assert.DoesNotContain(loaded.DirectoryItems, d => d.Group.Name is "A" or "New");
            Assert.Single(loaded.Connections, c => c.Group == "B");
        }
        finally
        {
            AppServices.ConnectionStore = null;
            AppServices.SettingsStore = null;
            AppServices.Settings = AppSettings.Default;
        }
    }

    [Fact]
    public async Task SavingActiveProfile_LeavesSessionIdentityIntactUntilDisconnect()
    {
        try
        {
            var vm = CreateList(("live", "A"));
            var active = vm.Connections.Single();
            active.State = ConnectionState.Connected;
            vm.SelectedConnection = active;
            await vm.SaveAsync(active.ToProfile() with { Name = "next", Host = "next.example", Database = 4 });
            Assert.Equal("live", active.Name);
            Assert.Equal("127.0.0.1", active.Host);
            Assert.Equal("next.example", active.SavedConfiguration.Host);
            Assert.True(active.IsActive);
            await vm.MoveToGroupAsync(active, "B");
            vm.ResetSession(active);
            Assert.Equal("next", active.Name);
            Assert.Equal("B", active.Group);
            Assert.Equal(4, active.Database);
            Assert.False(active.IsConnected);
        }
        finally { AppServices.ConnectionStore = null; }
    }

    [Fact]
    public async Task ClickingActiveConnection_RespectsBrowsePreferenceWithoutReconnecting()
    {
        var previous = AppServices.Settings;
        try
        {
            AppServices.Settings = AppSettings.Default;
            await using var shell = new MainWindowViewModel();
            var item = new ConnectionItemViewModel { Id = Guid.NewGuid(), State = ConnectionState.Connected };
            shell.ActiveConnection = item;
            shell.DatabaseIndex = 4;
            shell.SelectedNavigation = shell.CoreNavigation[1];
            await shell.ConnectAsync(item);
            Assert.Same(shell.BrowserPage, shell.CurrentPage);
            Assert.Equal(4, shell.DatabaseIndex);

            AppServices.Settings = previous with { BrowseOnConnect = false };
            shell.SelectedNavigation = shell.CoreNavigation[1];
            await shell.ConnectAsync(item);
            Assert.Same(shell.Cli, shell.CurrentPage);
            Assert.True(item.IsConnected);
        }
        finally { AppServices.Settings = previous; }
    }

    [Fact]
    public async Task Navigation_PreservesPages_SelectsFavoritesAndRevealsTools()
    {
        await using var shell = new MainWindowViewModel();
        Assert.Same(shell.BrowserPage, shell.CurrentPage);
        Assert.Equal([shell.BrowserPage, shell.Cli, shell.History], shell.CoreNavigation.Select(n => n.Page));
        Assert.Equal([shell.Monitor, shell.Diff, shell.BigKey], shell.AnalysisNavigation.Select(n => n.Page));
        Assert.False(shell.IsAnalysisExpanded);
        shell.SelectedNavigation = shell.AnalysisNavigation[2];
        Assert.True(shell.IsAnalysisExpanded);
        Assert.Same(shell.BigKey, Assert.Single(shell.Navigation, n => n.IsSelected).Page);
        shell.ShowRecentCommand.Execute(null);
        Assert.False(shell.IsAnalysisExpanded);
        Assert.Equal(0, shell.HistoryTab);
        shell.NavigateCommand.Execute(shell.CoreNavigation[2]);
        Assert.Equal(1, shell.HistoryTab);
        Assert.Same(shell.History, shell.CurrentPage);
    }

    /// <summary>通过真实 LoadAsync 路径构建列表，保证与运行时行为一致。</summary>
    private static ConnectionListViewModel CreateList(params (string Name, string? Group)[] items)
    {
        var store = new MemoryConnectionStore();
        foreach (var (name, group) in items)
        {
            store.Profiles.Add(new ConnectionProfile
            {
                Id = Guid.NewGuid(),
                Name = name,
                Host = "127.0.0.1",
                Port = 6379,
                Environment = EnvironmentTag.Development,
                Group = string.IsNullOrWhiteSpace(group) ? null : group,
            });
        }

        AppServices.ConnectionStore = store;
        var vm = new ConnectionListViewModel();
        vm.LoadAsync().GetAwaiter().GetResult();
        return vm;
    }

    private sealed class MemoryConnectionStore : IConnectionStore
    {
        public List<ConnectionProfile> Profiles { get; } = [];

        public Task<IReadOnlyList<ConnectionProfile>> GetAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ConnectionProfile>>(Profiles.ToList());

        public Task SaveAsync(ConnectionProfile profile, CancellationToken cancellationToken = default)
        {
            Profiles.RemoveAll(existing => existing.Id == profile.Id);
            Profiles.Add(profile);
            return Task.CompletedTask;
        }

        public async Task SetGroupAsync(IReadOnlyCollection<Guid> ids, string? group, CancellationToken cancellationToken = default)
        {
            foreach (var profile in Profiles.Where(p => ids.Contains(p.Id)).ToArray())
                await SaveAsync(profile with { Group = group }, cancellationToken);
        }

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Profiles.RemoveAll(existing => existing.Id == id);
            return Task.CompletedTask;
        }
    }

    private sealed class MemorySettingsStore : ISettingsStore
    {
        public AppSettings? Saved { get; private set; }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Saved ?? AppSettings.Default);

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Saved = settings;
            return Task.CompletedTask;
        }
    }
}
