using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinRedisClient.Core.Models;

using WinRedisClient.Core.Localization;
namespace WinRedisClient.Presentation.ViewModels;

/// <summary>预置常用分组，供分组选择与右键移动时快速挑选。</summary>
public static class ConnectionGroupPresets
{
    public static IReadOnlyList<string> All { get; } = [Loc.T("生产"), Loc.T("预发"), Loc.T("测试"), Loc.T("开发")];
}

/// <summary>左侧连接列表：加载/搜索/排序/持久化与增删改入口；以目录形式按分组折叠展示。</summary>
public partial class ConnectionListViewModel : ObservableObject
{
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private ConnectionItemViewModel? _selectedConnection;
    [ObservableProperty] private bool _isLoading;

    public ObservableCollection<ConnectionItemViewModel> Connections { get; } = [];
    public ObservableCollection<ConnectionItemViewModel> VisibleConnections { get; } = [];
    public ObservableCollection<ConnectionDirectoryItem> DirectoryItems { get; } = [];

    private readonly Dictionary<string, ConnectionGroupViewModel> _groups = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.Ordinal);
    private readonly HashSet<string> _searchCollapsed = new(StringComparer.Ordinal);
    private CancellationTokenSource? _groupStateSaveCts;

    public bool HasConnections => Connections.Count > 0;
    public bool IsEmpty => !IsLoading && Connections.Count == 0;

    public event EventHandler? AddConnectionRequested;
    public event EventHandler<ConnectionItemViewModel>? EditConnectionRequested;
    public event EventHandler<ConnectionItemViewModel>? DeleteConnectionRequested;
    public event EventHandler<ConnectionItemViewModel>? ConnectRequested;
    public event EventHandler<ConnectionItemViewModel>? DisconnectRequested;
    public event EventHandler<string>? CopyConfigRequested;
    public event EventHandler<string>? ErrorRaised;

    public async Task LoadAsync()
    {
        var store = AppServices.ConnectionStore;
        if (store is null)
        {
            ErrorRaised?.Invoke(this, Loc.T("本地连接存储未初始化"));
            return;
        }

        IsLoading = true;
        try
        {
            var profiles = await store.GetAllAsync();
            Connections.Clear();
            foreach (var profile in profiles)
                Connections.Add(ConnectionItemViewModel.FromProfile(profile));

            _groups.Clear();
            LoadCollapsedGroupState();
            RebuildVisible();
            SelectedConnection = null;
            OnPropertyChanged(nameof(HasConnections));
            OnPropertyChanged(nameof(IsEmpty));
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, Loc.T("读取连接配置失败：") + ex.Message);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public async Task<ConnectionItemViewModel?> SaveAsync(ConnectionProfile profile)
    {
        var store = AppServices.ConnectionStore;
        if (store is null)
        {
            ErrorRaised?.Invoke(this, Loc.T("本地连接存储未初始化"));
            return null;
        }

        try
        {
            await store.SaveAsync(profile);

            var item = Connections.FirstOrDefault(c => c.Id == profile.Id);
            if (item is null)
            {
                item = ConnectionItemViewModel.FromProfile(profile);
                Connections.Add(item);
            }
            else
            {
                item.ApplySavedProfile(profile);
            }

            RebuildVisible();
            Expand(profile.Group ?? "");
            OnPropertyChanged(nameof(HasConnections));
            OnPropertyChanged(nameof(IsEmpty));
            return item;
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, Loc.T("保存连接失败：") + ex.Message);
            return null;
        }
    }

    public async Task<bool> DeleteAsync(ConnectionItemViewModel item)
    {
        var store = AppServices.ConnectionStore;
        if (store is null) return false;

        try
        {
            await store.DeleteAsync(item.Id);
            Connections.Remove(item);
            RebuildVisible();

            if (SelectedConnection == item)
                SelectedConnection = null;

            OnPropertyChanged(nameof(HasConnections));
            OnPropertyChanged(nameof(IsEmpty));
            return true;
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, Loc.T("删除连接配置失败：") + ex.Message);
            return false;
        }
    }

    private void Expand(string key)
    {
        _searchCollapsed.Remove(key);
        if (!_collapsedGroups.Remove(key)) return;
        GetOrCreateGroup(key).IsExpanded = true;
        RebuildVisible();
        SchedulePersistGroupState();
    }

    public async Task<bool> MoveToGroupAsync(ConnectionItemViewModel item, string? group)
    {
        var target = group?.Trim() ?? "";
        if (item.Group == target || !ValidGroup(target, allowEmpty: true)) return false;
        if (!await SetGroupAsync([item], target)) return false;
        Expand(target);
        RebuildVisible();
        return true;
    }

    private async Task<bool> SetGroupAsync(ConnectionItemViewModel[] items, string target)
    {
        if (items.Length == 0) return true;
        try
        {
            var store = AppServices.ConnectionStore ?? throw new InvalidOperationException(Loc.T("本地连接存储未初始化"));
            await store.SetGroupAsync(items.Select(i => i.Id).ToArray(), target == "" ? null : target);
            foreach (var item in items) item.Group = target;
            return true;
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, Loc.T("保存连接失败：") + ex.Message);
            return false;
        }
    }

    private bool ValidGroup(string name, bool allowEmpty = false)
    {
        if (name.Length > 40)
            ErrorRaised?.Invoke(this, Loc.T("分组名最多 40 个字符"));
        else if (!allowEmpty && (name.Length == 0 || GroupNames.Contains(name)))
            ErrorRaised?.Invoke(this, Loc.T("分组名不能为空或重复"));
        else return true;
        return false;
    }

    public IEnumerable<string> GroupNames => Connections.Select(c => c.Group.Trim())
        .Concat(AppServices.Settings.SavedConnectionGroups).Distinct(StringComparer.Ordinal);

    // 新增、重命名、删除。删除仅移出成员，搜索时也处理完整分组。
    public async Task ChangeGroupAsync(string? previous, string? name)
    {
        var target = name?.Trim();
        if (previous == "" || previous == target || (target != null && !ValidGroup(target))) return;
        if (previous != null && !GroupNames.Contains(previous)) return;
        if (previous != null)
        {
            var members = Connections.Where(c => c.Group.Trim() == previous).ToArray();
            if (!await SetGroupAsync(members, target ?? "")) return;
            _groups.Remove(previous);
            if (_collapsedGroups.Remove(previous) && target != null) _collapsedGroups.Add(target);
        }
        var settings = AppServices.Settings;
        var saved = settings.SavedConnectionGroups.Where(g => g != previous).ToList();
        if (target != null)
        {
            saved.Add(target);
            if (previous == null) SearchText = string.Empty;
        }
        await SaveDirectoryAsync(settings with
        {
            SavedConnectionGroups = saved.ToArray(),
            ConnectionGroupOrder = settings.ConnectionGroupOrder.Select(g => g == previous ? target : g)
                .OfType<string>().Distinct().ToArray()
        });
    }

    public bool CanMove(ConnectionDirectoryItem row, int offset)
    {
        if (!string.IsNullOrWhiteSpace(SearchText)) return false;
        if (row.Connection is { } item)
            return (uint)(row.Group.Items.IndexOf(item) + offset) < row.Group.Count;
        var groups = DirectoryItems.Where(d => d.IsGroupHeader).ToList();
        return (uint)(groups.IndexOf(row) + offset) < groups.Count;
    }

    public async Task ReorderAsync(ConnectionItemViewModel source, ConnectionItemViewModel target)
    {
        if (source.Group != target.Group || !string.IsNullOrWhiteSpace(SearchText)) return;
        var order = VisibleConnections.Select(c => c.Id).ToList();
        var index = order.IndexOf(target.Id);
        if (index < 0 || !order.Remove(source.Id)) return;
        order.Insert(index, source.Id);
        await SaveDirectoryAsync(AppServices.Settings with { ConnectionOrder = order.ToArray() });
    }

    public async Task MoveAsync(ConnectionDirectoryItem row, int offset)
    {
        if (!DirectoryItems.Contains(row) || !CanMove(row, offset)) return;
        var settings = AppServices.Settings;
        if (row.Connection is { } item)
        {
            var neighbor = row.Group.Items[row.Group.Items.IndexOf(item) + offset];
            await ReorderAsync(item, neighbor);
        }
        else
        {
            var order = DirectoryItems.Where(d => d.IsGroupHeader).Select(d => d.Group.RawGroup ?? "").ToArray();
            var i = Array.IndexOf(order, row.Group.RawGroup ?? "");
            (order[i], order[i + offset]) = (order[i + offset], order[i]);
            await SaveDirectoryAsync(settings with { ConnectionGroupOrder = order });
        }
    }

    private async Task SaveDirectoryAsync(AppSettings settings)
    {
        _groupStateSaveCts?.Cancel();
        AppServices.Settings = settings with { CollapsedConnectionGroups = _collapsedGroups.ToArray() };
        RebuildVisible();
        try
        {
            if (AppServices.SettingsStore is { } store) await store.SaveAsync(AppServices.Settings);
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, Loc.T("分组设置未保存：") + ex.Message);
        }
    }

    public void ResetSession(ConnectionItemViewModel item)
    {
        if (SelectedConnection == item) SelectedConnection = null;
        var hasEdits = item.HasPendingProfile;
        item.ResetRuntimeState();
        if (hasEdits) RebuildVisible();
    }

    [RelayCommand]
    private void AddConnection() => AddConnectionRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void EditConnection(ConnectionItemViewModel? item)
    {
        if (item is not null)
            EditConnectionRequested?.Invoke(this, item);
    }

    [RelayCommand]
    private void RequestDelete(ConnectionItemViewModel? item)
    {
        if (item is not null)
            DeleteConnectionRequested?.Invoke(this, item);
    }

    [RelayCommand]
    private void Connect(ConnectionItemViewModel? item)
    {
        if (item is not null)
            ConnectRequested?.Invoke(this, item);
    }

    [RelayCommand]
    private void Disconnect(ConnectionItemViewModel? item)
    {
        if (item is not null)
            DisconnectRequested?.Invoke(this, item);
    }

    // ── 分组目录（折叠/展开 + 快速选择）────────────────────

    /// <summary>分组快速选择列表：已有分组在前，预置常用分组在后，均去重。</summary>
    public IReadOnlyList<string> GetGroupOptions()
    {
        var options = GroupNames
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .OrderBy(g => g, StringComparer.CurrentCulture)
            .ToList();

        foreach (var preset in ConnectionGroupPresets.All)
        {
            if (!options.Contains(preset, StringComparer.Ordinal))
                options.Add(preset);
        }

        return options;
    }

    /// <summary>切换分组折叠状态并持久化。</summary>
    [RelayCommand]
    private void ToggleGroup(ConnectionGroupViewModel? group)
    {
        if (group is null) return;

        var header = DirectoryItems.FirstOrDefault(d => d.IsGroupHeader && d.Group == group);
        if (header == null) return;
        var start = DirectoryItems.IndexOf(header) + 1;
        group.IsExpanded = !group.IsExpanded;
        var key = group.RawGroup ?? string.Empty;
        var searching = !string.IsNullOrWhiteSpace(SearchText);
        var collapsed = searching ? _searchCollapsed : _collapsedGroups;
        if (group.IsExpanded)
        {
            collapsed.Remove(key);
            foreach (var connection in group.Items)
                DirectoryItems.Insert(start++, new ConnectionDirectoryItem(group, connection));
        }
        else
        {
            collapsed.Add(key);
            for (var i = group.Count - 1; i >= 0; i--)
                DirectoryItems.RemoveAt(start + i);
        }

        if (!searching) SchedulePersistGroupState();
    }

    private void LoadCollapsedGroupState()
    {
        _collapsedGroups.Clear();
        foreach (var name in AppServices.Settings.CollapsedConnectionGroups)
        {
            if (name is not null)
                _collapsedGroups.Add(name);
        }
    }

    private void SchedulePersistGroupState()
    {
        _groupStateSaveCts?.Cancel();
        _groupStateSaveCts?.Dispose();
        var cts = new CancellationTokenSource();
        _groupStateSaveCts = cts;
        _ = PersistGroupStateAsync(cts);
    }

    private async Task PersistGroupStateAsync(CancellationTokenSource cts)
    {
        var store = AppServices.SettingsStore;
        if (store is null) return;

        try
        {
            await Task.Delay(400, cts.Token);
            if (cts.IsCancellationRequested) return;

            var settings = AppServices.Settings;
            var updated = settings with
            {
                CollapsedConnectionGroups = _collapsedGroups.OrderBy(g => g, StringComparer.Ordinal).ToArray(),
            };
            AppServices.Settings = updated;
            await store.SaveAsync(updated);
        }
        catch (OperationCanceledException)
        {
            // 更晚的折叠状态会再次安排写入
        }
        catch
        {
            // 分组折叠状态持久化失败不影响列表使用
        }
    }

    /// <summary>按分组重建目录列表：搜索时忽略折叠状态展示全部匹配项。</summary>
    private void RebuildDirectory(IReadOnlyList<ConnectionItemViewModel> sorted)
    {
        var isSearching = !string.IsNullOrWhiteSpace(SearchText);

        foreach (var group in _groups.Values)
            group.Items.Clear();

        foreach (var connection in sorted)
        {
            var group = GetOrCreateGroup(connection.Group);
            group.Items.Add(connection);
        }

        var saved = AppServices.Settings.SavedConnectionGroups.ToHashSet(StringComparer.Ordinal);
        foreach (var name in saved)
            if (!isSearching || name.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase))
                GetOrCreateGroup(name);
        var ranks = Ranks(AppServices.Settings.ConnectionGroupOrder);
        DirectoryItems.Clear();
        foreach (var group in _groups.Values
                     .Where(g => g.Count > 0 || (saved.Contains(g.Name) && (!isSearching ||
                         g.Name.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase))))
                     .OrderBy(g => ranks.GetValueOrDefault(g.RawGroup ?? "", int.MaxValue))
                     .ThenBy(g => g.Name, StringComparer.CurrentCulture))
        {
            group.IsExpanded = !(isSearching ? _searchCollapsed : _collapsedGroups).Contains(group.RawGroup ?? "");
            DirectoryItems.Add(new ConnectionDirectoryItem(group));
            if (!group.IsExpanded)
                continue;

            foreach (var connection in group.Items)
                DirectoryItems.Add(new ConnectionDirectoryItem(group, connection));
        }
    }

    private ConnectionGroupViewModel GetOrCreateGroup(string? rawGroup)
    {
        var key = string.IsNullOrWhiteSpace(rawGroup) ? string.Empty : rawGroup.Trim();
        if (!_groups.TryGetValue(key, out var group))
        {
            group = new ConnectionGroupViewModel(key.Length == 0 ? null : key)
            {
                IsExpanded = !_collapsedGroups.Contains(key),
            };
            _groups[key] = group;
        }

        return group;
    }

    /// <summary>复制连接配置用于分享；按安全要求默认排除所有密码与凭据字段。</summary>
    [RelayCommand]
    private void CopyConfig(ConnectionItemViewModel? item)
    {
        if (item is null) return;

        item = item.SavedConfiguration;
        var payload = new
        {
            name = item.Name,
            group = item.Group,
            warningColor = item.WarningColor.ToString(),
            environment = item.Environment.ToString(),
            host = item.Host,
            port = item.Port,
            database = item.Database,
            username = item.Username,
            useTls = item.UseTls,
            readOnly = item.IsReadOnly,
            autoLoadKeys = item.AutoLoadKeys,
            connectTimeoutSeconds = item.ConnectTimeoutSeconds,
            commandTimeoutSeconds = item.CommandTimeoutSeconds,
            ssh = item.UseSshTunnel
                ? new
                {
                    authMode = item.SshAuthMode.ToString(),
                    host = item.SshHost,
                    port = item.SshPort,
                    username = item.SshUsername,
                    privateKeyPath = item.SshPrivateKeyPath,
                }
                : null,
            notes = item.Notes,
            passwordIncluded = false,
        };

        CopyConfigRequested?.Invoke(this,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    partial void OnSearchTextChanged(string value)
    {
        _searchCollapsed.Clear();
        RebuildVisible();
    }

    partial void OnSelectedConnectionChanged(ConnectionItemViewModel? oldValue, ConnectionItemViewModel? newValue)
    {
        if (oldValue != null) oldValue.IsActive = false;
        if (newValue != null) newValue.IsActive = true;
    }

    private static Dictionary<T, int> Ranks<T>(IEnumerable<T> order) where T : notnull =>
        order.Distinct().Select((key, rank) => (key, rank)).ToDictionary(x => x.key, x => x.rank);

    private void RebuildVisible()
    {
        var filtered = string.IsNullOrWhiteSpace(SearchText)
            ? Connections
            : Connections.Where(c =>
                c.Name.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase) ||
                c.Host.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase) ||
                c.GroupName.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase) ||
                c.EnvironmentText.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase));

        var ranks = Ranks(AppServices.Settings.ConnectionOrder);
        var sorted = filtered.OrderBy(c => ranks.GetValueOrDefault(c.Id, int.MaxValue))
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        VisibleConnections.Clear();
        foreach (var item in sorted)
            VisibleConnections.Add(item);

        RebuildDirectory(sorted);
    }
}
