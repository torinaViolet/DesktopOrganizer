using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

public partial class MainWindow
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.4) };
    private string? _pendingNotice;
    private Guid _lastWorkspace;
    private Point _resultPress;
    private bool _singleResultPress;
    private readonly HashSet<string> _selection = [];
    private bool Searching => !string.IsNullOrWhiteSpace(SearchBox.Text);
    internal bool FlatView => Searching || CategoryTabs.SelectedItem is Category
        { Scope: LauncherScope.Pinned or LauncherScope.Frequent or LauncherScope.Saved or LauncherScope.Missing or LauncherScope.SystemPlaces };
    internal bool IsSelecting { get; private set; }

    private void ShowPendingStatus()
    {
        if (string.IsNullOrWhiteSpace(_pendingNotice)) return;
        StatusText.Text = _pendingNotice;
        _pendingNotice = null;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void RenderResults(string query, string? previous)
    {
        var results = _controller.Search(query);
        _flatCards = results.Select(hit => hit.Item).ToArray();
        _selectedIndex = previous is null ? -1 : Array.FindIndex(_flatCards, item => DockController.ItemKey(item) == previous);
        if (_selectedIndex < 0 && results.Length > 0) _selectedIndex = 0;
        Results.ItemsSource = results;
        Results.SelectedIndex = _selectedIndex;
        ResultCount.Text = $"全部结果  ·  {results.Length}";
        EmptyLabel.Text = results.Length > 0 ? "" : _controller.WaitingForCatalog ? "正在读取应用…" : "没有匹配的项目，试试别名或拼音首字母";
        var reveal = results.Length > 0 && ResultPanel.Visibility != Visibility.Visible;
        ResultPanel.Visibility = results.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_selectedIndex >= 0) Results.ScrollIntoView(Results.SelectedItem);
        if (reveal && IsVisible) WindowAnimations.AnimateOpen(ResultPanel, 0.99, 5, 130);
    }

    private async void OpenResult(object sender, RoutedEventArgs e)
    {
        var single = _singleResultPress;
        _singleResultPress = false;
        if (sender is Button { DataContext: SearchHit hit })
        {
            if (single && hit.Item is AppCard { App.IsFileItem: true } file) SelectFile(file);
            else await OpenItemAsync(hit.Item);
        }
    }

    private void ResultLoaded(object sender, RoutedEventArgs e) => SetResultIcon((Image)sender);
    private void ResultChanged(object sender, DependencyPropertyChangedEventArgs e) => SetResultIcon((Image)sender);

    private async void SetResultIcon(Image image)
    {
        image.Source = null;
        if (image.DataContext is not SearchHit { Item: AppCard card } hit) return;
        var icon = await _controller.IconAsync(card);
        if (ReferenceEquals(image.DataContext, hit)) image.Source = icon;
    }

    private void ResultMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is Button { DataContext: SearchHit hit, ContextMenu: { } menu })
            PrepareItemMenu(menu, hit.Item);
    }

    private void ResultDown(object sender, MouseButtonEventArgs e)
    {
        _singleResultPress = e.ClickCount != 2;
        _resultPress = e.GetPosition(this);
    }
    private void ResultDrag(object sender, MouseEventArgs e)
    {
        if (sender is not Button { DataContext: SearchHit { Item: AppCard app } } button || Mouse.Captured != button
            || e.LeftButton != MouseButtonState.Pressed) return;
        var offset = e.GetPosition(this) - _resultPress;
        if (Math.Abs(offset.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(offset.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            e.Handled = true;
            DragItem(button, app);
        }
    }

    private void ShowSaved()
    {
        ExitSelection();
        SearchBox.Clear();
        SelectCategory(SavedCategory);
    }

    private void SpaceMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        _controller.FillWorkspaceMenu(menu);
        OpenMenu(menu, (Button)sender);
    }

    private void MoreMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        MenuItem Add(string label, string glyph, Action action)
        {
            var item = new MenuItem { Header = label, Icon = new TextBlock
                { Text = glyph, FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont"), FontSize = 16 } };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        Add(IsSelecting ? "结束多选" : "多选整理", "\uE762", () =>
        {
            if (IsSelecting) ExitSelection();
            else EnterSelection();
        }).IsEnabled = !Searching && _flatCards.Length > 0;
        Add("撤销整理    Ctrl+Z", "\uE7A7", () => { ExitSelection(); _controller.Undo(); }).IsEnabled = _controller.CanUndo;
        if (_controller.CanUndoArchive)
            Add("撤销上次归档…", "\uE7A7", () => _controller.UndoArchive());
        if (_controller.HasHiddenApps)
        {
            var restore = new MenuItem { Header = "恢复已隐藏项目" };
            _controller.FillRestoreMenu(restore);
            menu.Items.Add(restore);
        }
        menu.Items.Add(new Separator());
        Add(_controller.PinPanelOpen ? "取消固定启动台" : "固定启动台", _controller.PinPanelOpen ? "\uE77A" : "\uE718",
            _controller.TogglePinPanelOpen);
        Add("刷新应用与图标", "\uE72C", () => _ = _controller.RefreshAsync(report: true));
        OpenMenu(menu, (Button)sender);
    }

    private void ScrollTabs(object sender, MouseWheelEventArgs e)
    {
        var scroll = FindScroll((ListBox)sender);
        if (scroll is null) return;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + (e.Delta > 0 ? -120 : 120));
        e.Handled = true;
    }

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScroll(child) is { } nested) return nested;
        }
        return null;
    }

    private static IEnumerable<string> Keys(LauncherItem item) => item is AppCard app
        ? [app.App.Key] : ((FolderCard)item).Apps.Select(member => member.App.Key);

    internal bool IsChecked(LauncherItem item) => IsSelecting && Keys(item).All(_selection.Contains);

    private void EnterSelection()
    {
        IsSelecting = true;
        NavBar.Visibility = Visibility.Collapsed;
        BatchBar.Visibility = Visibility.Visible;
        FileBar.Visibility = Visibility.Collapsed;
        UpdateBatch();
    }

    private void ExitSelection()
    {
        if (!IsSelecting) return;
        IsSelecting = false;
        _selection.Clear();
        BatchBar.Visibility = Visibility.Collapsed;
        FileBar.Visibility = InDesktopView ? Visibility.Visible : Visibility.Collapsed;
        NavBar.Visibility = Searching ? Visibility.Collapsed : Visibility.Visible;
        UpdateBatch();
    }

    private void ToggleSelection(LauncherItem item)
    {
        if (!IsSelecting) EnterSelection();
        if (IsChecked(item)) _selection.ExceptWith(Keys(item));
        else _selection.UnionWith(Keys(item));
        UpdateBatch();
    }

    private void PruneSelection(LauncherItem[] cards)
    {
        _selection.IntersectWith(cards.SelectMany(Keys));
        UpdateBatch();
    }

    private void UpdateBatch()
    {
        BatchCount.Text = $"已选 {_selection.Count} 项";
        foreach (var child in BatchBar.Children.OfType<Button>().Skip(1).SkipLast(1))
            child.IsEnabled = _selection.Count > 0;
        BatchArchive.Visibility = _selection.Count > 0 && _controller.CanArchive(_selection)
            ? Visibility.Visible : Visibility.Collapsed;
        BatchRecycle.Visibility = _selection.Count > 0 && _controller.CanRecycle(_selection)
            ? Visibility.Visible : Visibility.Collapsed;
        SelectionVisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SelectAllBatch(object sender, RoutedEventArgs e)
    {
        EnterSelection();
        _selection.UnionWith(_flatCards.SelectMany(Keys));
        UpdateBatch();
    }

    private void BatchTags(object sender, RoutedEventArgs e) => BatchMenu((Button)sender, true);
    private void BatchFile(object sender, RoutedEventArgs e) => BatchMenu((Button)sender, false);
    private void BatchMenu(Button sender, bool tags)
    {
        var menu = new ContextMenu();
        _controller.FillBatchMenu(menu, _selection.ToArray(), tags, ExitSelection);
        OpenMenu(menu, sender);
    }

    private void BatchPin(object sender, RoutedEventArgs e)
    {
        if (_controller.PinMany(_selection.ToArray())) ExitSelection();
    }

    private void BatchHide(object sender, RoutedEventArgs e)
    {
        if (_controller.HideMany(_selection.ToArray())) ExitSelection();
    }

    private void EndBatch(object sender, RoutedEventArgs e) => ExitSelection();

    private async void RecycleBatch(object sender, RoutedEventArgs e)
    {
        if (await _controller.RecycleAsync(_selection.ToArray())) ExitSelection();
    }
}
