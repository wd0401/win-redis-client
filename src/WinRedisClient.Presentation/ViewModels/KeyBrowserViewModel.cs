using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinRedisClient.Core.Abstractions;
using WinRedisClient.Core.Models;
using WinRedisClient.Core.Services;
using WinRedisClient.Presentation.Support;

using WinRedisClient.Core.Localization;
namespace WinRedisClient.Presentation.ViewModels;

/// <summary>Key 浏览器中的单个 Key。</summary>
public sealed class KeyItemViewModel : ObservableObject
{
    internal KeyMetadata? OpenMetadata { get; set; }
    private string _name;
    private string _type;
    private TimeSpan? _ttl;
    private long? _sizeBytes;
    private long? _elementCount;

    public KeyItemViewModel(KeyMetadata metadata)
    {
        _name = metadata.Key;
        _type = metadata.Type;
        _ttl = metadata.TimeToLive;
        _sizeBytes = metadata.SizeBytes;
        _elementCount = metadata.ElementCount;
    }

    public string Name
    {
        get => _name;
        private set
        {
            if (!SetProperty(ref _name, value)) return;
            OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string DisplayName => Name;
    public string Type => _type;
    public TimeSpan? Ttl => _ttl;
    public long? SizeBytes => _sizeBytes;
    public long? ElementCount => _elementCount;

    public string TypeDisplay => Type switch
    {
        "string" => "String",
        "hash" => "Hash",
        "list" => "List",
        "set" => "Set",
        "zset" => "ZSet",
        "stream" => "Stream",
        _ => Type,
    };

    public string TypeShort => Type switch
    {
        "string" => "STR",
        "hash" => "HASH",
        "list" => "LIST",
        "set" => "SET",
        "zset" => "ZSET",
        "stream" => "STREAM",
        _ => "?",
    };

    public string TtlText => TtlFormatter.Format(Ttl);

    public string SizeText => SizeBytes is null ? "—" : TtlFormatter.FormatBytes(SizeBytes);

    public string ElementCountText => ElementCount switch
    {
        null => "—",
        var count when Type == "string" => TtlFormatter.FormatBytes(count),
        var count => count.Value.ToString("N0"),
    };

    public string DetailText => $"{TypeDisplay} · {TtlText} · {SizeText}";

    public void UpdateMetadata(KeyMetadata metadata)
    {
        _type = metadata.Type;
        _ttl = metadata.TimeToLive;
        _sizeBytes = metadata.SizeBytes;
        _elementCount = metadata.ElementCount;
        OnPropertyChanged(nameof(Type));
        OnPropertyChanged(nameof(TypeDisplay));
        OnPropertyChanged(nameof(TypeShort));
        OnPropertyChanged(nameof(Ttl));
        OnPropertyChanged(nameof(TtlText));
        OnPropertyChanged(nameof(SizeBytes));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(ElementCount));
        OnPropertyChanged(nameof(ElementCountText));
        OnPropertyChanged(nameof(DetailText));
    }

    public void Rename(string newName) => Name = newName;
}

/// <summary>树形视图节点（客户端虚拟目录，不是 Redis 真实目录）。</summary>
public sealed partial class KeyTreeNodeViewModel : ObservableObject
{
    [ObservableProperty] private bool _isExpanded;

    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public KeyItemViewModel? Key { get; init; }
    internal IReadOnlyList<KeyItemViewModel>? Members { get; init; }
    internal Lazy<IReadOnlyList<KeyTreeNodeViewModel>>? Branch { get; init; }
    public IReadOnlyList<KeyTreeNodeViewModel> Children => Branch?.Value ?? [];
    public bool IsFolder => Branch is not null;

    public string CountText => IsFolder ? $"({LeafCount})" : string.Empty;
    public int LeafCount { get; init; }

    /// <summary>分类颜色键由 XAML 根据 Key 的类型 DataTrigger 处理。</summary>
    public string TypeShort => Key?.TypeShort ?? string.Empty;
}

/// <summary>Key 浏览器：SCAN 分页、搜索防抖、类型/TTL 筛选、列表/树形视图与 Key 级操作。</summary>
public partial class KeyBrowserViewModel : ObservableObject
{
    private const int PageSize = 500;
    private const int AutoLoadTarget = 2000;
    private static readonly string SearchModeLocal = Loc.T("模糊匹配");
    private static readonly string SearchModeExact = Loc.T("全匹配");
    private static readonly string SearchModeDatabase = Loc.T("数据库模糊");

    private KeyItemViewModel[]? _orderedKeys;
    public KeyBrowserViewModel()
    {
        Keys.CollectionChanged += (_, _) => _orderedKeys = null;
    }

    private readonly HashSet<string> _loadedKeys = new(StringComparer.Ordinal);
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _searchCts;
    private int _scanGeneration;
    private int _searchModeGeneration;
    public int ContextVersion { get; private set; }
    private bool _resetting;
    private long _nextCursor;
    private ScanPage? _overflow;
    private bool _rangeSearch;
    private const int RangePageLimit = 100;
    private string _lastStableSearchMode = SearchModeLocal;
    private bool _suppressSearchModeChange;
    private SearchSnapshot? _searchSnapshot;
    private SearchSnapshot? _exactReturn;
    private string? _openingKey;
    private string? _prefix;
    private Guid _connectionId;
    private string _treeStateKey = string.Empty;
    private readonly HashSet<string> _expandedFolders = new(StringComparer.Ordinal);
    private CancellationTokenSource? _treeStateSaveCts;

    private sealed record SearchSnapshot(
        List<KeyItemViewModel> Keys,
        HashSet<string> LoadedKeys,
        long NextCursor,
        bool HasMore, ScanPage? Overflow, bool AwaitingFirst,
        KeyItemViewModel? Selected,
        string Mode, string Query, string Type, string Ttl, string? Prefix, bool RangeSearch);

    [ObservableProperty] private string _searchText = string.Empty;
    [NotifyPropertyChangedFor(nameof(IsExactMode))]
    [NotifyPropertyChangedFor(nameof(IsLocalSearchMode))]
    [NotifyPropertyChangedFor(nameof(CanReturnToBrowse))]
    [ObservableProperty] private string _searchMode = SearchModeLocal;
    [NotifyPropertyChangedFor(nameof(FilterLabel))]
    [ObservableProperty] private string _typeFilter = Loc.T("全部");
    [NotifyPropertyChangedFor(nameof(FilterLabel))]
    [ObservableProperty] private string _ttlFilter = Loc.T("全部");
    [ObservableProperty] private bool _isTreeView;
    [ObservableProperty] private KeyItemViewModel? _selectedKey;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private string _scanStatus = Loc.T("尚未扫描");
    [ObservableProperty] private string _errorText = string.Empty;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isReadOnly;
    [ObservableProperty] private string _connectionName = string.Empty;
    [ObservableProperty] private int _database;
    [ObservableProperty] private string _keySeparator = ":";
    [ObservableProperty] private bool _showKeySize = true;
    [ObservableProperty] private bool _autoLoadKeys = true;

    public ObservableCollection<KeyItemViewModel> Keys { get; } = [];
    public BrowserCollection<KeyItemViewModel> VisibleKeys { get; } = [];
    public BrowserCollection<KeyTreeNodeViewModel> TreeRoots { get; } = [];

    public IReadOnlyList<string> TypeFilters { get; } = [Loc.T("全部"), "string", "hash", "list", "set", "zset", "stream"];
    public IReadOnlyList<string> TtlFilters { get; } = [Loc.T("全部"), Loc.T("有 TTL"), Loc.T("永不过期")];
    public IReadOnlyList<string> SearchModes { get; } = [SearchModeLocal, SearchModeExact, SearchModeDatabase];

    public string ContextText => IsConnected ? $"{ConnectionName} · DB{Database}" : Loc.T("未连接");
    [ObservableProperty] private bool _compactLayout = AppServices.Settings.CompactLayout;
    public bool IsExactMode => SearchMode == SearchModeExact;
    public bool IsLocalSearchMode => SearchMode == SearchModeLocal;
    public bool CanReturnToBrowse => !IsLocalSearchMode;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadedText))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    private bool _awaitingFirstPage;
    public bool OfferDatabaseSearch => IsConnected && IsEmpty && IsLocalFuzzyActive && _prefix is null;
    public string EmptyTitle => OfferDatabaseSearch ? Loc.T("本地未找到匹配的 Key") : AwaitingFirstPage && IsLocalSearchMode ? Loc.T("尚未加载 Key") : Loc.T("没有可显示的 Key");
    public string LoadedText => AwaitingFirstPage && Keys.Count == 0 ? Loc.T("尚未加载 Key") : Keys.Count == 0 ? Loc.T("0 个 Key") : Loc.F("已加载 {0:N0} 个 Key", Keys.Count);
    public bool IsEmpty => !IsScanning && VisibleKeys.Count == 0;

    private void UpdateEmptyState()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(OfferDatabaseSearch));
        OnPropertyChanged(nameof(EmptyTitle));
    }

    public event EventHandler<NotificationMessage>? NotificationRequested;
    public event EventHandler<ConfirmationRequest>? ConfirmationRequested;
    public event EventHandler<string>? CopyRequested;
    public event EventHandler? AddKeyRequested;
    public event EventHandler<KeyItemViewModel>? RenameKeyRequested;
    public event EventHandler<KeyItemViewModel>? SetTtlRequested;
    public event EventHandler<KeyItemViewModel>? DeleteKeyRequested;

    public void Configure(bool connected, string connectionName, int database, bool readOnly, string separator, bool isTreeView, bool showKeySize, bool autoLoadKeys = true, Guid connectionId = default)
    {
        IsConnected = connected;
        ConnectionName = connectionName;
        Database = database;
        IsReadOnly = readOnly;
        KeySeparator = string.IsNullOrEmpty(separator) ? ":" : separator;
        IsTreeView = isTreeView;
        ShowKeySize = showKeySize;
        AutoLoadKeys = autoLoadKeys;
        _connectionId = connectionId;
        RebuildTreeStateKey();
        LoadExpandedFolderState();
        OnPropertyChanged(nameof(ContextText));
    }

    public void Reset()
    {
        ContextVersion++;
        _searchModeGeneration++;
        _treeStateSaveCts?.Cancel();
        CancelScan();
        _rangeSearch = false;
        _searchSnapshot = _exactReturn = null;
        _prefix = null;
        _openingKey = null;
        _resetting = true;
        try
        {
            SearchMode = _lastStableSearchMode = SearchModeLocal;
            SearchText = string.Empty;
            TypeFilter = TtlFilter = Loc.T("全部");
        }
        finally { _resetting = false; }
        // 让仍在飞行中的批量扫描/加载任务失效，避免切换连接或 DB 后追加旧数据。
        Interlocked.Increment(ref _scanGeneration);
        _loadedKeys.Clear();
        Keys.Clear();
        VisibleKeys.Clear();
        TreeRoots.Clear();
        SelectedKey = null;
        _nextCursor = 0;
        _overflow = null;
        HasMore = false;
        IsScanning = false;
        ErrorText = string.Empty;
        AwaitingFirstPage = IsConnected;
        ScanStatus = IsConnected ? FirstPageHint : Loc.T("未连接");
        UpdateEmptyState();
    }

    [RelayCommand]
    private Task RefreshAsync() => RefreshCoreAsync(false);

    [RelayCommand]
    private Task SearchCurrentDatabaseAsync() =>
        OfferDatabaseSearch ? RefreshCoreAsync(true) : Task.CompletedTask;

    private async Task RefreshCoreAsync(bool fromLocal)
    {
        if (!IsConnected || AppServices.Redis is null)
        {
            ScanStatus = Loc.T("请先连接 Redis");
            return;
        }

        if (IsExactMode)
        {
            await OpenKeyAsync(SearchText);
            return;
        }
        var redis = AppServices.Redis;
        if (fromLocal)
        {
            if (!await ConfirmRangeAsync(redis, true)) return;
        }
        else if (SearchMode == SearchModeDatabase && !await ConfirmPageAsync(redis)) return;
        using var lease = ScanBudget.For(redis).TryBegin();
        if (lease is null) { Notify(Loc.T("当前连接正在扫描，请先停止原任务。"), true); return; }
        if (fromLocal)
        {
            SearchMode = SearchModeDatabase;
            _rangeSearch = true;
        }
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _scanCts, cts);
        old?.Cancel();

        var generation = Interlocked.Increment(ref _scanGeneration);
        IsScanning = true;
        UpdateEmptyState();
        ErrorText = string.Empty;
        ScanStatus = SearchMode == SearchModeDatabase ? Loc.T("正在扫描数据库（模糊匹配）…")
            : Loc.T("正在扫描…");
        var previousSelection = SelectedKey?.Name;

        try
        {
            _loadedKeys.Clear();
            Keys.Clear();
            VisibleKeys.Clear();
            TreeRoots.Clear();
            _nextCursor = 0;
            _overflow = null;
            HasMore = false;
            UpdateEmptyState();

            await ReadPagesAsync(generation, cts.Token);
            if (generation != _scanGeneration) return;

            if (previousSelection is not null)
                SelectedKey = VisibleKeys.FirstOrDefault(k => k.Name == previousSelection);

            UpdateScanStatus();
        }
        catch (OperationCanceledException)
        {
            if (generation == _scanGeneration)
                ScanStatus = Loc.T("扫描已取消");
        }
        catch (Exception ex)
        {
            if (generation == _scanGeneration)
            {
                ErrorText = Loc.T("扫描失败：") + ex.Message;
                ScanStatus = Loc.T("扫描失败");
                NotificationRequested?.Invoke(this, new NotificationMessage(ErrorText, true));
            }
        }
        finally
        {
            if (generation == _scanGeneration)
            {
                IsScanning = false;
                UpdateEmptyState();
            }
        }
    }

    // 滚轮只续载普通浏览，不在搜索、过滤输入或受限生产环境中自动扫描。
    public Task LoadNextOnScrollAsync()
    {
        if (!IsConnected || !AutoLoadKeys || !HasMore || IsScanning || !IsLocalSearchMode ||
            !string.IsNullOrWhiteSpace(SearchText) || ErrorText.Length > 0 ||
            !CommandGuard.CanLoadBrowserPage(AppServices.Redis?.CurrentProfile) ||
            !LoadMoreCommand.CanExecute(null)) return Task.CompletedTask;
        return LoadMoreCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (IsExactMode || !HasMore || IsScanning || !IsConnected || AppServices.Redis is not { } redis) return;
        if (SearchMode == SearchModeDatabase && (_rangeSearch || _overflow is null) &&
            !await ConfirmPageAsync(redis)) return;
        using var lease = ScanBudget.For(redis).TryBegin();
        if (lease is null) { Notify(Loc.T("当前连接正在扫描，请先停止原任务。"), true); return; }

        var cts = _scanCts = new CancellationTokenSource();
        var generation = ++_scanGeneration;
        IsScanning = true;
        UpdateEmptyState();
        ErrorText = string.Empty;
        ScanStatus = Loc.T("正在加载更多…");

        try
        {
            await ReadPagesAsync(generation, cts.Token);
            if (generation != _scanGeneration) return;
            UpdateScanStatus();
        }
        catch (OperationCanceledException)
        {
            if (generation == _scanGeneration) ScanStatus = Loc.T("加载已取消");
        }
        catch (Exception ex)
        {
            if (generation == _scanGeneration)
            {
                ErrorText = Loc.T("加载失败：") + ex.Message;
                NotificationRequested?.Invoke(this, new NotificationMessage(ErrorText, true));
            }
        }
        finally
        {
            if (generation == _scanGeneration)
            {
                IsScanning = false;
                UpdateEmptyState();
            }
        }
    }

    [RelayCommand]
    private void CancelScan()
    {
        _searchCts?.Cancel();
        _scanGeneration++;
        _openingKey = null;
        _scanCts?.Cancel();
        IsScanning = false;
        ScanStatus = Loc.T("已取消扫描");
        UpdateEmptyState();
    }

    /// <summary>
    /// 连接后按批次自动加载（最多 AutoLoadTarget 个），避免大库一次性拉取导致卡顿；
    /// 达到目标后保留游标，用户可继续点击“加载下一批”。
    /// </summary>
    public async Task AutoLoadAsync()
    {
        if (!AutoLoadKeys || !IsConnected || IsScanning || !HasMore ||
            AppServices.Redis is not { } redis || !CommandGuard.CanPreload(redis.CurrentProfile) ||
            SearchMode != SearchModeLocal ||
            !string.IsNullOrWhiteSpace(SearchText))
            return;

        using var lease = ScanBudget.For(redis).TryBegin();
        if (lease is null) return;
        var cts = _scanCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            cts = new CancellationTokenSource();
            _scanCts = cts;
        }

        var generation = _scanGeneration;
        IsScanning = true;
        ErrorText = string.Empty;

        try
        {
            for (int pages = 0; HasMore && Keys.Count < AutoLoadTarget && pages < 8; pages++)
            {
                ScanStatus = Loc.F("批量加载中… 已加载 {0:N0} 个（目标 {1:N0}）", Keys.Count, AutoLoadTarget);
                var page = await FetchNonEmptyPageAsync(_nextCursor, cts.Token);
                if (generation != _scanGeneration) return;

                await AppendPageAsync(page, cts.Token);
                if (generation != _scanGeneration) return;

                _nextCursor = page.NextCursor;
                HasMore = _overflow is not null || !page.IsComplete;
                await Task.Yield();
            }

            if (HasMore)
                ScanStatus = Loc.F("已批量加载 {0:N0} 个 Key（还有更多，可继续加载）", Keys.Count);
            else
                UpdateScanStatus();
        }
        catch (OperationCanceledException)
        {
            if (generation == _scanGeneration) ScanStatus = Loc.T("批量加载已取消");
        }
        catch (Exception ex)
        {
            if (generation == _scanGeneration)
            {
                ErrorText = Loc.T("批量加载失败：") + ex.Message;
                NotificationRequested?.Invoke(this, new NotificationMessage(ErrorText, true));
            }
        }
        finally
        {
            if (generation == _scanGeneration)
            {
                IsScanning = false;
                UpdateEmptyState();
            }
        }
    }

    [RelayCommand]
    public void ClearSearch()
    {
        if (IsExactMode) ReturnFromExact();
        else
        {
            if (!IsLocalSearchMode) SearchMode = SearchModeLocal;
            SearchText = string.Empty;
            ApplyLocalSearchNow();
        }
    }

    internal Func<string, Task<bool>>? BeforeOpenAsync { get; set; }
    public event EventHandler? SearchFocusRequested;
    public void RequestSearchFocus() => SearchFocusRequested?.Invoke(this, EventArgs.Empty);

    public string FilterLabel
    {
        get
        {
            var active = new[] { TypeFilter, TtlFilter }.Where(f => f != Loc.T("全部")).ToArray();
            return active.Length == 0 ? Loc.T("筛选") : string.Join(" · ", active);
        }
    }

    [RelayCommand]
    private void ResetFilters()
    {
        TypeFilter = TtlFilter = Loc.T("全部");
    }

    public void BeginExactSearch() => SearchMode = SearchModeExact;

    [RelayCommand]
    private async Task OpenExact() => await OpenKeyAsync(SearchText);

    [RelayCommand]
    private void DatabaseSearch()
    {
        SearchMode = SearchModeDatabase;
        RequestSearchFocus();
    }

    public void FilterPrefix(string prefix)
    {
        if (IsExactMode) ReturnFromExact();
        SearchMode = SearchModeLocal;
        SearchText = prefix;
        _prefix = prefix;
        ApplyLocalSearchNow();
    }

    /// <summary>本地模糊搜索按 Enter 立即过滤，不访问 Redis。</summary>
    public void ApplyLocalSearchNow()
    {
        _searchCts?.Cancel();
        ApplyFilters();
        UpdateScanStatus();
    }

    [RelayCommand]
    private async Task CopyValue(KeyItemViewModel? item)
    {
        if (item is null || !Keys.Contains(item) || AppServices.Redis is not { } redis) return;
        var context = ContextVersion;
        var name = item.Name;
        try
        {
            var value = item.Type == "string"
                ? await redis.GetStringBytesAsync(name, 256 * 1024) : null;
            if (context != ContextVersion || name != item.Name) return;
            if (value is { IsTruncated: false, IsPartialRead: false } && value.TotalLength == value.Data.Length &&
                UiText.TryDecodeText(value.Data, out var text) && !text.Contains('\0'))
                CopyRequested?.Invoke(this, text);
            else
                Notify(Loc.T("仅可复制完整的文本 String（最大 256 KiB）"), true);
        }
        catch (Exception ex)
        {
            if (context == ContextVersion)
                Notify(Loc.T("复制失败：") + UiText.Redact(ex.Message, redis.CurrentProfile?.Password), true);
        }
    }

    public event EventHandler<FavoriteLocation>? FavoriteRequested;

    [RelayCommand]
    private void ToggleFavorite(object? target)
    {
        if (!IsConnected || _connectionId == Guid.Empty) return;
        var name = target switch
        {
            KeyTreeNodeViewModel { IsFolder: true } folder => folder.FullPath + KeySeparator,
            KeyTreeNodeViewModel { Key: not null } leaf => leaf.Key.Name,
            KeyItemViewModel key => key.Name,
            _ => null
        };
        if (name is not null)
            FavoriteRequested?.Invoke(this, new FavoriteLocation(_connectionId, Database, name,
                target is KeyTreeNodeViewModel { IsFolder: true }));
    }

    [RelayCommand]
    private void CopyPrefix(KeyTreeNodeViewModel? node)
    {
        if (node?.IsFolder == true) CopyRequested?.Invoke(this, node.FullPath + KeySeparator);
    }

    [RelayCommand]
    private void SearchPrefix(KeyTreeNodeViewModel? node)
    {
        if (node?.IsFolder == true) FilterPrefix(node.FullPath + KeySeparator);
    }

    [RelayCommand]
    private void AddKey()
    {
        if (IsConnected && !IsReadOnly) AddKeyRequested?.Invoke(this, EventArgs.Empty);
        else Notify(IsReadOnly ? Loc.T("当前连接为只读模式，写操作已被阻止") : Loc.T("请先连接 Redis"), true);
    }

    [RelayCommand]
    private void RenameKey(KeyItemViewModel? item)
    {
        if (IsReadOnly) Notify(Loc.T("当前连接为只读模式，写操作已被阻止"), true);
        else if (item is not null && Keys.Contains(item)) RenameKeyRequested?.Invoke(this, item);
    }

    [RelayCommand]
    private void SetTtl(KeyItemViewModel? item)
    {
        if (IsReadOnly) Notify(Loc.T("当前连接为只读模式，写操作已被阻止"), true);
        else if (item is not null && Keys.Contains(item)) SetTtlRequested?.Invoke(this, item);
    }

    [RelayCommand]
    private void DeleteKey(KeyItemViewModel? item)
    {
        if (IsReadOnly) Notify(Loc.T("当前连接为只读模式，写操作已被阻止"), true);
        else if (item is not null && Keys.Contains(item)) DeleteKeyRequested?.Invoke(this, item);
    }

    [RelayCommand]
    private void CopyKey(KeyItemViewModel? item)
    {
        if (item is not null)
        {
            CopyRequested?.Invoke(this, item.Name);
        }
    }

    public async Task<CommandResult> RenameAsync(KeyItemViewModel item, string newName, bool confirmed)
    {
        if (AppServices.Redis is null)
            return new CommandResult { Outcome = ExecutionOutcome.Failure, ErrorCode = "not_connected" };

        var result = await AppServices.Redis.RenameKeyAsync(item.Name, newName, confirmed);
        if (result.IsSuccess)
        {
            _loadedKeys.Remove(item.Name);
            _loadedKeys.Add(newName);
            ForgetSnapshotKey(item.Name);
            item.Rename(newName);
            _orderedKeys = null;
            ApplyFilters(forceRebuild: true);
            ScanStatus = Loc.F("已重命名：{0}", newName);
            OnPropertyChanged(nameof(LoadedText));
        }

        return result;
    }

    public async Task<CommandResult> DeleteAsync(KeyItemViewModel item, bool confirmed)
    {
        if (AppServices.Redis is null)
            return new CommandResult { Outcome = ExecutionOutcome.Failure, ErrorCode = "not_connected" };

        var result = await AppServices.Redis.DeleteKeyAsync(item.Name, confirmed);
        if (result.IsSuccess)
        {
            _loadedKeys.Remove(item.Name);
            Keys.Remove(item);
            ForgetSnapshotKey(item.Name);
            if (SelectedKey == item) SelectedKey = null;
            ApplyFilters();
            UpdateScanStatus();
            OnPropertyChanged(nameof(LoadedText));
        }

        return result;
    }

    public async Task<CommandResult> SetTtlAsync(KeyItemViewModel item, TimeSpan? ttl, bool confirmed)
    {
        if (AppServices.Redis is null)
            return new CommandResult { Outcome = ExecutionOutcome.Failure, ErrorCode = "not_connected" };

        var result = await AppServices.Redis.SetTtlAsync(item.Name, ttl, confirmed: confirmed);
        if (result.IsSuccess)
        {
            await RefreshItemMetadataAsync(item.Name);
            ScanStatus = Loc.F("TTL 已更新：{0}", item.TtlText);
        }

        return result;
    }

    public async Task<(CommandResult Result, string? Key)> CreateAsync(
        string name, string type, IReadOnlyList<string> values, TimeSpan? ttl,
        bool overwrite, bool confirmed)
    {
        if (AppServices.Redis is null)
            return (new CommandResult { Outcome = ExecutionOutcome.Failure, ErrorCode = "not_connected" }, null);

        var result = await AppServices.Redis.CreateKeyAsync(name, type, values, ttl,
            overwrite: overwrite, confirmed: confirmed);
        return (result, result.IsSuccess ? name : null);
    }

    public async Task RefreshItemMetadataAsync(string key)
    {
        var redis = AppServices.Redis;
        if (redis is not { IsConnected: true }) return;
        var item = Keys.FirstOrDefault(k => k.Name == key);
        if (item is null) return;

        var version = ContextVersion;
        try
        {
            var meta = await redis.GetMetadataAsync(key, ShowKeySize);
            if (version != ContextVersion || item.Name != key || !Keys.Contains(item)) return;
            if (meta is null || meta.Type == "unknown") return;
            if (meta.Type == "none")
            {
                ForgetSnapshotKey(key);
                Keys.Remove(item);
                _loadedKeys.Remove(key);
                if (SelectedKey == item) SelectedKey = null;
                ApplyFilters();
                return;
            }

            item.UpdateMetadata(meta);
            foreach (var snapshot in new[] { _searchSnapshot, _exactReturn })
                snapshot?.Keys.FirstOrDefault(k => k.Name == key)?.UpdateMetadata(meta);
            ApplyFilters();
            OnPropertyChanged(nameof(LoadedText));
        }
        catch
        {
            // 元数据刷新失败时保留列表已有信息
        }
    }

    public void UpdateDatabase(int database)
    {
        Database = database;
        RebuildTreeStateKey();
        LoadExpandedFolderState();
        OnPropertyChanged(nameof(ContextText));
    }

    private void ForgetSnapshotKey(string name)
    {
        foreach (var state in new[] { _searchSnapshot, _exactReturn })
        {
            state?.Keys.RemoveAll(k => k.Name == name);
            state?.LoadedKeys.Remove(name);
        }
    }

    // A lookup never changes the SCAN cursor. Only publish once the literal name resolves.
    public async Task<bool> OpenKeyAsync(string key)
    {
        var redis = AppServices.Redis;
        if (!IsConnected || redis is null || string.IsNullOrEmpty(key) || _openingKey == key) return false;
        BeginExactSearch();
        SearchText = key;
        CancelScan();
        var cts = _scanCts = new CancellationTokenSource();
        var version = _scanGeneration;
        _openingKey = key;
        IsScanning = true;
        ErrorText = string.Empty;
        ScanStatus = Loc.T("正在精确查找…");
        try
        {
            var meta = await redis.GetMetadataAsync(key, true, cts.Token);
            if (version != _scanGeneration) return false;
            if (meta?.Type == "none")
            {
                ScanStatus = Loc.F("Key“{0}”不存在或已过期", key);
                Notify(ScanStatus, true);
                return false;
            }
            if (meta is null || meta.Type == "unknown")
            {
                ScanStatus = Loc.T("查找失败");
                ErrorText = UiText.Redact(meta?.Error ?? Loc.T("读取 Key 元数据失败，请重试"), redis.CurrentProfile?.Password);
                Notify(ErrorText, true);
                return false;
            }

            if (BeforeOpenAsync is not null && !await BeforeOpenAsync(key))
            {
                if (version == _scanGeneration) ReturnFromExact();
                return false;
            }
            if (version != _scanGeneration) return false;
            var item = new KeyItemViewModel(meta) { OpenMetadata = meta };
            _resetting = true;
            try { TypeFilter = TtlFilter = Loc.T("全部"); }
            finally { _resetting = false; }
            _loadedKeys.Clear();
            _loadedKeys.Add(key);
            Keys.Clear();
            Keys.Add(item);
            HasMore = false;
            ApplyFilters();
            SelectedKey = item;
            ScanStatus = Loc.F("精确匹配：{0}", key);
            OnPropertyChanged(nameof(LoadedText));
            return true;
        }
        catch (Exception ex)
        {
            if (version == _scanGeneration)
            {
                ErrorText = Loc.T("精确查找失败：") + UiText.Redact(ex.Message, redis.CurrentProfile?.Password);
                ScanStatus = Loc.T("查找失败");
                Notify(ErrorText, true);
            }
            return false;
        }
        finally
        {
            if (version == _scanGeneration)
            {
                _openingKey = null;
                IsScanning = false;
                UpdateEmptyState();
            }
        }
    }

    /// <summary>用最新元数据更新列表中已有的 Key（不重新扫描）。</summary>
    public void ApplyMetadata(KeyMetadata metadata)
    {
        var item = Keys.FirstOrDefault(k => string.Equals(k.Name, metadata.Key, StringComparison.Ordinal));
        if (item is null || metadata.Type is "none" or "unknown") return;
        item.UpdateMetadata(metadata);
        ApplyFilters();
    }

    public void Notify(string message, bool isError = false)
        => NotificationRequested?.Invoke(this, new NotificationMessage(message, isError));

    private async Task ReadPagesAsync(int generation, CancellationToken token)
    {
        int initialCount = Keys.Count;
        for (int i = 0; i < RangePageLimit; i++)
        {
            if (_rangeSearch)
                ScanStatus = Loc.F("正在搜索当前 DB · 第 {0} 批", i + 1);
            var page = await FetchNonEmptyPageAsync(_nextCursor, token);
            if (generation != _scanGeneration) return;
            await AppendPageAsync(page, token);
            if (generation != _scanGeneration) return;

            _nextCursor = page.NextCursor;
            HasMore = _overflow != null || !page.IsComplete;
            AwaitingFirstPage = false;
            if (!_rangeSearch || !HasMore || Keys.Count - initialCount >= 100) break;
        }
    }

    private async Task<ScanPage> FetchNonEmptyPageAsync(long cursor, CancellationToken cancellationToken)
    {
        var redis = AppServices.Redis ?? throw new InvalidOperationException(Loc.T("尚未连接 Redis"));
        cancellationToken.ThrowIfCancellationRequested();
        if (_overflow is not null) return _overflow;
        var onePage = SearchMode == SearchModeDatabase || !CommandGuard.CanPreload(redis.CurrentProfile);
        if (_rangeSearch || redis.CurrentProfile?.Environment == EnvironmentTag.Custom)
        {
            await ScanBudget.For(redis).PaceAsync(1, CommandGuard.Protected(redis.CurrentProfile), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        var page = await redis.ScanPageAsync(BuildPattern(), onePage ? 20 : PageSize, cursor, cancellationToken);
        if (onePage) return page;
        var attempts = 0;

        // SCAN 可能返回空页但游标未结束，继续取下一页，避免 UI 误判“无数据”
        while (page.Keys.Count == 0 && !page.IsComplete && attempts < 20)
        {
            cancellationToken.ThrowIfCancellationRequested();
            page = await redis.ScanPageAsync(BuildPattern(), PageSize, page.NextCursor, cancellationToken);
            attempts++;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return page;
    }

    private async Task AppendPageAsync(ScanPage page, CancellationToken cancellationToken)
    {
        var redis = AppServices.Redis ?? throw new InvalidOperationException(Loc.T("尚未连接 Redis"));

        // COUNT is a hint. Save excess names with the cursor and commit only after a successful batch.
        var limit = SearchMode == SearchModeDatabase || !CommandGuard.CanPreload(redis.CurrentProfile) ? 20 : PageSize;
        var overflow = page.Keys.Count > limit ? page with { Keys = page.Keys.Skip(limit).ToArray() } : null;
        var newKeys = page.Keys.Take(limit)
            .Select(k => k.DisplayKey)
            .Where(k => !_loadedKeys.Contains(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (newKeys.Count == 0)
        {
            _overflow = overflow;
            return;
        }

        var restricted = CommandGuard.Protected(redis.CurrentProfile);
        var metadata = new List<KeyMetadata>(newKeys.Count);
        foreach (var batch in newKeys.Chunk(restricted ? 20 : PageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_rangeSearch || redis.CurrentProfile?.Environment == EnvironmentTag.Custom)
            {
                await ScanBudget.For(redis).PaceAsync(batch.Length * (restricted || !ShowKeySize ? 2 : 3), restricted, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            metadata.AddRange(await redis.GetMetadataBatchAsync(batch, ShowKeySize && !restricted, cancellationToken));
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Cursor, deduplication and UI advance only after the entire page succeeds.
        if (metadata.Count != newKeys.Count || metadata.Any(m => m.Type == "unknown"))
            throw new InvalidOperationException(Loc.T("读取 Key 元数据失败，请重试"));
        _overflow = overflow;
        var added = new List<KeyItemViewModel>(metadata.Count);
        foreach (var meta in metadata)
        {
            if (meta.Type == "none" || !_loadedKeys.Add(meta.Key)) continue;
            var item = new KeyItemViewModel(meta);
            Keys.Add(item);
            added.Add(item);
        }

        ApplyFilters(added);
        OnPropertyChanged(nameof(LoadedText));
    }

    private static string LiteralPattern(string query)
    {
        var text = query.Trim().Replace("\\", "\\\\").Replace("*", "\\*").Replace("?", "\\?").Replace("[", "\\[");
        return $"*{text}*";
    }

    private string BuildPattern()
    {
        if (_rangeSearch) return LiteralPattern(SearchText);
        // 模糊匹配默认是纯前端过滤：刷新/续载只扫描 *，结果由 ApplyFilters 在本地筛。
        if (SearchMode == SearchModeLocal) return "*";

        var text = SearchText.Trim();
        if (text.Length == 0) return "*";
        if (text.IndexOfAny(['*', '?', '[']) >= 0) return text;
        return $"*{text}*";
    }

    private bool IsLocalFuzzyActive =>
        SearchMode == SearchModeLocal && !string.IsNullOrWhiteSpace(SearchText);

    private void ApplyFilters(List<KeyItemViewModel>? added = null, bool forceRebuild = false)
    {
        var previousSelection = SelectedKey;
        var localQuery = IsLocalFuzzyActive ? SearchText.Trim() : null;
        var anyType = TypeFilter == Loc.T("全部");
        var expiring = TtlFilter == Loc.T("有 TTL");
        var permanent = TtlFilter == Loc.T("永不过期");
        IEnumerable<KeyItemViewModel> source = added is null
            ? _orderedKeys ??= Keys.OrderBy(k => k.Name, StringComparer.Ordinal).ToArray()
            : added.OrderBy(k => k.Name, StringComparer.Ordinal);
        var filtered = source.Where(k =>
            (anyType || string.Equals(k.Type, TypeFilter, StringComparison.OrdinalIgnoreCase)) &&
            (!expiring || k.Ttl is not null) &&
            (!permanent || k.Ttl is null) &&
            (_prefix is not null ? k.Name.StartsWith(_prefix, StringComparison.Ordinal) :
                localQuery is null || k.Name.Contains(localQuery, StringComparison.Ordinal)))
            .ToList();

        if (!forceRebuild && added is null && VisibleKeys.SequenceEqual(filtered)) return;
        if (added is not null && filtered.Count == 0)
        {
            UpdateEmptyState();
            return;
        }
        if (added is not null && VisibleKeys.Count > 0)
        {
            // Both inputs are already ordered. Only the new page needs filtering and sorting.
            var merged = new List<KeyItemViewModel>(VisibleKeys.Count + filtered.Count);
            var i = 0;
            foreach (var existing in VisibleKeys)
            {
                while (i < filtered.Count && string.CompareOrdinal(filtered[i].Name, existing.Name) < 0)
                    merged.Add(filtered[i++]);
                merged.Add(existing);
            }
            while (i < filtered.Count) merged.Add(filtered[i++]);
            VisibleKeys.ReplaceWith(merged);
            if (IsTreeView)
            {
                TreeRoots.ReplaceWith(KeyTreeBuilder.Append(TreeRoots, filtered, KeySeparator,
                    _expandedFolders, OnTreeNodePropertyChanged));
            }
        }
        else
        {
            VisibleKeys.ReplaceWith(filtered);
            RebuildTree();
        }
        UpdateEmptyState();
        SelectedKey = previousSelection is not null && VisibleKeys.Contains(previousSelection)
            ? previousSelection : null;
    }

    private void RebuildTree()
    {
        if (!IsTreeView) { TreeRoots.Clear(); return; }
        TreeRoots.ReplaceWith(KeyTreeBuilder.Build(VisibleKeys, KeySeparator, _expandedFolders, OnTreeNodePropertyChanged));
    }

    private void OnTreeNodePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(KeyTreeNodeViewModel.IsExpanded) ||
            sender is not KeyTreeNodeViewModel { IsFolder: true } node)
            return;

        if (node.IsExpanded)
            _expandedFolders.Add(node.FullPath);
        else
            _expandedFolders.Remove(node.FullPath);

        SchedulePersistExpandedFolders();
    }

    private void RebuildTreeStateKey()
        => _treeStateKey = _connectionId == Guid.Empty ? string.Empty : $"{_connectionId:N}:{Database}";

    private void LoadExpandedFolderState()
    {
        _expandedFolders.Clear();
        if (string.IsNullOrEmpty(_treeStateKey)) return;

        if (AppServices.Settings.ExpandedFolders.TryGetValue(_treeStateKey, out var paths))
        {
            foreach (var path in paths)
                _expandedFolders.Add(path);
        }
    }

    private void SchedulePersistExpandedFolders()
    {
        if (string.IsNullOrEmpty(_treeStateKey)) return;

        _treeStateSaveCts?.Cancel();
        _treeStateSaveCts?.Dispose();
        var cts = new CancellationTokenSource();
        _treeStateSaveCts = cts;
        _ = PersistExpandedFoldersAsync(cts);
    }

    private async Task PersistExpandedFoldersAsync(CancellationTokenSource cts)
    {
        var store = AppServices.SettingsStore;
        if (store is null) return;

        try
        {
            await Task.Delay(400, cts.Token);
            if (cts.IsCancellationRequested) return;

            var settings = AppServices.Settings;
            var folders = new Dictionary<string, string[]>(settings.ExpandedFolders, StringComparer.Ordinal)
            {
                [_treeStateKey] = _expandedFolders.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            };

            var updated = settings with { ExpandedFolders = folders };
            AppServices.Settings = updated;
            await store.SaveAsync(updated);
        }
        catch (OperationCanceledException)
        {
            // 更晚的展开/折叠状态会再次安排写入
        }
        catch
        {
            // 目录展开状态持久化失败不影响浏览
        }
    }

    private string FirstPageHint => AppServices.Redis?.CurrentProfile?.Environment == EnvironmentTag.Production
        ? Loc.T("生产连接不自动扫描。可手动加载首批或精确打开 Key。")
        : !AutoLoadKeys ? Loc.T("此连接已关闭自动加载。可手动加载首批。")
        : Loc.T("可直接精确打开，或按需加载首批。");

    private void UpdateScanStatus()
    {
        if (ErrorText.Length > 0) return;

        if (AwaitingFirstPage && Keys.Count == 0 && IsLocalSearchMode)
        {
            ScanStatus = FirstPageHint;
            return;
        }
        if (IsLocalFuzzyActive)
        {
            ScanStatus = Loc.F("本地过滤：显示 {0:N0} / 已加载 {1:N0} 个 Key（仅当前已加载数据）", VisibleKeys.Count, Keys.Count);
            return;
        }

        if (_rangeSearch && HasMore)
        {
            ScanStatus = Loc.F("已找到 {0} 个 Key，尚未搜完。可继续加载下一批。", Keys.Count);
            return;
        }
        ScanStatus = Keys.Count == 0
            ? HasMore ? Loc.T("本页没有匹配项，可以继续加载。") : Loc.T("没有找到匹配的 Key")
            : HasMore
                ? Loc.F("已加载 {0:N0} 个 Key（还有更多，可继续加载）", Keys.Count)
                : Loc.F("已加载 {0:N0} 个 Key（扫描完成）", Keys.Count);
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_resetting || !IsConnected) return;
        _prefix = null;
        _rangeSearch = false;
        UpdateEmptyState();
        if (IsExactMode)
        {
            if (_openingKey is not null) CancelScan();
            ErrorText = string.Empty;
            ScanStatus = Loc.T("全匹配 · Enter 打开 · Esc 返回");
            return;
        }
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();

        if (SearchMode == SearchModeLocal)
        {
            _searchModeGeneration++;
            _ = DebouncedLocalFilterAsync(_searchCts);
        }
        else
        {
            _searchModeGeneration++;
            CancelScan();
            HasMore = false;
            ScanStatus = Loc.T("输入条件后按 Enter 确认扫描一页。");
        }
    }

    partial void OnSearchModeChanged(string value)
    {
        UpdateEmptyState();
        if (_resetting || _suppressSearchModeChange) return;
        _searchModeGeneration++;

        if (!IsConnected)
        {
            if (value == SearchModeDatabase)
                RevertSearchMode(_lastStableSearchMode, Loc.T("请先连接 Redis，再启用数据库模糊搜索"));
            else
                _lastStableSearchMode = value;
            return;
        }

        if (value == SearchModeExact)
        {
            _exactReturn = Snapshot(_lastStableSearchMode);
            _rangeSearch = false;
            CancelScan();
            _prefix = null;
            HasMore = false;
            _lastStableSearchMode = value;
            ScanStatus = Loc.T("全匹配 · Enter 打开 · Esc 返回");
            return;
        }
        if (_exactReturn is not null)
        {
            ReturnFromExact();
            if (SearchMode != value) SearchMode = value;
            return;
        }
        if (value == SearchModeDatabase)
        {
            _rangeSearch = false;
            _searchSnapshot ??= Snapshot(_lastStableSearchMode);
            CancelScan();
            _lastStableSearchMode = value;
            HasMore = false;
            ScanStatus = Loc.T("输入条件后按 Enter 确认扫描一页。");
            return;
        }

        _lastStableSearchMode = value;
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();

        ActivateLocalSearch();
    }

    private async Task DebouncedLocalFilterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(180, cts.Token);
            if (cts.IsCancellationRequested) return;

            ApplyFilters();
            UpdateScanStatus();
        }
        catch (OperationCanceledException)
        {
            // 输入仍在继续
        }
    }

    /// <summary>切回纯前端模糊搜索：恢复进入服务端搜索前的 Key 集合，再在本地过滤。</summary>
    private void ActivateLocalSearch()
    {
        _scanCts?.Cancel();
        Interlocked.Increment(ref _scanGeneration);
        IsScanning = false;

        if (_searchSnapshot is { } snapshot)
        {
            _searchSnapshot = null;
            Restore(snapshot);
        }
        else ApplyFilters();
        UpdateScanStatus();
        UpdateEmptyState();
    }

    private SearchSnapshot Snapshot(string mode) => new(Keys.ToList(),
        new HashSet<string>(_loadedKeys, StringComparer.Ordinal), _nextCursor, HasMore, _overflow, AwaitingFirstPage,
        SelectedKey, mode, SearchText, TypeFilter, TtlFilter, _prefix, _rangeSearch);

    public void ReturnFromExact()
    {
        if (_exactReturn is not { } snapshot) return;
        _exactReturn = null;
        CancelScan();
        Restore(snapshot);
        ErrorText = string.Empty;
        UpdateScanStatus();
    }

    private void Restore(SearchSnapshot snapshot)
    {
        _resetting = true;
        try
        {
            SearchMode = _lastStableSearchMode = snapshot.Mode;
            SearchText = snapshot.Query;
            _prefix = snapshot.Prefix;
            _rangeSearch = snapshot.RangeSearch;
            TypeFilter = snapshot.Type;
            TtlFilter = snapshot.Ttl;
        }
        finally { _resetting = false; }
        _loadedKeys.Clear();
        _loadedKeys.UnionWith(snapshot.LoadedKeys);

        Keys.Clear();
        foreach (var key in snapshot.Keys)
            Keys.Add(key);

        _nextCursor = snapshot.NextCursor;
        _overflow = snapshot.Overflow;
        AwaitingFirstPage = snapshot.AwaitingFirst;
        HasMore = snapshot.HasMore;
        ApplyFilters();
        SelectedKey = snapshot.Selected is not null && VisibleKeys.Contains(snapshot.Selected)
            ? snapshot.Selected
            : null;
        OnPropertyChanged(nameof(LoadedText));
    }

    private async Task<bool> ConfirmRangeAsync(IRedisService redis, bool fromLocal)
    {
        var query = SearchText;
        var pattern = LiteralPattern(query);
        if (string.IsNullOrWhiteSpace(query) || pattern.Length > 128)
        {
            Notify(Loc.T("请输入明确的匹配条件，扫描模式最多 128 个字符。"), true);
            return false;
        }
        if (ConfirmationRequested is null) return false;
        var version = _searchModeGeneration;
        var session = redis.SessionVersion;
        var request = new ConfirmationRequest
        {
            Title = Loc.T("是否在当前 DB 中全库搜索？"),
            IsReadOperation = true,
            Message = $"{ContextText} · {redis.CurrentProfile?.Environment}\nSCAN MATCH {pattern} COUNT 20\n" +
                Loc.T("按字面匹配，可能增加服务器负载。每次最多扫描 100 批，命中约 100 个 Key 时暂停。可取消或继续。"),
            ConfirmText = Loc.T("开始搜索")
        };
        ConfirmationRequested.Invoke(this, request);
        return await request.WaitAsync() && version == _searchModeGeneration && SearchText == query &&
            (fromLocal ? OfferDatabaseSearch : _rangeSearch && SearchMode == SearchModeDatabase) &&
            ReferenceEquals(redis, AppServices.Redis) && redis.IsConnected && session == redis.SessionVersion;
    }

    private async Task<bool> ConfirmPageAsync(IRedisService redis)
    {
        if (_rangeSearch) return await ConfirmRangeAsync(redis, false);
        var pattern = BuildPattern();
        if (string.IsNullOrWhiteSpace(SearchText) || pattern.Length > 128 || pattern.All(c => c == '*'))
        {
            Notify(Loc.T("请输入明确的匹配条件，扫描模式最多 128 个字符。"), true);
            return false;
        }
        if (ConfirmationRequested is null) return false;
        var version = _searchModeGeneration;
        var session = redis.SessionVersion;
        var request = new ConfirmationRequest
        {
            Title = Loc.T("确认限量扫描？"),
            IsReadOperation = true,
            Message = $"{ContextText} · {redis.CurrentProfile?.Environment}\nSCAN MATCH {pattern} COUNT 20\n" +
                Loc.T("只扫描一页，可能增加服务器负载。实际返回数量由 Redis 决定。"),
            ConfirmText = Loc.T("扫描一页"),
        };
        ConfirmationRequested.Invoke(this, request);
        return await request.WaitAsync() && version == _searchModeGeneration && SearchMode == SearchModeDatabase &&
            ReferenceEquals(redis, AppServices.Redis) && redis.IsConnected && session == redis.SessionVersion;
    }

    private void RevertSearchMode(string previousMode, string message)
    {
        _suppressSearchModeChange = true;
        try
        {
            SearchMode = previousMode;
        }
        finally
        {
            _suppressSearchModeChange = false;
        }

        _lastStableSearchMode = previousMode;
        if (previousMode == SearchModeLocal)
        {
            if (_searchSnapshot is not null)
            {
                ActivateLocalSearch();
            }
            else
            {
                ApplyFilters();
                UpdateScanStatus();
                UpdateEmptyState();
            }
        }

        Notify(message);
    }

    partial void OnTypeFilterChanged(string value) { if (!_resetting) ApplyFilters(); }
    partial void OnTtlFilterChanged(string value) { if (!_resetting) ApplyFilters(); }

    partial void OnIsTreeViewChanged(bool value)
    {
        RebuildTree();
    }

    partial void OnKeySeparatorChanged(string value) => RebuildTree();

    partial void OnShowKeySizeChanged(bool value)
    {
        // 下一次刷新时生效，避免逐项重新请求
    }

    partial void OnSelectedKeyChanged(KeyItemViewModel? value)
    {
        // 联动由 Shell 订阅 PropertyChanged 处理
    }
}

/// <summary>按分隔符构建客户端虚拟目录树。展开/折叠不触发重新扫描。</summary>
public static class KeyTreeBuilder
{
    public static IReadOnlyList<KeyTreeNodeViewModel> Build(IEnumerable<KeyItemViewModel> keys, string separator,
        ISet<string>? expandedFolders = null, System.ComponentModel.PropertyChangedEventHandler? changed = null)
        => BuildLevel(keys, string.IsNullOrEmpty(separator) ? ":" : separator, 0, expandedFolders, changed);

    internal static IReadOnlyList<KeyTreeNodeViewModel> Append(IEnumerable<KeyTreeNodeViewModel> roots,
        IEnumerable<KeyItemViewModel> page, string separator, ISet<string> expanded,
        System.ComponentModel.PropertyChangedEventHandler changed)
        => BuildLevel(page, separator, 0, expanded, changed, roots);

    // Group only one level. A collapsed branch never needs all its descendants
    // constructed just to display a count. Unaffected roots survive pagination.
    private static IReadOnlyList<KeyTreeNodeViewModel> BuildLevel(IEnumerable<KeyItemViewModel> keys,
        string separator, int offset, ISet<string>? expanded, System.ComponentModel.PropertyChangedEventHandler? changed,
        IEnumerable<KeyTreeNodeViewModel>? previous = null)
    {
        var result = new List<KeyTreeNodeViewModel>();
        var groups = new Dictionary<string, List<KeyItemViewModel>>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            // A key such as "user" can itself be the parent of "user:1".
            if (key.Name.Length < offset)
            {
                result.Add(Leaf(key, key.Name));
                continue;
            }
            var end = key.Name.IndexOf(separator, offset, StringComparison.Ordinal);
            var path = end < 0 ? key.Name : key.Name[..end];
            if (!groups.TryGetValue(path, out var members))
                groups[path] = members = [];
            members.Add(key);
        }
        if (previous is not null)
        {
            foreach (var old in previous)
            {
                if (!groups.TryGetValue(old.FullPath, out var members)) result.Add(old);
                else if (old.Key is not null) members.Add(old.Key);
                else members.AddRange(old.Members!);
            }
        }

        foreach (var (path, members) in groups)
        {
            var label = path.Length == offset ? Loc.T("(空)") : path[offset..];
            if (members.Count == 1 && path == members[0].Name)
            {
                result.Add(Leaf(members[0], label));
                continue;
            }
            var folder = new KeyTreeNodeViewModel
            {
                Name = label,
                FullPath = path,
                IsExpanded = expanded?.Contains(path) == true,
                LeafCount = members.Count,
                Members = members,
                Branch = new(() => BuildLevel(members, separator, path.Length + separator.Length, expanded, changed))
            };
            if (changed is not null) folder.PropertyChanged += changed;
            result.Add(folder);
        }
        return result.OrderByDescending(n => n.IsFolder)
            .ThenByDescending(n => n.FullPath.Length < offset)
            .ThenBy(n => n.Name, StringComparer.Ordinal)
            .ThenBy(n => n.FullPath, StringComparer.Ordinal).ToArray();
    }

    private static KeyTreeNodeViewModel Leaf(KeyItemViewModel key, string name) => new()
    {
        Name = name, FullPath = key.Name, Key = key, LeafCount = 1
    };
}
