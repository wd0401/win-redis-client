using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinRedisClient.Core.Localization;
using WinRedisClient.Core.Models;

namespace WinRedisClient.Presentation.ViewModels;

public sealed record FavoriteRow(FavoriteLocation Location, string Context);

public partial class MainWindowViewModel
{
    [ObservableProperty] private int _historyTab = 1; // 0 recent, 1 favorites, 2 commands

    public IEnumerable<FavoriteRow> Favorites => AppServices.Settings.Favorites.Select(location =>
    {
        var connection = Connections.Connections.FirstOrDefault(c => c.Id == location.ConnectionId);
        var kind = location.IsPrefix ? Loc.T("前缀") : "Key";
        return new FavoriteRow(location,
            $"{connection?.Name ?? Loc.T("连接已删除")} · DB{location.Database} · {kind}");
    });

    [RelayCommand]
    private void ShowFavorites()
    {
        HistoryTab = 1;
        NavigateToPage(History);
    }

    [RelayCommand]
    private void ShowRecent()
    {
        NavigateToPage(History);
        HistoryTab = 0;
    }

    [RelayCommand]
    private async Task OpenFavorite(FavoriteRow row)
    {
        var location = row.Location;
        if (!IsConnected || ActiveConnection?.Id != location.ConnectionId)
        {
            ShowToast(Loc.F("请先连接对应实例：{0}", row.Context), true);
            return;
        }

        NavigateToPage(BrowserPage);
        if (Browser.Database != location.Database)
        {
            RevertDatabaseIndex(location.Database);
            await SwitchDatabaseAsync(location.Database, browse: location.IsPrefix);
            if (!IsConnected || ActiveConnection?.Id != location.ConnectionId ||
                Browser.Database != location.Database) return;
        }

        if (location.IsPrefix) Browser.FilterPrefix(location.Name);
        else await Browser.OpenKeyAsync(location.Name);
    }

    [RelayCommand]
    private Task RemoveFavorite(FavoriteRow row) =>
        SaveFavoritesAsync(AppServices.Settings.Favorites.Where(f => f != row.Location).ToArray());

    [RelayCommand]
    private async Task ClearFavorites()
    {
        if (AppServices.Settings.Favorites.Length == 0) return;
        if (await ConfirmAsync(new ConfirmationRequest
        {
            Title = Loc.T("清空收藏"),
            Message = Loc.T("仅移除本机收藏，不会删除 Redis 数据。"),
            ConfirmText = Loc.T("清空收藏"),
        })) await SaveFavoritesAsync([]);
    }

    private async Task ToggleFavoriteAsync(FavoriteLocation location)
    {
        var favorites = AppServices.Settings.Favorites;
        var remove = favorites.Contains(location);
        if (await SaveFavoritesAsync(remove ? favorites.Where(f => f != location).ToArray() : [location, .. favorites]))
            ShowToast(remove ? Loc.T("已移除收藏") : Loc.T("已添加收藏"));
    }

    private async Task<bool> SaveFavoritesAsync(FavoriteLocation[] favorites)
    {
        var store = AppServices.SettingsStore;
        if (store is null) return false;
        var previous = AppServices.Settings;
        var updated = previous with { Favorites = favorites };
        AppServices.Settings = updated;
        try
        {
            await store.SaveAsync(updated);
            OnPropertyChanged(nameof(Favorites));
            if (IsPaletteOpen) RebuildPalette();
            return true;
        }
        catch
        {
            if (ReferenceEquals(AppServices.Settings, updated)) AppServices.Settings = previous;
            ShowToast(Loc.T("保存收藏失败"), true);
            return false;
        }
    }
}
