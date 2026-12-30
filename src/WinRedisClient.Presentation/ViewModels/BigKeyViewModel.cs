using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinRedisClient.Core.Abstractions;
using WinRedisClient.Core.Models;
using WinRedisClient.Core.Services;
using WinRedisClient.Presentation.Support;

using WinRedisClient.Core.Localization;
namespace WinRedisClient.Presentation.ViewModels;

public sealed record BigKeyRowViewModel(
    string Key,
    string Type,
    long? SizeBytes,
    long? ElementCount,
    bool IsLarge)
{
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

    public string SizeText => TtlFormatter.FormatBytes(SizeBytes);
    public string CountText => ElementCount?.ToString("N0") ?? "—";
    public string BadgeText => IsLarge ? Loc.T("大 Key") : string.Empty;
}

/// <summary>BigKey 右侧预览中的一条集合元素。</summary>
public sealed record BigKeyPreviewRow(string Text);

/// <summary>
/// BigKey 分析：SCAN 增量扫描 + MEMORY USAGE / 元素数量采样，按内存排序。
/// 从不使用 KEYS *；扫描数量有上限并可随时取消。
/// </summary>
public partial class BigKeyViewModel : ObservableObject
{
    private readonly List<BigKeyRowViewModel> _all = [];
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _previewCts;

    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private string _statusText = Loc.T("尚未分析");
    [ObservableProperty] private string _progressText = string.Empty;
    [ObservableProperty] private long _scannedCount;
    [ObservableProperty] private int _candidateCount;
    [ObservableProperty] private string _scanLimitText = "100";
    [ObservableProperty] private string _minSizeMbText = "0";
    [ObservableProperty] private string _typeFilter = Loc.T("全部");
    [ObservableProperty] private BigKeyRowViewModel? _selectedRow;
    [ObservableProperty] private string _errorText = string.Empty;
    [ObservableProperty] private bool _hitScanLimit;
    [ObservableProperty] private string _lastRunText = "—";

    [ObservableProperty] private bool _isPreviewLoading;
    [ObservableProperty] private string _previewKey = string.Empty;
    [ObservableProperty] private string _previewType = "—";
    [ObservableProperty] private string _previewTtl = "—";
    [ObservableProperty] private string _previewSize = "—";
    [ObservableProperty] private string _previewCount = "—";
    [ObservableProperty] private string _previewContent = string.Empty;
    [ObservableProperty] private string _previewNote = string.Empty;
    [ObservableProperty] private string _previewError = string.Empty;
    [ObservableProperty] private bool _isPreviewString;
    [ObservableProperty] private bool _previewIsBinary;

    public ObservableCollection<BigKeyPreviewRow> PreviewItems { get; } = [];
    public bool HasPreview => SelectedRow is not null;
    public bool HasPreviewItems => PreviewItems.Count > 0;
    public bool ShowPreviewItems => !IsPreviewString && HasPreviewItems;

    public ObservableCollection<BigKeyRowViewModel> Rows { get; } = [];
    public IReadOnlyList<string> TypeFilters { get; } = [Loc.T("全部"), "string", "hash", "list", "set", "zset", "stream"];

    public event EventHandler<NotificationMessage>? NotificationRequested;
    public event EventHandler<ConfirmationRequest>? ConfirmationRequested;
    public event EventHandler<ExportRequest>? ExportRequested;
    public event EventHandler<string>? OpenKeyRequested;

    public bool HasResults => Rows.Count > 0;
    public bool CanAnalyze => IsConnected && !IsAnalyzing;

    public void Activate()
    {
        IsConnected = AppServices.Redis?.IsConnected ?? false;
        if (!IsConnected)
        {
            StatusText = Loc.T("未连接 Redis");
            Rows.Clear();
            _all.Clear();
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(CanAnalyze));
        }
        else if (_all.Count == 0)
        {
            StatusText = Loc.T("点击“开始分析”扫描当前 DB");
        }
    }

    [RelayCommand]
    private async Task Analyze()
    {
        if (IsAnalyzing) return;

        var redis = AppServices.Redis;
        if (redis is not { IsConnected: true })
        {
            StatusText = Loc.T("未连接 Redis");
            return;
        }

        if (!int.TryParse(ScanLimitText, out var limit) || limit is < 1 or > 1000)
        {
            ErrorText = Loc.T("单次分析上限请输入 1 到 1000。");
            return;
        }
        var version = redis.SessionVersion;
        var profile = redis.CurrentProfile;
        var restricted = CommandGuard.Protected(profile);
        var request = new ConfirmationRequest
        {
            Title = Loc.T("开始 BigKey 限量采样？"),
            IsReadOperation = true,
            Message = $"{profile?.Name} · {profile?.Environment} · DB{redis.Database}\n" +
                Loc.F("最多分析 {0} 个 Key，每批最多 5 个，限时 60 秒。采样会增加服务器负载，可能使业务请求变慢。取消只会停止后续批次。", limit),
            ConfirmText = Loc.T("开始限量采样"),
        };
        if (ConfirmationRequested is null) return;
        ConfirmationRequested.Invoke(this, request);
        if (!await request.WaitAsync() || !ReferenceEquals(redis, AppServices.Redis) || !redis.IsConnected ||
            redis.SessionVersion != version || !int.TryParse(ScanLimitText, out var current) || current != limit) return;
        var budget = ScanBudget.For(redis);
        using var lease = budget.TryBegin();
        if (lease is null)
        {
            StatusText = Loc.T("当前连接正在扫描，请先停止原任务。");
            return;
        }
        var cts = new CancellationTokenSource();
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = cts;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, deadline.Token);
        var token = run.Token;

        IsAnalyzing = true;
        IsConnected = true;
        ErrorText = string.Empty;
        _all.Clear();
        Rows.Clear();
        SelectedRow = null;
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(CanAnalyze));
        CandidateCount = 0;
        ScannedCount = 0;
        HitScanLimit = false;
        StatusText = Loc.T("正在扫描…");
        ProgressText = "SCAN cursor=0";

        try
        {
            long cursor = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var returned = 0;
            var complete = false;
            for (int pages = 0; pages < 100 && seen.Count < limit; pages++)
            {
                await budget.PaceAsync(1, restricted, token);
                if (redis.SessionVersion != version) return;
                var page = await redis.ScanPageAsync("*", Math.Min(100, limit - seen.Count), cursor, token);
                token.ThrowIfCancellationRequested();
                if (redis.SessionVersion != version) return;
                returned += page.Keys.Count;
                var names = page.Keys.Select(k => k.DisplayKey).Distinct(StringComparer.Ordinal)
                    .Where(k => !seen.Contains(k)).Take(limit - seen.Count + 1).ToArray();
                var overflow = seen.Count + names.Length > limit;
                foreach (var keys in names.Take(limit - seen.Count).Chunk(5))
                {
                    await budget.PaceAsync(keys.Length * 4, restricted, token);
                    if (redis.SessionVersion != version) return;
                    var metadata = await redis.GetMetadataBatchAsync(keys, true, token);
                    token.ThrowIfCancellationRequested();
                    if (redis.SessionVersion != version) return;
                    seen.UnionWith(keys);
                    foreach (var meta in metadata)
                    {
                        if (meta.Type is "none" or "unknown") continue;
                        var large = meta.SizeBytes >= 1024 * 1024 || meta.ElementCount >= 10_000;
                        _all.Add(new BigKeyRowViewModel(meta.Key, meta.Type, meta.SizeBytes, meta.ElementCount, large));
                    }
                    ScannedCount = seen.Count;
                    ProgressText = Loc.F("返回 {0:N0} · 已分析 {1:N0} / {2:N0}", returned, seen.Count, limit);
                }
                cursor = page.NextCursor;
                if (page.IsComplete) { complete = !overflow; break; }
            }
            HitScanLimit = !complete;
            RebuildResults();
            LastRunText = DateTime.Now.ToString("HH:mm:ss");
            StatusText = complete ? Loc.F("扫描完成，共 {0:N0} 个 Key", seen.Count)
                : Loc.F("扫描达到上限 {0:N0}，以下为已采样结果", seen.Count);
            ProgressText = Loc.F("返回 {0:N0} · 已分析 {1:N0} / {2:N0}", returned, seen.Count, limit);
        }
        catch (OperationCanceledException)
        {
            if (redis.SessionVersion != version || !ReferenceEquals(_scanCts, cts)) return;
            HitScanLimit = true;
            RebuildResults();
            StatusText = deadline.IsCancellationRequested ? Loc.T("采样已超时，仅显示部分结果。") : Loc.T("分析已取消");
        }
        catch (Exception ex)
        {
            if (redis.SessionVersion != version || !ReferenceEquals(_scanCts, cts)) return;
            ErrorText = Loc.T("分析失败：") + UiText.Redact(ex.Message, redis.CurrentProfile?.Password);
            StatusText = Loc.T("分析失败");
            NotificationRequested?.Invoke(this, new NotificationMessage(ErrorText, true));
        }
        finally
        {
            IsAnalyzing = false;
            OnPropertyChanged(nameof(CanAnalyze));
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _scanCts?.Cancel();
        StatusText = Loc.T("正在取消…");
    }

    [RelayCommand]
    private void Refresh()
    {
        if (IsAnalyzing) return;
        RebuildResults();
        StatusText = Loc.T("仅刷新本地结果，重新采样请点开始分析。");
    }

    [RelayCommand]
    private void OpenKey(BigKeyRowViewModel? row)
    {
        if (row is not null)
            OpenKeyRequested?.Invoke(this, row.Key);
    }

    [RelayCommand]
    private void Export()
    {
        if (Rows.Count == 0) return;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        ExportRequested?.Invoke(this, new ExportRequest($"winredis-bigkeys-{stamp}.csv", BuildCsv()));
    }

    private string BuildCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("key,type,memory_bytes,element_count,is_large");
        foreach (var row in Rows)
        {
            sb.Append(EscapeCsv(row.Key)).Append(',')
                .Append(row.Type).Append(',')
                .Append(row.SizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(row.ElementCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(row.IsLarge ? "true" : "false")
                .AppendLine();
        }
        return sb.ToString();
    }

    private static string EscapeCsv(string value)
        => value.ContainsAny([',', '"', '\n', '\r'])
            ? '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"'
            : value;

    partial void OnSelectedRowChanged(BigKeyRowViewModel? value)
        => _ = LoadPreviewAsync(value);

    private async Task LoadPreviewAsync(BigKeyRowViewModel? row)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        PreviewItems.Clear();
        PreviewContent = string.Empty;
        PreviewNote = string.Empty;
        PreviewError = string.Empty;
        PreviewIsBinary = false;
        IsPreviewString = row?.Type == "string";
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(HasPreviewItems));
        OnPropertyChanged(nameof(ShowPreviewItems));

        if (row is null)
        {
            PreviewKey = string.Empty;
            PreviewType = "—";
            PreviewTtl = "—";
            PreviewSize = "—";
            PreviewCount = "—";
            IsPreviewLoading = false;
            return;
        }

        PreviewKey = row.Key;
        PreviewType = row.TypeDisplay;
        PreviewSize = row.SizeText;
        PreviewCount = row.CountText;

        var redis = AppServices.Redis;
        if (redis is not { IsConnected: true })
        {
            PreviewError = Loc.T("未连接 Redis");
            return;
        }

        IsPreviewLoading = true;
        try
        {
            var meta = await redis.GetMetadataAsync(row.Key, includeSize: true, cts.Token);
            if (cts.IsCancellationRequested) return;

            if (meta is null || meta.Type is "none" or "unknown")
            {
                PreviewError = Loc.T("Key 不存在或已过期");
                return;
            }

            PreviewTtl = TtlFormatter.Format(meta.TimeToLive);
            PreviewSize = TtlFormatter.FormatBytes(meta.SizeBytes);
            PreviewCount = meta.ElementCount?.ToString("N0") ?? row.CountText;

            if (row.Type == "string")
            {
                var preview = await redis.GetStringBytesAsync(row.Key, 64 * 1024, cts.Token);
                if (cts.IsCancellationRequested) return;

                if (preview is null)
                {
                    PreviewError = Loc.T("Key 不存在或已过期");
                    return;
                }

                if (UiText.TryDecodeText(preview.Data, out var text))
                {
                    PreviewContent = text;
                    if (preview.IsTruncated)
                        PreviewNote = Loc.F("仅预览前 {0} / 共 {1}", TtlFormatter.FormatBytes(preview.Data.LongLength), TtlFormatter.FormatBytes(preview.TotalLength));
                }
                else
                {
                    PreviewIsBinary = true;
                    PreviewContent = Loc.T("二进制内容，建议在数据浏览中打开");
                }
            }
            else
            {
                if (row.IsLarge || meta.SizeBytes is null or > 1048576 || meta.ElementCount > 10000)
                {
                    PreviewNote = Loc.T("仅显示元数据，请打开 Key 后确认限量读取。");
                    return;
                }
                var page = await redis.GetCollectionPageAsync(row.Key, row.Type, null, 50, false, cts.Token);
                if (cts.IsCancellationRequested) return;

                if (!string.IsNullOrEmpty(page.Error))
                {
                    PreviewError = page.Error;
                    return;
                }

                foreach (var item in page.Items)
                    PreviewItems.Add(new BigKeyPreviewRow(FormatPreviewRow(row.Type, item)));

                PreviewNote = page.IsComplete
                    ? Loc.F("已显示 {0:N0} 项", PreviewItems.Count)
                    : Loc.F("前 {0:N0} / 共 {1:N0} 项", PreviewItems.Count, page.TotalCount);
            }
        }
        catch (OperationCanceledException)
        {
            // 选择已变化
        }
        catch (Exception ex)
        {
            PreviewError = Loc.T("预览失败：") + UiText.Redact(ex.Message, redis.CurrentProfile?.Password);
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
                IsPreviewLoading = false;
            OnPropertyChanged(nameof(HasPreviewItems));
            OnPropertyChanged(nameof(ShowPreviewItems));
        }
    }

    private static string FormatPreviewRow(string type, ElementData item) => type switch
    {
        "hash" => $"{item.Field}  =  {item.Value}",
        "list" => $"[{item.Field}]  {item.Value}",
        "set" => item.Field,
        "zset" => $"{item.Field}    score={item.Score}",
        "stream" => $"{item.Field}  {item.Value}",
        _ => $"{item.Field}  {item.Value}",
    };

    /// <summary>切换数据库后清空上一次分析结果。</summary>
    public void ResetResults()
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
        _previewCts?.Cancel();
        SelectedRow = null;
        _all.Clear();
        Rows.Clear();
        ScannedCount = 0;
        CandidateCount = 0;
        HitScanLimit = false;
        ProgressText = string.Empty;
        StatusText = IsConnected ? Loc.T("点击“开始分析”扫描当前 DB") : Loc.T("未连接 Redis");
        OnPropertyChanged(nameof(HasResults));
    }

    private void RebuildResults()
    {
        var minBytes = ParseMinSizeMb() * 1024 * 1024;

        var filtered = _all.Where(r =>
                (TypeFilter == Loc.T("全部") || string.Equals(r.Type, TypeFilter, StringComparison.OrdinalIgnoreCase)) &&
                (r.SizeBytes ?? 0) >= minBytes)
            .OrderByDescending(r => r.SizeBytes ?? 0)
            .ThenByDescending(r => r.ElementCount ?? 0)
            .Take(200)
            .ToList();

        Rows.Clear();
        foreach (var row in filtered) Rows.Add(row);
        CandidateCount = _all.Count;
        OnPropertyChanged(nameof(HasResults));
    }

    private double ParseMinSizeMb()
        => double.TryParse(MinSizeMbText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 0;

    partial void OnTypeFilterChanged(string value) => RebuildResults();
    partial void OnMinSizeMbTextChanged(string value) => RebuildResults();
    partial void OnIsPreviewStringChanged(bool value) => OnPropertyChanged(nameof(ShowPreviewItems));
    partial void OnIsAnalyzingChanged(bool value) => OnPropertyChanged(nameof(CanAnalyze));
    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(CanAnalyze));
}
