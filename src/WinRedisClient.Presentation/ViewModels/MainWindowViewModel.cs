using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinRedisClient.Core.Abstractions;
using WinRedisClient.Core.Localization;
using WinRedisClient.Core.Models;
using WinRedisClient.Core.Services;
using WinRedisClient.Presentation.Support;

namespace WinRedisClient.Presentation.ViewModels;

/// <summary>左侧导航项。</summary>
public sealed partial class NavigationItemViewModel : ObservableObject
{
    [ObservableProperty] private bool _isSelected;

    public NavigationItemViewModel(string title, string glyph, string description, object page)
    {
        Title = title;
        Glyph = glyph;
        Description = description;
        Page = page;
    }

    public string Title { get; }
    public string Glyph { get; }
    public string Description { get; }
    public object Page { get; }
}

/// <summary>全局命令面板结果项。</summary>
public sealed record PaletteItemViewModel(
    string Kind,
    string Title,
    string Subtitle,
    Func<Task> Activate);

/// <summary>
/// 应用 Shell：导航、连接生命周期、页面激活、全局搜索、通知与危险操作确认。
/// 所有命令通过 IRedisService 执行；UI 不持有假数据。
/// </summary>
public partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly List<RecentKeyEntry> _recentCache = [];
    private CancellationTokenSource? _heartbeatCts;
    private CancellationTokenSource? _toastCts;
    private int _databaseGeneration;
    private bool _suppressDatabaseChange;
    private bool _heartbeatFailureNotified;
    private bool _diffInitialized;
    private bool _closingConfirmed;
    private object? _previousPage;
    private int _selectionVersion;
    private bool _restoringSelection;
    private bool _writingKey;

    [ObservableProperty] private NavigationItemViewModel? _selectedNavigation;
    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private ConnectionItemViewModel? _activeConnection;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = string.Empty;
    [ObservableProperty] private bool _isSidebarCollapsed;
    [ObservableProperty] private bool _isAnalysisExpanded;
    [ObservableProperty] private int _databaseIndex;
    [ObservableProperty] private bool _isPaletteOpen;
    [ObservableProperty] private string _paletteQuery = string.Empty;
    [ObservableProperty] private PaletteItemViewModel? _selectedPaletteItem;
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty] private bool _isToastError;

    public MainWindowViewModel()
    {
        Connections = new ConnectionListViewModel();
        Browser = new KeyBrowserViewModel();
        Detail = new DetailPanelViewModel();
        BrowserPage = new BrowserPageViewModel(Browser, Detail);
        Monitor = new MonitorViewModel();
        Cli = new CliViewModel();
        Diff = new DiffViewModel();
        BigKey = new BigKeyViewModel();
        History = new HistoryViewModel();
        Settings = new SettingsViewModel();

        CoreNavigation =
        [
            new(Loc.T("数据浏览"), "\uE8FD", Loc.T("SCAN 浏览、查看与编辑 Key"), BrowserPage),
            new(Loc.T("命令终端"), "\uE756", Loc.T("执行 Redis 命令并查看风险级别"), Cli),
            new(Loc.T("最近与收藏"), "\uE81C", Loc.T("收藏、最近访问的 Key 与本地命令历史"), History),
        ];
        AnalysisNavigation =
        [
            new(Loc.T("实例监控"), "\uE7F4", Loc.T("INFO / SLOWLOG 实时采样"), Monitor),
            new(Loc.T("Key 对比"), "\uE8AB", Loc.T("两个独立会话内容差异比较"), Diff),
            new(Loc.T("BigKey 分析"), "\uE9D2", Loc.T("按内存与元素数量识别大 Key"), BigKey),
        ];
        SettingsNavigation =
        [
            new(Loc.T("设置"), "\uE713", Loc.T("主题、浏览、监控、历史与安全"), Settings),
        ];

        Navigation = [.. CoreNavigation, .. AnalysisNavigation, .. SettingsNavigation];
        Monitor.UpdateInterval(AppServices.Settings.MonitorIntervalSeconds);
        Monitor.IsAutoRefresh = AppServices.Settings.AutoRefreshMonitoring;
        IsSidebarCollapsed = AppServices.Settings.SidebarCollapsed;

        WireEvents();
        CurrentPage = BrowserPage;
        SelectedNavigation = Navigation[0];
        _previousPage = BrowserPage;
    }

    public ConnectionListViewModel Connections { get; }
    public KeyBrowserViewModel Browser { get; }
    public DetailPanelViewModel Detail { get; }
    public BrowserPageViewModel BrowserPage { get; }
    public MonitorViewModel Monitor { get; }
    public CliViewModel Cli { get; }
    public DiffViewModel Diff { get; }
    public BigKeyViewModel BigKey { get; }
    public HistoryViewModel History { get; }
    public SettingsViewModel Settings { get; }

    public IReadOnlyList<NavigationItemViewModel> CoreNavigation { get; }
    public IReadOnlyList<NavigationItemViewModel> AnalysisNavigation { get; }
    public IReadOnlyList<NavigationItemViewModel> SettingsNavigation { get; }
    public IReadOnlyList<NavigationItemViewModel> Navigation { get; }
    public ObservableCollection<PaletteItemViewModel> PaletteResults { get; } = [];
    public IReadOnlyList<int> DatabaseOptions { get; } = Enumerable.Range(0, 16).ToList();
    public ObservableCollection<DatabaseEntryViewModel> DatabaseEntries { get; } =
        new(Enumerable.Range(0, 16).Select(index => new DatabaseEntryViewModel(index)));

    private bool _databaseCountsLoading;
    private bool _databaseCountsLoaded;
    public IReadOnlyList<int> HistoryLimitOptions { get; } = [50, 100, 200, 500, 1000, 2000];

    public bool HasActiveConnection => ActiveConnection is not null;
    public bool IsBrowserPage => SelectedNavigation?.Page is BrowserPageViewModel;
    public bool IsProduction => AppServices.Redis?.CurrentProfile is { } current
        ? CommandGuard.Protected(current) : ActiveConnection?.IsProduction ?? false;
    public bool IsReadOnlyConnection => AppServices.Redis?.CurrentProfile?.ReadOnly ?? ActiveConnection?.IsReadOnly ?? false;
    public bool HasUnsavedChanges => Detail.IsDirty;
    public bool IsPaletteEmpty => PaletteResults.Count == 0;
    public double SidebarWidth => IsSidebarCollapsed ? 76 : 244;

    public string ConnectionSummary => ActiveConnection is null
        ? Loc.T("未连接 · 单击左侧连接名称")
        : $"{ActiveConnection.Name} · {ActiveConnection.EndpointText}";

    public string ActiveConnectionName => ActiveConnection?.Name ?? Loc.T("未连接");
    public string ActiveConnectionEndpoint => ActiveConnection?.EndpointText ?? Loc.T("单击左侧连接名称");

    public string DatabaseContextText => IsConnected ? $"DB{DatabaseIndex}" : "DB—";

    // ── 事件（由 App 层实现 UI 细节） ───────────────────────
    public event EventHandler<ConfirmationRequest>? ConfirmationRequested;
    public event EventHandler<string>? CopyRequested;
    public event EventHandler<ExportRequest>? ExportRequested;
    public event EventHandler? AddConnectionDialogRequested;
    public event EventHandler<ConnectionItemViewModel>? EditConnectionDialogRequested;
    public event EventHandler? AddKeyDialogRequested;
    public event EventHandler<KeyItemViewModel>? RenameKeyDialogRequested;
    public event EventHandler<KeyItemViewModel>? SetTtlDialogRequested;
    public event EventHandler<ThemePreference>? ThemeChangeRequested;
    public event EventHandler<AppLanguage>? LanguageChangeRequested;
    public event EventHandler<double>? FontScaleChangeRequested;
    public event EventHandler? OpenDataFolderRequested;

    private void WireEvents()
    {
        Connections.AddConnectionRequested += (_, _) => AddConnectionDialogRequested?.Invoke(this, EventArgs.Empty);
        Connections.EditConnectionRequested += (_, item) => EditConnectionDialogRequested?.Invoke(this, item);
        Connections.DeleteConnectionRequested += async (_, item) => await DeleteConnectionWithConfirmAsync(item);
        Connections.ConnectRequested += async (_, item) => await ConnectAsync(item);
        Connections.DisconnectRequested += async (_, item) => await DisconnectAsync(item);
        Connections.CopyConfigRequested += (_, text) => CopyRequested?.Invoke(this, text);
        Connections.ErrorRaised += (_, message) => ShowToast(message, true);

        Browser.BeforeOpenAsync = async name =>
        {
            if (_writingKey || Detail.IsSaving || Detail.IsSavingElement) return false;
            if (!Detail.IsDirty || Detail.KeyName == name) return true;
            if (!await Detail.ConfirmLeaveAsync()) return false;
            if (Detail.IsDirty) Detail.RevertStringCommand.Execute(null);
            return true;
        };
        Browser.FavoriteRequested += async (_, location) => await ToggleFavoriteAsync(location);
        Connections.Connections.CollectionChanged += (_, _) => OnPropertyChanged(nameof(Favorites));
        Browser.NotificationRequested += (_, message) => ShowToast(message);
        Browser.ConfirmationRequested += (_, request) => ForwardConfirmation(request);
        Browser.CopyRequested += (_, text) => CopyRequested?.Invoke(this, text);
        Browser.AddKeyRequested += (_, _) => AddKeyDialogRequested?.Invoke(this, EventArgs.Empty);
        Browser.RenameKeyRequested += (_, item) => RenameKeyDialogRequested?.Invoke(this, item);
        Browser.SetTtlRequested += (_, item) => SetTtlDialogRequested?.Invoke(this, item);
        Browser.DeleteKeyRequested += async (_, item) => await DeleteKeyWithConfirmAsync(item);
        Browser.PropertyChanged += OnBrowserPropertyChanged;

        Detail.NotificationRequested += (_, message) => ShowToast(message);
        Detail.ConfirmationRequested += (_, request) => ForwardConfirmation(request);
        Detail.CopyRequested += (_, text) => CopyRequested?.Invoke(this, text);
        Detail.RenameKeyRequested += (_, key) => RequestRenameKey(key);
        Detail.SetTtlRequested += (_, key) => RequestSetTtl(key);
        Detail.DeleteKeyRequested += async (_, key) => await RequestDeleteKeyAsync(key);
        Detail.KeyChanged += async (_, key) => await Browser.RefreshItemMetadataAsync(key);
        Detail.KeyMissing += (_, key) =>
        {
            ShowToast(Loc.F("Key“{0}”不存在或已过期", key), true);
            _ = Browser.RefreshItemMetadataAsync(key);
        };
        Detail.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DetailPanelViewModel.IsDirty))
                OnPropertyChanged(nameof(HasUnsavedChanges));
        };

        Monitor.NotificationRequested += (_, message) => ShowToast(message);

        Cli.PreviewKeyAsync = OpenKeyByNameAsync;
        Cli.BrowsePageAsync = async () =>
        {
            if (Browser.IsScanning || !IsConnected) return;
            NavigateToPage(BrowserPage);
            if (Browser.IsExactMode) Browser.ReturnFromExact();
            Browser.SearchMode = Browser.SearchModes[0];
            Browser.ClearSearch();
            await Browser.RefreshCommand.ExecuteAsync(null);
        };
        Cli.NotificationRequested += (_, message) => ShowToast(message);
        Cli.ConfirmationRequested += (_, request) => ForwardConfirmation(request);
        Cli.CopyRequested += (_, text) => CopyRequested?.Invoke(this, text);

        Diff.ConfirmationRequested += (_, request) => ForwardConfirmation(request);
        Diff.NotificationRequested += (_, message) => ShowToast(message);
        Diff.CopyRequested += (_, text) => CopyRequested?.Invoke(this, text);
        Diff.ExportRequested += (_, request) => ExportRequested?.Invoke(this, request);

        BigKey.ConfirmationRequested += (_, request) => ForwardConfirmation(request);
        BigKey.NotificationRequested += (_, message) => ShowToast(message);
        BigKey.ExportRequested += (_, request) => ExportRequested?.Invoke(this, request);
        BigKey.OpenKeyRequested += async (_, key) => await OpenKeyByNameAsync(key);

        History.NotificationRequested += (_, message) => ShowToast(message);
        History.CopyRequested += (_, text) => CopyRequested?.Invoke(this, text);
        History.OpenKeyRequested += async (_, entry) => await OpenRecentKeyAsync(entry);
        History.UseCommandRequested += (_, command) => UseCommandFromHistory(command);

        Settings.SettingsSaved += (_, settings) => ApplySettings(settings);
        Settings.ThemeChangeRequested += (_, theme) => ThemeChangeRequested?.Invoke(this, theme);
        Settings.LanguageChangeRequested += (_, language) => LanguageChangeRequested?.Invoke(this, language);
        Settings.FontScaleChangeRequested += (_, scale) => FontScaleChangeRequested?.Invoke(this, scale);
        Settings.ExportRequested += (_, request) => ExportRequested?.Invoke(this, request);
        Settings.HistoryCleared += (_, _) =>
        {
            _recentCache.Clear();
            _ = History.LoadAsync();
        };
        Settings.OpenDataFolderRequested += (_, _) => OpenDataFolderRequested?.Invoke(this, EventArgs.Empty);
        Settings.NotificationRequested += (_, message) => ShowToast(message);
        Settings.ConfirmationRequested += (_, request) => ForwardConfirmation(request);
    }

    public async Task InitializeAsync()
    {
        IsBusy = true;
        BusyText = Loc.T("正在读取本地连接配置…");
        try
        {
            await Connections.LoadAsync();
            await LoadRecentCacheAsync();
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("初始化失败：") + ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ── 连接生命周期 ───────────────────────────────────────

    public async Task ConnectAsync(ConnectionItemViewModel item)
    {
        if (IsBusy) return;
        if (item.IsConnected && ActiveConnection?.Id == item.Id)
        {
            if (AppServices.Settings.BrowseOnConnect) NavigateToPage(BrowserPage);
            if (IsBrowserPage && Browser.Keys.Count == 0 && CanRefreshBrowser())
            {
                if (Browser.HasMore) await Browser.LoadNextOnScrollAsync();
                else await Browser.RefreshCommand.ExecuteAsync(null);
            }
            return;
        }

        if (Cli.IsExecuting)
        {
            ShowToast(Loc.T("终端命令正在执行，请完成后再切换连接"), true);
            return;
        }
        if (!await ConfirmDiscardDirtyAsync()) return;
        if (IsBusy) return;
        IsBusy = true;
        BusyText = Loc.F("正在连接 {0}…", item.Name);
        var pool = AppServices.Settings.KeepIdleConnections ? AppServices.Redis as IRedisSessionRetention : null;
        // 正常切换时由服务接管旧会话。已编辑或失联的会话必须销毁。
        var retainActive = pool != null && IsConnected &&
            ActiveConnection is { IsConnected: true, HasPendingProfile: false };
        await DisconnectCoreAsync(silent: true, retainActive);

        var redis = AppServices.Redis;
        if (redis is null)
        {
            IsBusy = false;
            ShowToast(Loc.T("Redis 服务未初始化"), true);
            return;
        }

        item.IdleDatabase = null;
        item.State = ConnectionState.Connecting;
        item.LastError = string.Empty;
        item.LatencyText = "—";
        _heartbeatFailureNotified = false;

        try
        {
            var profile = item.ToProfile();
            TimeSpan? connectionPing = null;
            if (pool != null) connectionPing = await pool.SwitchSessionAsync(profile);
            else await redis.ConnectAsync(profile);
            // 恢复上次 DB 仅作用于工作区，不改写默认数据库。
            profile = profile with { Database = redis.Database };

            var versionTask = redis.GetServerVersionAsync();
            var sizeTask = redis.GetDatabaseSizeAsync();
            var pingTask = connectionPing is { } elapsed ? Task.FromResult(elapsed) : redis.PingAsync();
            await Task.WhenAll(versionTask, sizeTask, pingTask);

            item.RedisVersion = versionTask.Result ?? string.Empty;
            item.KeyCount = sizeTask.Result;
            item.LatencyText = $"{pingTask.Result.TotalMilliseconds:0} ms";
            ActiveConnection = item;
            Connections.SelectedConnection = item;
            IsConnected = true;
            _suppressDatabaseChange = true;
            DatabaseIndex = Math.Clamp(profile.Database, 0, 15);
            _suppressDatabaseChange = false;
            ResetDatabaseEntries();
            DatabaseEntries[DatabaseIndex].SetCount(item.KeyCount);
            item.State = ConnectionState.Connected;
            UpdateConnectionComputed();

            ConfigureFeatureViewModels(profile);
            Browser.Reset();
            Cli.Configure(true, profile.Name, profile.Database, profile.Id);
            BigKey.Activate();
            await Detail.LoadAsync(null);

            if (CommandGuard.CanLoadBrowserPage(profile))
            {
                await Browser.RefreshCommand.ExecuteAsync(null);
                _ = Browser.AutoLoadAsync();
            }
            StartHeartbeat();
            // 连接流程已按安全策略加载数据，导航时不再发起第二次扫描。
            if (AppServices.Settings.BrowseOnConnect) NavigateToPage(BrowserPage);
            else if (CurrentPage == Monitor) _ = Monitor.ActivateAsync();
            ShowToast(Loc.F("已连接 {0} · Redis {1} · {2}", profile.Name, item.RedisVersion, item.LatencyText));
        }
        catch (Exception ex)
        {
            // 握手成功后 INFO / DBSIZE 等初始化仍可能失败，关闭已创建的会话。
            await DisconnectCoreAsync(silent: true);
            item.State = ConnectionState.Failed;
            item.LastError = UiText.Redact(ex.Message, item.Password, item.SshPassword);
            item.LatencyText = "—";
            ShowToast(Loc.F("连接失败：{0}", item.LastError), true);
        }
        finally
        {
            IsBusy = false;
            UpdateConnectionComputed();
            if (pool != null) await RefreshIdleAsync(pool);
        }
    }

    public async Task DisconnectAsync(ConnectionItemViewModel? item = null)
    {
        if (IsBusy) return;
        if (item is { IsRetained: true })
        {
            await CloseIdleAsync(item.Id);
            ShowToast(Loc.F("已断开后台连接：{0}", item.Name));
            return;
        }
        if (item != null && item.Id != ActiveConnection?.Id) return;
        if (!await ConfirmDiscardDirtyAsync() || IsBusy) return;
        IsBusy = true;
        BusyText = Loc.T("正在断开连接…");
        try { await DisconnectCoreAsync(silent: false); }
        finally { IsBusy = false; }
    }

    private async Task DisconnectCoreAsync(bool silent, bool retainActive = false)
    {
        StopHeartbeat();
        _databaseGeneration++;
        _selectionVersion++;
        IsConnected = false;
        ConfigureDisconnectedState();
        if (ActiveConnection is { } active) Connections.ResetSession(active);

        try
        {
            if (!retainActive && AppServices.Redis is not null)
                await AppServices.Redis.DisconnectAsync();
        }
        catch
        {
            // 释放失败不阻断 UI
        }

        ActiveConnection = null;
        IsConnected = false;
        _suppressDatabaseChange = true;
        DatabaseIndex = 0;
        _suppressDatabaseChange = false;
        UpdateConnectionComputed();

        if (!silent)
            ShowToast(Loc.T("已断开连接"));
    }

    private void ConfigureFeatureViewModels(ConnectionProfile profile)
    {
        var settings = AppServices.Settings;
        Browser.Configure(true, profile.Name, profile.Database, profile.ReadOnly,
            settings.KeySeparator, settings.UseDirectoryView, settings.ShowKeySize, profile.AutoLoadKeys, profile.Id);
        Monitor.UpdateInterval(settings.MonitorIntervalSeconds);
        Monitor.IsAutoRefresh = settings.AutoRefreshMonitoring;
        Monitor.IsConnected = true;
    }

    private void ConfigureDisconnectedState()
    {
        ResetDatabaseEntries();
        Browser.Configure(false, string.Empty, 0, false,
            AppServices.Settings.KeySeparator, AppServices.Settings.UseDirectoryView,
            AppServices.Settings.ShowKeySize);
        Browser.Reset();
        _ = Detail.LoadAsync(null);
        Cli.Configure(false, string.Empty, 0, Guid.Empty);
        Monitor.Deactivate();
        Monitor.ResetConnection();
        BigKey.IsConnected = false;
        BigKey.ResetResults();
    }

    private void UpdateConnectionComputed()
    {
        OnPropertyChanged(nameof(HasActiveConnection));
        OnPropertyChanged(nameof(IsProduction));
        OnPropertyChanged(nameof(IsReadOnlyConnection));
        OnPropertyChanged(nameof(ConnectionSummary));
        OnPropertyChanged(nameof(ActiveConnectionName));
        OnPropertyChanged(nameof(ActiveConnectionEndpoint));
        OnPropertyChanged(nameof(DatabaseContextText));
    }

    private void StartHeartbeat()
    {
        StopHeartbeat();
        var cts = new CancellationTokenSource();
        _heartbeatCts = cts;
        _ = HeartbeatLoopAsync(cts);
    }

    private void StopHeartbeat()
    {
        _heartbeatCts?.Cancel();
        _heartbeatCts?.Dispose();
        _heartbeatCts = null;
    }

    private async Task HeartbeatLoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                if (token.IsCancellationRequested) break;
                if (!IsConnected || ActiveConnection is null) break;

                var redis = AppServices.Redis;
                if (redis is not { IsConnected: true })
                {
                    HandleHeartbeatFailure(Loc.T("连接已断开"));
                    break;
                }

                try
                {
                    var version = Browser.ContextVersion;
                    var ping = await redis.PingAsync(token);
                    if (token.IsCancellationRequested) return;
                    var size = await redis.GetDatabaseSizeAsync(token);
                    if (token.IsCancellationRequested || version != Browser.ContextVersion || ActiveConnection is null) continue;
                    ActiveConnection.LatencyText = $"{ping.TotalMilliseconds:0} ms";
                    ActiveConnection.KeyCount = size;
                    DatabaseEntries[Math.Clamp(DatabaseIndex, 0, 15)].SetCount(size);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) return;
                    HandleHeartbeatFailure(UiText.Redact(ex.Message,
                        ActiveConnection?.Password, ActiveConnection?.SshPassword));
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    private void HandleHeartbeatFailure(string message)
    {
        if (IsConnected)
        {
            IsConnected = false;
            if (ActiveConnection is not null)
            {
                Connections.SelectedConnection = null;
                ActiveConnection.State = ConnectionState.Failed;
                ActiveConnection.LastError = message;
                ActiveConnection.LatencyText = "—";
            }
        }

        if (!_heartbeatFailureNotified)
        {
            _heartbeatFailureNotified = true;
            ShowToast(Loc.T("与 Redis 的连接已断开：") + message, true);
        }

        UpdateConnectionComputed();
    }

    partial void OnDatabaseIndexChanged(int value)
    {
        if (_suppressDatabaseChange) return;
        if (!IsConnected) return;
        _ = SwitchDatabaseAsync(value);
    }

    private async Task SwitchDatabaseAsync(int database, bool browse = true)
    {
        var redis = AppServices.Redis;
        if (redis is null || !IsConnected) return;

        var originalContext = Browser.ContextVersion;
        if (!await ConfirmDiscardDirtyAsync() || originalContext != Browser.ContextVersion)
        {
            RevertDatabaseIndex(redis.Database);
            return;
        }

        if (!redis.SelectDatabase(database))
        {
            ShowToast(Loc.F("无法切换到 DB{0}", database), true);
            RevertDatabaseIndex(redis.Database);
            return;
        }

        // No await between selecting a DB and invalidating the previous workspace.
        var generation = ++_databaseGeneration;
        _selectionVersion++;
        Browser.UpdateDatabase(database);
        Browser.Reset();
        await Detail.LoadAsync(null);
        Cli.Configure(true, ActiveConnection?.Name ?? string.Empty, database,
            ActiveConnection?.Id ?? Guid.Empty);
        BigKey.ResetResults();
        OnPropertyChanged(nameof(DatabaseContextText));

        try
        {
            var size = await redis.GetDatabaseSizeAsync();
            if (generation != _databaseGeneration) return;
            if (ActiveConnection is not null) ActiveConnection.KeyCount = size;
            DatabaseEntries[database].SetCount(size);
        }
        catch { /* DBSIZE is optional. */ }
        if (generation != _databaseGeneration) return;
        if (CurrentPage is MonitorViewModel)
            await Monitor.RefreshAsync(includeSlowLog: false);

        if (generation != _databaseGeneration || !browse || Browser.IsExactMode ||
            !CommandGuard.CanLoadBrowserPage(redis.CurrentProfile) || ActiveConnection?.AutoLoadKeys != true) return;
        await Browser.RefreshCommand.ExecuteAsync(null);
        if (generation != _databaseGeneration) return;
        if (ActiveConnection?.AutoLoadKeys == true)
            _ = Browser.AutoLoadAsync();
        ShowToast(Loc.F("已切换到 DB{0}", database));
    }

    /// <summary>打开数据库下拉时刷新各 DB 的 Key 数量（INFO keyspace 一次读取）。</summary>
    public async Task RefreshDatabaseKeyCountsAsync()
    {
        if (!IsConnected || AppServices.Redis is null)
        {
            ResetDatabaseEntries();
            return;
        }

        if (_databaseCountsLoading) return;
        var version = Browser.ContextVersion;
        _databaseCountsLoading = true;

        if (!_databaseCountsLoaded)
        {
            foreach (var entry in DatabaseEntries)
                entry.SetLoading();
        }

        try
        {
            var counts = await AppServices.Redis.GetDatabaseKeyCountsAsync();
            if (version != Browser.ContextVersion) return;
            foreach (var entry in DatabaseEntries)
                entry.SetCount(counts.TryGetValue(entry.Number, out var count) ? count : 0);
            _databaseCountsLoaded = true;
        }
        catch
        {
            if (version != Browser.ContextVersion) return;
            // 数量只是辅助信息，读取失败不打断 DB 切换；下次打开下拉时重试。
            foreach (var entry in DatabaseEntries)
                entry.SetCount(null);
            _databaseCountsLoaded = false;
        }
        finally
        {
            _databaseCountsLoading = false;
        }
    }

    private void ResetDatabaseEntries()
    {
        _databaseCountsLoaded = false;
        foreach (var entry in DatabaseEntries)
            entry.SetCount(null);
    }

    private void RevertDatabaseIndex(int actual)
    {
        _suppressDatabaseChange = true;
        DatabaseIndex = Math.Clamp(actual, 0, 15);
        _suppressDatabaseChange = false;
    }

    // ── 导航与页面 ────────────────────────────────────────

    [RelayCommand]
    private void Navigate(NavigationItemViewModel item)
    {
        if (item.Page == History) HistoryTab = 1;
        if (AnalysisNavigation.Contains(item)) IsAnalysisExpanded = true;
        SelectedNavigation = item;
    }

    partial void OnSelectedNavigationChanged(NavigationItemViewModel? value)
    {
        if (value is null) return;

        if (_previousPage is MonitorViewModel && !ReferenceEquals(value.Page, Monitor))
            Monitor.Deactivate();

        foreach (var entry in Navigation) entry.IsSelected = entry == value;
        if (AnalysisNavigation.Contains(value)) IsAnalysisExpanded = true;
        else if (AnalysisNavigation.Any(n => n.Page == _previousPage)) IsAnalysisExpanded = false;
        if (value.Page == History) HistoryTab = 1;
        CurrentPage = value.Page;
        _previousPage = value.Page;
        OnPropertyChanged(nameof(IsBrowserPage));
        _ = ActivatePageAsync(value);
    }

    private bool CanRefreshBrowser() =>
        !IsBusy && IsConnected && !Browser.IsScanning && Browser.IsLocalSearchMode &&
        string.IsNullOrEmpty(Browser.SearchText) && !Detail.IsDirty && !Detail.IsSaving &&
        !Detail.IsSavingElement && !_writingKey && CommandGuard.CanLoadBrowserPage(AppServices.Redis?.CurrentProfile);

    private async Task ActivatePageAsync(NavigationItemViewModel item)
    {
        try
        {
            switch (item.Page)
            {
                case BrowserPageViewModel:
                    if (_targetedNavigation || !CanRefreshBrowser()) break;
                    var context = Browser.ContextVersion;
                    await Browser.RefreshCommand.ExecuteAsync(null);
                    if (context == Browser.ContextVersion && CurrentPage == BrowserPage)
                        _ = Browser.AutoLoadAsync();
                    break;
                case MonitorViewModel:
                    Monitor.IsConnected = IsConnected;
                    await Monitor.ActivateAsync();
                    break;
                case CliViewModel:
                    await Cli.ActivateAsync();
                    break;
                case DiffViewModel:
                    if (!_diffInitialized)
                    {
                        _diffInitialized = true;
                        var current = IsConnected && ActiveConnection != null
                            ? ActiveConnection.ToProfile() with { Database = DatabaseIndex } : null;
                        await Diff.PrefillAsync(current, Browser.SelectedKey?.Name);
                    }
                    else
                    {
                        await Diff.LoadConnectionsAsync();
                    }
                    break;
                case BigKeyViewModel:
                    BigKey.Activate();
                    break;
                case HistoryViewModel:
                    await History.ActivateAsync();
                    break;
                case SettingsViewModel:
                    Settings.LoadFrom(AppServices.Settings);
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("打开页面失败：") + ex.Message, true);
        }
    }

    // 最近记录、收藏和终端的定向打开自行加载，避免与自动扫描竞争。
    private bool _targetedNavigation;

    private void NavigateToPage(object page)
    {
        var item = Navigation.FirstOrDefault(n => ReferenceEquals(n.Page, page));
        if (item == null) return;
        _targetedNavigation = true;
        try { SelectedNavigation = item; }
        finally { _targetedNavigation = false; }
    }

    [RelayCommand]
    private void CopyEndpoint()
    {
        var endpoint = ActiveConnection?.EndpointText;
        if (!string.IsNullOrWhiteSpace(endpoint))
            CopyRequested?.Invoke(this, endpoint);
    }

    [RelayCommand]
    private void ToggleSidebar()
    {
        IsSidebarCollapsed = !IsSidebarCollapsed;
        OnPropertyChanged(nameof(SidebarWidth));
        _ = PersistSidebarStateAsync();
    }

    private async Task PersistSidebarStateAsync()
    {
        var store = AppServices.SettingsStore;
        if (store is null) return;
        try
        {
            var updated = AppServices.Settings with { SidebarCollapsed = IsSidebarCollapsed };
            AppServices.Settings = updated;
            await store.SaveAsync(updated);
        }
        catch
        {
            // 界面状态持久化失败不影响使用
        }
    }

    [RelayCommand]
    private async Task RefreshCurrentPage()
    {
        if (!IsConnected)
        {
            ShowToast(Loc.T("未连接 Redis"), true);
            return;
        }

        switch (CurrentPage)
        {
            case BrowserPageViewModel:
                await Browser.RefreshCommand.ExecuteAsync(null);
                break;
            case MonitorViewModel:
                await Monitor.RefreshAsync(includeSlowLog: true);
                break;
            case CliViewModel:
                await Cli.LoadHistoryAsync();
                break;
            case BigKeyViewModel:
                BigKey.RefreshCommand.Execute(null);
                break;
            case HistoryViewModel:
                await History.LoadAsync();
                break;
            case DiffViewModel:
                ShowToast(Loc.T("Key 对比请点击“开始比较”刷新结果"));
                break;
        }
    }

    [RelayCommand]
    private void DismissToast()
    {
        _toastCts?.Cancel();
        IsToastVisible = false;
    }

    // ── Key 操作（浏览器 / 详情共用确认路径） ───────────────

    private KeyItemViewModel? FindLoadedKey(string key)
        => Browser.Keys.FirstOrDefault(k => string.Equals(k.Name, key, StringComparison.Ordinal));

    private void RequestRenameKey(string key)
    {
        var item = FindLoadedKey(key);
        if (item is null)
        {
            ShowToast(Loc.F("当前列表中没有 Key“{0}”，请先刷新", key), true);
            return;
        }

        RenameKeyDialogRequested?.Invoke(this, item);
    }

    private void RequestSetTtl(string key)
    {
        var item = FindLoadedKey(key);
        if (item is null)
        {
            ShowToast(Loc.F("当前列表中没有 Key“{0}”，请先刷新", key), true);
            return;
        }

        SetTtlDialogRequested?.Invoke(this, item);
    }

    private async Task RequestDeleteKeyAsync(string key)
    {
        var item = FindLoadedKey(key);
        if (item is null)
        {
            ShowToast(Loc.F("当前列表中没有 Key“{0}”，请先刷新", key), true);
            return;
        }

        await DeleteKeyWithConfirmAsync(item);
    }

    private bool CanWriteKey(KeyItemViewModel item) =>
        IsConnected && !_writingKey && !Detail.IsSaving && !Detail.IsSavingElement && Browser.Keys.Contains(item);

    private async Task<CommandResult> WriteKeyAsync(Func<Task<CommandResult>> operation, string key)
    {
        _writingKey = true;
        try
        {
            var result = await operation();
            if (result.Outcome == ExecutionOutcome.OutcomeUnknown)
            {
                if (Browser.Keys.Any(k => k.Name == key)) await Browser.RefreshItemMetadataAsync(key);
                else if (AppServices.Redis is { } redis)
                {
                    try { await redis.GetMetadataAsync(key, false); }
                    catch { /* Keep the original unknown outcome. Never repeat a write. */ }
                }
            }
            return result;
        }
        finally { _writingKey = false; }
    }

    private Task<bool> AuthorizeProductionWriteAsync(string key, string operation)
    {
        if (!IsProduction || !AppServices.Settings.ConfirmProductionWrites) return Task.FromResult(true);
        return ConfirmAsync(new ConfirmationRequest
        {
            Title = Loc.T("生产环境写入确认"),
            Message = $"{ActiveConnectionName} · DB{DatabaseIndex}\n{operation}\n{key}",
            ConfirmText = Loc.T("确认写入"),
            RequiredText = key,
        });
    }

    public async Task DeleteKeyWithConfirmAsync(KeyItemViewModel item)
    {
        if (!CanWriteKey(item)) return;
        if (Detail.KeyName == item.Name && !await ConfirmDiscardDirtyAsync()) return;
        var production = IsProduction;
        var confirmed = await ConfirmAsync(new ConfirmationRequest
        {
            Title = Loc.T("删除 Key 确认"),
            Message = Loc.F("即将删除 Key：\\n{0}\\n\\n", item.Name) +
                      Loc.F("连接：{0} · DB{1}\\n", ActiveConnection?.Name, DatabaseIndex) +
                      Loc.T("使用 UNLINK 删除，立即生效且不可撤销。后台内存回收仍会消耗资源。"),
            ConfirmText = Loc.T("删除 Key"),
            CancelText = Loc.T("取消"),
            IsDanger = true,
            RequiredText = production ? item.Name : null,
        });

        if (!confirmed || !CanWriteKey(item)) return;

        var result = await WriteKeyAsync(() => Browser.DeleteAsync(item, confirmed: true), item.Name);
        if (!result.IsSuccess)
        {
            ShowToast(Loc.T("删除失败：") + DescribeFailure(result), true);
            return;
        }

        if (Detail.KeyName == item.Name)
            await Detail.LoadAsync(null);

        ShowToast(Loc.F("已删除 Key：{0}", item.Name));
    }

    public async Task RenameKeyAsync(KeyItemViewModel item, string newName)
    {
        if (!IsConnected) return;
        if (string.IsNullOrWhiteSpace(newName))
        {
            ShowToast(Loc.T("新 Key 名称不能为空"), true);
            return;
        }

        var confirmed = false;
        if (IsProduction)
        {
            confirmed = await ConfirmAsync(new ConfirmationRequest
            {
                Title = Loc.T("生产环境重命名确认"),
                Message = $"{ActiveConnectionName} · DB{DatabaseIndex}\n" +
                          Loc.F("即将在生产环境将 Key“{0}”重命名为“{1}”。\\n", item.Name, newName) +
                          Loc.T("若目标已存在，操作会被拒绝。"),
                ConfirmText = Loc.T("确认重命名"),
                CancelText = Loc.T("取消"),
                IsDanger = true,
                RequiredText = item.Name,
            });
            if (!confirmed) return;
        }

        if (!CanWriteKey(item)) return;
        var editing = Detail.KeyName == item.Name;
        if (editing && !await ConfirmDiscardDirtyAsync()) return;
        if (!CanWriteKey(item)) return;
        var result = await WriteKeyAsync(() => Browser.RenameAsync(item, newName, confirmed), item.Name);
        if (!result.IsSuccess)
        {
            ShowToast(Loc.T("重命名失败：") + DescribeFailure(result), true);
            return;
        }

        if (editing) await Detail.LoadAsync(item, force: true);
        ShowToast(Loc.F("已重命名为：{0}", newName));
    }

    public async Task SetTtlAsync(KeyItemViewModel item, TimeSpan? ttl)
    {
        if (!IsConnected) return;

        if (!CanWriteKey(item) || !await AuthorizeProductionWriteAsync(item.Name,
                $"TTL · {TtlFormatter.Format(ttl)}") || !CanWriteKey(item)) return;
        var result = await WriteKeyAsync(() => Browser.SetTtlAsync(item, ttl, confirmed: true), item.Name);
        if (!result.IsSuccess)
        {
            ShowToast(Loc.T("设置 TTL 失败：") + DescribeFailure(result), true);
            return;
        }

        Detail.UpdateTtl(item);

        ShowToast(ttl is null
            ? Loc.F("已清除 {0} 的过期时间", item.Name)
            : Loc.F("已设置 TTL：{0}", TtlFormatter.Format(ttl)));
    }

    public async Task CreateKeyAsync(string name, string type, IReadOnlyList<string> values,
        TimeSpan? ttl, bool allowOverwrite)
    {
        if (!IsConnected)
        {
            ShowToast(Loc.T("未连接 Redis"), true);
            return;
        }

        var redis = AppServices.Redis;
        if (redis is null) return;

        name = name.Trim();
        if (name.Length == 0)
        {
            ShowToast(Loc.T("Key 名称不能为空"), true);
            return;
        }

        try
        {
            var context = Browser.ContextVersion;
            if (!await ConfirmDiscardDirtyAsync()) return;
            var draftKey = Detail.KeyName;
            var draft = Detail.EditorText;
            var exists = await redis.KeyExistsAsync(name);
            if (context != Browser.ContextVersion) return;

            if (exists && !allowOverwrite)
            {
                ShowToast(Loc.F("Key“{0}”已经存在，请修改名称或选择覆盖", name), true);
                return;
            }

            if ((exists && IsProduction) || CommandGuard.Oversized(values))
            {
                await ConfirmAsync(new ConfirmationRequest
                {
                    Title = Loc.T("已拦截命令"), IsNotice = true, CancelText = Loc.T("关闭"),
                    Message = $"{ActiveConnectionName} · DB{DatabaseIndex}\n{name}\n" + (exists && IsProduction
                        ? Loc.T("覆盖旧值可能同步释放大 Key，已阻止覆盖创建。")
                        : Loc.T("参数过多或超过 256 KiB，请拆分操作。"))
                });
                return;
            }
            if (exists)
            {
                var overwriteConfirmed = await ConfirmAsync(new ConfirmationRequest
                {
                    Title = Loc.T("覆盖已存在的 Key"),
                    Message = Loc.F("Key“{0}”已经存在于 {1} · DB{2}。\\n", name, ActiveConnection?.Name, DatabaseIndex) +
                              Loc.T("覆盖会同步释放旧值，可能造成延迟。原内容和过期设置将被替换。"),
                    ConfirmText = Loc.T("覆盖创建"),
                    CancelText = Loc.T("取消"),
                    IsDanger = true,
                    RequiredText = IsProduction ? name : null,
                });
                if (!overwriteConfirmed) return;
            }
            else if (!await AuthorizeProductionWriteAsync(name, Loc.T("新建 Key"))) return;
            if (context != Browser.ContextVersion || _writingKey) return;
            var result = await WriteKeyAsync(async () =>
                (await Browser.CreateAsync(name, type, values, ttl, exists, confirmed: true)).Result, name);
            if (!result.IsSuccess)
            {
                ShowToast(Loc.T("创建失败：") + DescribeFailure(result), true);
                return;
            }

            if (Detail.IsDirty && Detail.KeyName == draftKey && Detail.EditorText == draft)
                Detail.RevertStringCommand.Execute(null);
            if (!await Browser.OpenKeyAsync(name))
            {
                ShowToast(Loc.T("Key 已创建，暂时无法读取详情"), true);
                return;
            }
            ShowToast(Loc.F("已创建 {0} Key：{1}", type, name));
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("创建失败：") + UiText.Redact(ex.Message, redis.CurrentProfile?.Password), true);
        }
    }

    public async Task SaveConnectionAsync(ConnectionProfile profile)
    {
        var item = await Connections.SaveAsync(profile);
        if (item is null) return;

        if (item.IsRetained) await CloseIdleAsync(item.Id);
        if (ActiveConnection?.Id == profile.Id)
            ShowToast(Loc.T("连接配置已保存；重新连接后新配置生效"));
        else
            ShowToast(Loc.F("已保存连接：{0}", profile.Name));
    }

    public async Task DeleteConnectionWithConfirmAsync(ConnectionItemViewModel item)
    {
        var message = Loc.F("将删除本地连接配置“{0}”（{1}）。\\n", item.Name, item.EndpointText) +
                      Loc.T("这不会删除 Redis 服务端的数据。");
        if (ActiveConnection?.Id == item.Id)
            message += Loc.T("\n\n该连接当前处于已连接状态，删除后将断开连接。");

        var confirmed = await ConfirmAsync(new ConfirmationRequest
        {
            Title = Loc.T("删除连接配置"),
            Message = message,
            ConfirmText = Loc.T("删除连接"),
            CancelText = Loc.T("取消"),
            IsDanger = true,
        });
        if (!confirmed) return;

        if (ActiveConnection?.Id == item.Id)
        {
            if (!await ConfirmDiscardDirtyAsync()) return;
            await DisconnectCoreAsync(silent: true);
        }

        if (item.IsRetained) await CloseIdleAsync(item.Id);
        var deleted = await Connections.DeleteAsync(item);
        if (deleted)
            ShowToast(Loc.F("已删除连接：{0}", item.Name));
    }

    // ── 最近访问 / 全局搜索 ────────────────────────────────

    private async Task LoadRecentCacheAsync()
    {
        var store = AppServices.HistoryStore;
        if (store is null) return;
        try
        {
            var recent = await store.GetRecentAsync();
            _recentCache.Clear();
            _recentCache.AddRange(recent);
        }
        catch
        {
            // 历史不可用时仅影响搜索建议
        }
    }

    private async Task HandleSelectedKeyAsync(KeyItemViewModel? key)
    {
        var version = ++_selectionVersion;
        if (key is null)
        {
            if (Detail.IsDirty || Detail.IsSaving || Detail.IsSavingElement)
                Detail.OutsideFilter = true;
            else
                await Detail.LoadAsync(null);
            return;
        }

        if (Detail.HasKey && Detail.KeyName == key.Name && Detail.IsDirty)
        {
            Detail.OutsideFilter = false;
            return;
        }

        if (!await ConfirmDiscardDirtyAsync())
        {
            if (version != _selectionVersion) return;
            _restoringSelection = true;
            try
            {
                Browser.SelectedKey = Browser.VisibleKeys.FirstOrDefault(k => k.Name == Detail.KeyName);
                Detail.OutsideFilter = Browser.SelectedKey is null;
            }
            finally { _restoringSelection = false; }
            return;
        }

        if (version != _selectionVersion) return;
        await Detail.LoadAsync(key);
        if (version != _selectionVersion || !IsConnected || !Detail.LoadSucceeded ||
            !ReferenceEquals(Browser.SelectedKey, key)) return;

        var settings = AppServices.Settings;
        if (!settings.RecentKeysEnabled || AppServices.HistoryStore is null) return;

        var redis = AppServices.Redis;
        var profile = redis?.CurrentProfile;
        if (redis is null || profile is null) return;

        var entry = new RecentKeyEntry(profile.Id, profile.Name, redis.Database, key.Name, DateTimeOffset.Now);
        _recentCache.RemoveAll(r => string.Equals(r.Key, key.Name, StringComparison.Ordinal) &&
                                    r.ConnectionId == profile.Id && r.Database == redis.Database);
        _recentCache.Insert(0, entry);
        while (_recentCache.Count > 100) _recentCache.RemoveAt(_recentCache.Count - 1);

        try
        {
            await AppServices.HistoryStore.AddRecentAsync(entry);
        }
        catch
        {
            // 历史写入失败不阻断浏览
        }
    }

    private void OnBrowserPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KeyBrowserViewModel.SelectedKey))
        {
            if (_restoringSelection) return;
            _ = HandleSelectedKeyAsync(Browser.SelectedKey);
        }
    }

    private async Task OpenRecentKeyAsync(RecentKeyEntry entry)
    {
        var redis = AppServices.Redis;
        if (redis is not { IsConnected: true })
        {
            ShowToast(Loc.T("请先连接 Redis"), true);
            return;
        }

        var profile = redis.CurrentProfile;
        if (profile is null || profile.Id != entry.ConnectionId)
        {
            ShowToast(Loc.F("该记录来自连接“{0}”，请先连接对应实例", entry.ConnectionName), true);
            return;
        }

        NavigateToPage(BrowserPage);

        if (redis.Database != entry.Database)
        {
            _suppressDatabaseChange = true;
            DatabaseIndex = entry.Database;
            _suppressDatabaseChange = false;
            await SwitchDatabaseAsync(entry.Database, browse: false);
            if (redis.Database != entry.Database || redis.CurrentProfile?.Id != entry.ConnectionId) return;
        }

        await Browser.OpenKeyAsync(entry.Key);
    }

    private void UseCommandFromHistory(string command)
    {
        NavigateToPage(Cli);
        Cli.Input = command;
    }

    public async Task OpenKeyByNameAsync(string key)
    {
        if (!IsConnected)
        {
            ShowToast(Loc.T("请先连接 Redis"), true);
            return;
        }

        NavigateToPage(BrowserPage);
        await Browser.OpenKeyAsync(key);
    }

    [RelayCommand]
    private async Task OpenPalette()
    {
        IsPaletteOpen = true;
        PaletteQuery = string.Empty;
        RebuildPalette();

        try
        {
            await History.LoadAsync();
            await LoadRecentCacheAsync();
        }
        catch
        {
            // 建议数据不可用时仍可搜索页面与已加载 Key
        }

        RebuildPalette();
    }

    [RelayCommand]
    private void ClosePalette() => IsPaletteOpen = false;

    [RelayCommand]
    private async Task ExecutePaletteItem()
    {
        var item = SelectedPaletteItem;
        if (item is null) return;

        IsPaletteOpen = false;
        try
        {
            await item.Activate();
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("执行失败：") + ex.Message, true);
        }
    }

    public void MovePaletteSelection(int delta)
    {
        if (PaletteResults.Count == 0) return;
        var index = SelectedPaletteItem is null ? -1 : PaletteResults.IndexOf(SelectedPaletteItem);
        index = Math.Clamp(index + delta, 0, PaletteResults.Count - 1);
        SelectedPaletteItem = PaletteResults[index];
    }

    /// <summary>由 View 层展示操作反馈（复制、导出等）。</summary>
    public void Notify(string message, bool isError = false) => ShowToast(message, isError);

    partial void OnPaletteQueryChanged(string value) => RebuildPalette();

    private void RebuildPalette()
    {
        var results = new List<PaletteItemViewModel>();
        var query = PaletteQuery.Trim();

        foreach (var row in Favorites.Where(f =>
                     f.Location.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     f.Context.Contains(query, StringComparison.CurrentCultureIgnoreCase)).Take(8))
            results.Add(new PaletteItemViewModel(Loc.T("收藏"), row.Location.Name, row.Context, () => OpenFavorite(row)));

        if (query.Length == 0)
        {
            foreach (var nav in Navigation)
                results.Add(PageItem(nav));

            foreach (var recent in _recentCache.Take(5))
                results.Add(RecentItem(recent));
        }
        else
        {
            foreach (var nav in Navigation.Where(n =>
                         n.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                         n.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
                results.Add(PageItem(nav));

            foreach (var key in Browser.VisibleKeys
                         .Where(k => k.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                         .Take(15))
            {
                var target = key;
                results.Add(new PaletteItemViewModel(
                    "Key",
                    target.Name,
                    $"{target.TypeDisplay} · TTL {target.TtlText} · {target.SizeText}",
                    async () => await OpenKeyByNameAsync(target.Name)));
            }

            foreach (var recent in _recentCache
                         .Where(r => r.Key.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                         .Take(5))
                results.Add(RecentItem(recent));

            foreach (var entry in History.Commands
                         .Where(c => c.Command.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                         .Take(5))
            {
                var target = entry;
                results.Add(new PaletteItemViewModel(
                    Loc.T("命令"),
                    target.CommandPreview,
                    target.TimeText,
                    () =>
                    {
                        UseCommandFromHistory(target.Command);
                        return Task.CompletedTask;
                    }));
            }
        }

        PaletteResults.Clear();
        foreach (var item in results) PaletteResults.Add(item);

        SelectedPaletteItem = PaletteResults.FirstOrDefault();
        OnPropertyChanged(nameof(IsPaletteEmpty));
    }

    private PaletteItemViewModel PageItem(NavigationItemViewModel nav)
        => new(Loc.T("页面"), nav.Title, nav.Description, () =>
        {
            Navigate(nav);
            return Task.CompletedTask;
        });

    private PaletteItemViewModel RecentItem(RecentKeyEntry entry)
        => new(Loc.T("最近"), entry.Key, $"{entry.ConnectionName} · DB{entry.Database} · {entry.LastAccessed.LocalDateTime:MM-dd HH:mm}",
            async () => await OpenRecentKeyAsync(entry));

    // ── 设置与通知 ────────────────────────────────────────

    private void ApplySettings(AppSettings settings)
    {
        AppServices.Settings = settings;
        if (!settings.KeepIdleConnections) _ = CloseIdleAsync();
        Browser.Configure(IsConnected, ActiveConnection?.Name ?? string.Empty, DatabaseIndex,
            IsReadOnlyConnection, settings.KeySeparator, settings.UseDirectoryView, settings.ShowKeySize,
            ActiveConnection?.AutoLoadKeys ?? true, ActiveConnection?.Id ?? Guid.Empty);
        Monitor.UpdateInterval(settings.MonitorIntervalSeconds);
        Monitor.IsAutoRefresh = settings.AutoRefreshMonitoring && IsConnected;
        FontScaleChangeRequested?.Invoke(this, settings.FontScale);
        OnPropertyChanged(nameof(SidebarWidth));
    }

    private void ForwardConfirmation(ConfirmationRequest request)
    {
        if (ConfirmationRequested is null)
        {
            request.Complete(false);
            return;
        }

        ConfirmationRequested.Invoke(this, request);
    }

    private Task<bool> ConfirmAsync(ConfirmationRequest request)
    {
        if (ConfirmationRequested is null) return Task.FromResult(false);
        ConfirmationRequested.Invoke(this, request);
        return request.WaitAsync();
    }

    private async Task<bool> ConfirmDiscardDirtyAsync()
    {
        if (_writingKey || Detail.IsSaving || Detail.IsSavingElement) return false;
        return await Detail.ConfirmLeaveAsync();
    }

    public async Task<bool> ConfirmCloseAsync()
    {
        if (_closingConfirmed) return true;
        _closingConfirmed = await ConfirmDiscardDirtyAsync();
        return _closingConfirmed;
    }

    private void ShowToast(NotificationMessage message)
        => ShowToast(message.Message, message.IsError);

    private void ShowToast(string message, bool isError = false)
    {
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        var cts = new CancellationTokenSource();
        _toastCts = cts;

        ToastMessage = message;
        IsToastError = isError;
        IsToastVisible = true;

        _ = HideToastLaterAsync(cts, isError ? TimeSpan.FromSeconds(6) : TimeSpan.FromSeconds(4));
    }

    private async Task HideToastLaterAsync(CancellationTokenSource cts, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, cts.Token);
            if (!cts.IsCancellationRequested)
                IsToastVisible = false;
        }
        catch (OperationCanceledException)
        {
            // 新的提示替代旧提示
        }
    }

    private static string DescribeFailure(CommandResult result) => result.ErrorCode switch
    {
        "readonly_mode" => Loc.T("当前连接为只读模式"),
        "confirmation_required" or "production_confirmation_required" => Loc.T("操作被安全策略阻止（需要确认）"),
        "target_exists" => Loc.T("目标已存在"),
        "key_not_found" => Loc.T("Key 不存在或已过期"),
        "not_connected" => Loc.T("尚未连接 Redis"),
        "outcome_unknown" => Loc.T("写入结果未知，请刷新确认后重试"),
        _ => result.ErrorMessage ?? (result.ErrorCode ?? Loc.T("未知错误")),
    };

    public async ValueTask DisposeAsync()
    {
        StopHeartbeat();
        StopIdleMaintenance();
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        Monitor.Deactivate();
        await Diff.DisposeAsync();

        if (AppServices.Redis is not null)
        {
            try { await AppServices.Redis.DisposeAsync(); } catch { }
        }
    }
}
