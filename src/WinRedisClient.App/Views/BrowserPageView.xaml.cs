using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinRedisClient.Presentation.ViewModels;
using WinRedisClient.Presentation;
using WinRedisClient.Core.Localization;

namespace WinRedisClient.App.Views;

/// <summary>数据浏览页。树形视图选中叶子节点时同步到 Browser.SelectedKey，并跟随 SelectedKey 回选树节点。</summary>
public partial class BrowserPageView : UserControl
{
    private KeyBrowserViewModel? _browser;

    public BrowserPageView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => AttachBrowser((e.NewValue as BrowserPageViewModel)?.Browser);
        Loaded += (_, _) => AttachBrowser((DataContext as BrowserPageViewModel)?.Browser);
        Unloaded += (_, _) => AttachBrowser(null);
        KeyTree.IsVisibleChanged += (_, _) => QueueSelection();
    }

    private void AttachBrowser(KeyBrowserViewModel? browser)
    {
        if (_browser == browser) return;
        if (_browser is not null)
        {
            _browser.SearchFocusRequested -= OnSearchFocus;
            _browser.PropertyChanged -= OnBrowserPropertyChanged;
            _browser.VisibleKeys.CollectionChanged -= OnItemsChanged;
            _browser.TreeRoots.CollectionChanged -= OnItemsChanged;
        }

        _browser = browser;
        if (_browser is not null)
        {
            _browser.SearchFocusRequested += OnSearchFocus;
            _browser.PropertyChanged += OnBrowserPropertyChanged;
            _browser.VisibleKeys.CollectionChanged += OnItemsChanged;
            _browser.TreeRoots.CollectionChanged += OnItemsChanged;
        }
    }

    private bool _collapsed = AppServices.Settings.KeyPaneCollapsed;
    private double _preferredWidth = AppServices.Settings.KeyPaneWidth;
    private bool _filtersExpanded;

    private void OnPanelsChanged(object sender, SizeChangedEventArgs e)
    {
        Endpoint.Visibility = Panels.ActualWidth < 1000 ? Visibility.Collapsed : Visibility.Visible;
        ApplyPane();
    }

    private void ApplyPane()
    {
        KeyColumn.MinWidth = _collapsed ? 0 : 300;
        KeyColumn.Width = new GridLength(_collapsed ? 0 : Math.Clamp(_preferredWidth, 300, Math.Max(300, Panels.ActualWidth - 430)));
        KeyPane.Visibility = Divider.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        RestoreButton.Visibility = _collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnKeyPaneChanged(object sender, SizeChangedEventArgs e) => ApplyFiltersLayout();

    private void ApplyFiltersLayout()
    {
        var narrow = KeyPane.ActualWidth < 430;
        FilterButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        FilterOptions.Visibility = !narrow || _filtersExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnToggleFilters(object sender, RoutedEventArgs e)
    {
        _filtersExpanded = !_filtersExpanded;
        ApplyFiltersLayout();
    }

    private void OnTogglePane(object sender, RoutedEventArgs e)
    {
        _collapsed = !_collapsed;
        ApplyPane();
        SaveLayout();
    }

    private void RestorePane()
    {
        if (!_collapsed) return;
        _collapsed = false;
        ApplyPane();
        SaveLayout();
    }

    private void OnResizeComplete(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_collapsed || e.Canceled) return;
        _preferredWidth = KeyColumn.ActualWidth;
        SaveLayout();
    }

    private void OnDensityChanged(object sender, RoutedEventArgs e) => SaveLayout();

    private async void SaveLayout()
    {
        if (_browser is null || AppServices.SettingsStore is not { } store) return;
        var updated = AppServices.Settings with
        {
            KeyPaneWidth = _preferredWidth,
            KeyPaneCollapsed = _collapsed,
            CompactLayout = _browser.CompactLayout
        };
        AppServices.Settings = updated;
        try { await store.SaveAsync(updated); }
        catch { _browser?.Notify(Loc.T("布局保存失败"), true); }
    }

    private (int Context, double Offset, KeyItemViewModel? First)? _returnPosition;
    private bool _selectionQueued;
    private void OnItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // 续载时不要滚回上次选中的 Key。
        if (!_loadingOnScroll) QueueSelection();
    }

    private void QueueSelection()
    {
        if (_selectionQueued) return;
        _selectionQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _selectionQueued = false;
            RestoreTreeSelection();
            if (_browser is { IsExactMode: false } && _returnPosition is { } position)
            {
                _returnPosition = null;
                if (position.Context != _browser.ContextVersion) return;
                var index = position.First is null ? -1 : _browser.VisibleKeys.IndexOf(position.First);
                var control = KeyList.IsVisible ? (ItemsControl)KeyList : KeyTree;
                FindScrollViewer(control)?.ScrollToVerticalOffset(index >= 0 ? index : position.Offset);
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnBrowserPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KeyBrowserViewModel.SelectedKey)) QueueSelection();
        if (e.PropertyName != nameof(KeyBrowserViewModel.SearchMode) || _browser is null) return;
        if (_browser.IsExactMode)
        {
            var control = KeyList.IsVisible ? (ItemsControl)KeyList : KeyTree;
            var offset = FindScrollViewer(control)?.VerticalOffset ?? 0;
            _returnPosition = (_browser.ContextVersion, offset,
                KeyList.IsVisible ? _browser.VisibleKeys.ElementAtOrDefault((int)offset) : null);
        }
        else QueueSelection();
    }

    private void OnSearchFocus(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        RestorePane();
        SearchBoxInput.Focus();
        SearchBoxInput.SelectAll();
    }

    private bool _wheelQueued;
    private bool _loadingOnScroll;

    private void OnKeysMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta >= 0 || _wheelQueued || _browser is not { HasMore: true, IsScanning: false } browser) return;
        var context = browser.ContextVersion;
        _wheelQueued = true;
        // 在滚轮事件完成布局后判断。目录折叠或首批不足一屏时也能继续加载。
        Dispatcher.BeginInvoke(() =>
        {
            _wheelQueued = false;
            if (_browser == browser && context == browser.ContextVersion) TryLoadAtBottom();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnKeysScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 拖动滚动条时支持续载，排除列表刷新和代码回选造成的滚动。
        if (e.VerticalChange > 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0 &&
            Mouse.LeftButton == MouseButtonState.Pressed)
            TryLoadAtBottom();
    }

    private async void TryLoadAtBottom()
    {
        if (_loadingOnScroll || !IsVisible || _browser is not { HasMore: true, IsScanning: false } browser) return;
        var control = KeyList.IsVisible ? (ItemsControl)KeyList : KeyTree;
        if (!control.IsVisible || FindScrollViewer(control) is not { } viewer ||
            viewer.ScrollableHeight - viewer.VerticalOffset > Math.Max(1, viewer.ViewportHeight * 0.2)) return;

        _loadingOnScroll = true;
        try { await browser.LoadNextOnScrollAsync(); }
        finally { _loadingOnScroll = false; }
    }

    private void OnItemKeyDown(object sender, KeyEventArgs e)
    {
        if (_browser is null || e.OriginalSource is not FrameworkElement element) return;
        var target = element.DataContext;
        var item = target as KeyItemViewModel ?? (target as KeyTreeNodeViewModel)?.Key;
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.D && modifiers == ModifierKeys.Control && target is KeyItemViewModel or KeyTreeNodeViewModel)
            _browser.ToggleFavoriteCommand.Execute(target);
        else if (item is null) return;
        else if (modifiers == ModifierKeys.Control && e.Key == Key.C)
            _browser.CopyKeyCommand.Execute(item);
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
            _browser.CopyValueCommand.Execute(item);
        else if (modifiers == ModifierKeys.None && !_browser.IsReadOnly && !e.IsRepeat && e.Key == Key.F2)
            _browser.RenameKeyCommand.Execute(item);
        else if (modifiers == ModifierKeys.None && !_browser.IsReadOnly && !e.IsRepeat && e.Key == Key.Delete)
            _browser.DeleteKeyCommand.Execute(item);
        else return;
        e.Handled = true;
    }

    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_browser is not null && KeyList.IsVisible && KeyList.SelectedItem is KeyItemViewModel item)
            _browser.SelectedKey = item;
    }

    private void OnTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is KeyTreeNodeViewModel { Key: not null } node &&
            DataContext is BrowserPageViewModel page)
        {
            page.Browser.SelectedKey = node.Key;
        }
    }

    /// <summary>展开数据库下拉时刷新各 DB 的 Key 数量；数量仅作展示，失败不打断切换。</summary>
    private async void OnDatabaseDropDownOpened(object? sender, EventArgs e)
    {
        if (Window.GetWindow(this)?.DataContext is MainWindowViewModel viewModel)
            await viewModel.RefreshDatabaseKeyCountsAsync();
    }

    private async void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (_browser is null) return;
        if (e.Key == Key.Escape && !_browser.IsExactMode)
        {
            _browser.ClearSearch();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter || e.IsRepeat) return;
        e.Handled = true;
        if (_browser.IsExactMode || Keyboard.Modifiers == ModifierKeys.Control)
            await _browser.OpenKeyAsync(_browser.SearchText);
        else if (_browser.IsLocalSearchMode)
        {
            _browser.ApplyLocalSearchNow();
            if (_browser.OfferDatabaseSearch && _browser.SearchCurrentDatabaseCommand.CanExecute(null))
                await _browser.SearchCurrentDatabaseCommand.ExecuteAsync(null);
        }
        else if (_browser.RefreshCommand.CanExecute(null))
            await _browser.RefreshCommand.ExecuteAsync(null);
    }

    /// <summary>当代码把 SelectedKey 取消/还原时（例如未保存草稿拦截），同步恢复树上的高亮。</summary>
    private void RestoreTreeSelection()
    {
        if (_browser?.SelectedKey is not { } key || !IsVisible) return;
        if (KeyList.IsVisible)
        {
            KeyList.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, key);
            KeyList.ScrollIntoView(key);
            return;
        }
        if (!KeyTree.IsVisible) return;
        ItemsControl parent = KeyTree;
        while (true)
        {
            var node = parent.Items.OfType<KeyTreeNodeViewModel>().FirstOrDefault(n =>
                ReferenceEquals(n.Key, key) ||
                (n.IsFolder && (key.Name == n.FullPath ||
                    key.Name.StartsWith(n.FullPath + _browser.KeySeparator, StringComparison.Ordinal))));
            if (node is null) return;
            if (parent.ItemContainerGenerator.ContainerFromItem(node) is not TreeViewItem container)
            {
                parent.UpdateLayout();
                FindPanel(parent)?.BringIndexIntoViewPublic(parent.Items.IndexOf(node));
                parent.UpdateLayout();
                if (parent.ItemContainerGenerator.ContainerFromItem(node) is not TreeViewItem realized) return;
                container = realized;
            }
            if (node.Key is not null)
            {
                if (!container.IsSelected)
                {
                    container.IsSelected = true;
                    container.BringIntoView();
                }
                return;
            }
            container.IsExpanded = true;
            parent = container;
        }
    }

    private static ScrollViewer? FindScrollViewer(ItemsControl control)
    {
        control.ApplyTemplate();
        return VisualTreeHelper.GetChildrenCount(control) > 0
            ? VisualTreeHelper.GetChild(control, 0) as ScrollViewer : null;
    }

    private static VirtualizingPanel? FindPanel(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is VirtualizingPanel panel) return panel;
            if (FindPanel(child) is { } nested) return nested;
        }
        return null;
    }
}
