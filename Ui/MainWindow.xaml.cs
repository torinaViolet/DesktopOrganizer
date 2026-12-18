using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using Forms = System.Windows.Forms;

namespace DesktopOrganizer.Ui;

public partial class MainWindow : Window
{
    internal const string AppTransfer = "DesktopOrganizer.LauncherApp";
    private double CellWidth => _controller.VisualSettings.Density switch
    {
        GridDensity.Compact => 120, GridDensity.Spacious => 168, _ => 144
    };
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private sealed record Category(string Name, LauncherScope Scope = LauncherScope.All, Guid? TabId = null, string Glyph = "");
    private static readonly Category DesktopCategory = new("桌面", LauncherScope.Desktop, Glyph: "\uE7F4");
    private static readonly Category InboxCategory = new("待整理", LauncherScope.Inbox, Glyph: "\uE896");
    private static readonly Category AllCategory = new("全部", Glyph: "\uECA5");
    private static readonly Category PinnedCategory = new("固定栏", LauncherScope.Pinned, Glyph: "\uE718");
    private static readonly Category FrequentCategory = new("常用", LauncherScope.Frequent, Glyph: "\uE734");
    private static readonly Category SavedCategory = new("收藏", LauncherScope.Saved, Glyph: "\uE8B7");
    private static readonly Category SystemCategory = new("系统", LauncherScope.SystemPlaces, Glyph: "\uE770");
    private static readonly Category MissingCategory = new("失效", LauncherScope.Missing, Glyph: "\uE7BA");

    private readonly DockController _controller;
    private int _columns = 6;
    private bool _searchExpanded;
    private bool _initialSearchFocus;
    private DispatcherOperation? _pendingSearch;
    private string? _draggedKey;
    private bool _suppressOpen;
    private ContextMenu? _menu;
    private FolderWindow? _folder;
    private LauncherItem[] _flatCards = [];
    private int _selectedIndex = -1;
    private long _justShownUntil;
    private bool _isHiding;
    private (string Key, TilePop Kind, long Until)? _pendingPop;

    internal static string? ActiveDragAppKey { get; private set; }
    internal event EventHandler? SelectionVisualChanged;

    internal bool AllowClose { get; set; }
    internal int DialogDepth { get; set; }
    internal DockController Controller => _controller;
    internal Window? DialogOwner => _folder is { IsVisible: true, IsActive: true } ? _folder : IsVisible ? this : null;
    internal string? SelectedKey => _selectedIndex >= 0 && _selectedIndex < _flatCards.Length
        ? DockController.ItemKey(_flatCards[_selectedIndex]) : null;

    internal MainWindow(DockController controller)
    {
        _controller = controller;
        _pendingNotice = controller.Status;
        InitializeComponent();
        TextCompositionManager.AddPreviewTextInputStartHandler(SearchBox, (_, _) => SetSearchExpanded(true));
        _controller.Changed += CatalogChanged;
        _controller.StatusChanged += StatusChanged;
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
            {
                _toastTimer.Stop();
                Toast.Visibility = Visibility.Collapsed;
                CloseOpenFolder();
            }
        };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        Render();
    }

    private void WindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ChangingMode) return;
        UpdateHeader(e.NewSize.Width);
    }

    private void UpdateHeader(double width)
    {
        var narrow = width < 900;
        Grid.SetRow(SearchHost, narrow ? 1 : 0);
        Grid.SetColumn(SearchHost, narrow ? 0 : 1);
        Grid.SetColumnSpan(SearchHost, narrow ? 3 : 1);
        Grid.SetColumn(HeaderCommands, narrow ? 1 : 2);
        Grid.SetColumnSpan(HeaderCommands, narrow ? 2 : 1);
        SearchHost.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
        SetSearchWidth(false);
        CategoryTabs.MaxWidth = Math.Max(80, width - Stage.Margin.Left - Stage.Margin.Right - 84);
    }

    internal void PrepareToShow(bool showPinned)
    {
        ExitSelection();
        CloseOpenFolder();
        SearchBox.Clear();
        SetSearchExpanded(false);
        SyncTabs();
        if (showPinned) SelectCategory(PinnedCategory);
        UpdateColumns();
        RenderCards(resetScroll: showPinned);
        ShowPendingStatus();
    }

    internal void BringToFront()
    {
        var shouldAnimate = !IsVisible || _isHiding;
        _isHiding = false;
        _justShownUntil = Environment.TickCount64 + 350;
        Topmost = true;
        if (!IsVisible || _controller.Settings.PanelFullscreen)
            PlaceOnScreen(Forms.Screen.FromPoint(Forms.Cursor.Position));
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
            SetForegroundWindow(handle);
        Activate();
        if (shouldAnimate)
            WindowAnimations.AnimateOpen(RootCard, fromScale: 1.045, fromOffsetY: 0, durationMs: 280);
    }

    internal void HideAnimated()
    {
        if (!IsVisible || _isHiding)
            return;

        _isHiding = true;
        FinishModeMove();
        if (_menu is { IsOpen: true }) _menu.IsOpen = false;
        CloseOpenFolder();
        WindowAnimations.AnimateClose(RootCard, () =>
        {
            if (!_isHiding)
                return;
            _isHiding = false;
            SaveWindowPlacement();
            Hide();
        }, toScale: 1.035, toOffsetY: 0, durationMs: 150);
    }

    internal void FocusSearch() => Dispatcher.InvokeAsync(() =>
    {
        if (IsVisible && _folder?.IsActive != true)
        {
            _initialSearchFocus = true;
            try { SearchBox.Focus(); }
            finally { _initialSearchFocus = false; }
        }
    }, DispatcherPriority.Input);

    private void CatalogChanged(object? sender, EventArgs e)
    {
        if (IsVisible)
            Render();
    }

    private void StatusChanged(object? sender, EventArgs e)
    {
        _pendingNotice = _controller.Status;
        if (IsVisible) ShowPendingStatus();
    }

    private void Render()
    {
        SyncTabs();
        UpdateColumns();
        RenderCards();
        RefreshOpenFolder();
    }

    internal void RefreshOpenFolder()
    {
        if (_folder is not { } window)
            return;

        var category = CategoryTabs.SelectedItem as Category ?? DesktopCategory;
        var query = SearchBox.Text.Trim();
        if (_controller.GetFolder(window.FolderId, category.Scope, category.TabId, query, window.ShowAllMembers) is { Apps.Length: > 0 } folder)
            window.UpdateFolder(FilterFolder(folder, window.ShowAllMembers));
        else
            CloseOpenFolder();
    }

    private void SyncTabs()
    {
        SpaceLabel.Text = _controller.WorkspaceName;
        var switched = _lastWorkspace != _controller.WorkspaceId;
        _lastWorkspace = _controller.WorkspaceId;
        if (switched)
        {
            ExitSelection();
            CloseOpenFolder();
            SearchBox.Clear();
        }
        Category[] tabs = [DesktopCategory, InboxCategory, AllCategory, PinnedCategory, FrequentCategory, SavedCategory, SystemCategory,
            .. _controller.HasMissing ? new[] { MissingCategory } : Array.Empty<Category>(),
            .. _controller.Tabs.Select(tab => new Category(tab.Name is "待整理" or "固定栏" or "常用" or "失效" or "收藏" or "系统" ? $"{tab.Name}（自定义）" : tab.Name, TabId: tab.Id))];
        if (!switched && CategoryTabs.Items.Cast<Category>().SequenceEqual(tabs))
            return;

        var previous = switched ? AllCategory : CategoryTabs.SelectedItem as Category ?? DesktopCategory;
        CategoryTabs.ItemsSource = tabs;
        SelectCategory(tabs.FirstOrDefault(tab => tab.TabId == previous.TabId && tab.Scope == previous.Scope)
            ?? DesktopCategory);
    }

    private void RenderCards(bool resetScroll = false)
    {
        if (_pendingSearch is not null)
        {
            _pendingSearch.Abort();
            _pendingSearch = null;
            resetScroll = true;
        }
        var category = CategoryTabs.SelectedItem as Category ?? DesktopCategory;
        var query = SearchBox.Text.Trim();
        var previousKey = resetScroll ? null : SelectedKey;
        var searching = query.Length != 0;
        if (searching && IsSelecting) ExitSelection();
        NavBar.Visibility = searching || IsSelecting ? Visibility.Collapsed : Visibility.Visible;
        AppScroll.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        FileBar.Visibility = !searching && !IsSelecting && category.Scope is LauncherScope.Desktop or LauncherScope.Inbox
            ? Visibility.Visible : Visibility.Collapsed;
        if (searching)
        {
            RenderResults(query, previousKey);
            return;
        }
        Results.ItemsSource = null;
        ResultPanel.Visibility = Visibility.Collapsed;
        var cards = _controller.Cards(category.Scope, category.TabId, "");
        cards = FilterDesktop(cards, category.Scope);
        if (IsSelecting) PruneSelection(cards);
        _flatCards = cards;
        AppRows.SetItems(this, cards, _columns, CellWidth, resetScroll);
        if (!_controller.Settings.PanelFullscreen && SystemTheme.Animate)
            AppRows.PrepareCapacity(ColumnCount(SystemParameters.PrimaryScreenWidth - 96),
                Math.Max(0, SystemParameters.PrimaryScreenHeight - 248));

        _selectedIndex = previousKey is null ? -1 : Array.FindIndex(cards, item => DockController.ItemKey(item) == previousKey);

        TabActions.Visibility = category.TabId is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyLabel.Text = cards.Length > 0 ? "" : _controller.WaitingForCatalog ? "正在读取应用…"
            : category.TabId is not null ? "通过应用右键菜单的「标签分类」加入应用"
            : category.Scope switch
            {
                LauncherScope.Saved => "从右上角的 ＋ 收藏文件、文件夹或网页，也可以直接拖进来",
                LauncherScope.Desktop => "右键空白处，在桌面新建文件或文件夹",
                LauncherScope.Inbox => TypeFilter.SelectedIndex > 0 ? "桌面上没有这类文件" : "桌面已整理好，新文件会出现在这里",
                LauncherScope.SystemPlaces => "没有可显示的系统位置，可从「更多」恢复隐藏的项目",
                LauncherScope.Pinned => "右键应用可将它固定到底栏",
                LauncherScope.Frequent => "从启动台打开应用后，会在这里按使用次数排列",
                _ => "没有找到应用"
            };

        RevealNewFile();
        SelectionVisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetSelectedIndex(int index)
    {
        if (_flatCards.Length == 0)
        {
            _selectedIndex = -1;
            SelectionVisualChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _selectedIndex = Math.Clamp(index, 0, _flatCards.Length - 1);
        if (ResultPanel.Visibility == Visibility.Visible)
        {
            Results.SelectedIndex = _selectedIndex;
            Results.ScrollIntoView(Results.SelectedItem);
            return;
        }
        AppRows.Reveal(_selectedIndex);
        SelectionVisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AppRowsResized(object sender, SizeChangedEventArgs e)
    {
        if (UpdateColumns() && !Searching) AppRows.SetItems(this, _flatCards, _columns, CellWidth, false);
    }

    private int ColumnCount(double width) => Math.Clamp((int)((width - 14) / CellWidth), 1, 14);

    private bool UpdateColumns()
    {
        if (ChangingMode || AppScroll.ActualWidth < 1) return false;
        var columns = ColumnCount(AppScroll.ActualWidth);
        if (_columns == columns) return false;
        _columns = columns;
        return true;
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AppRows is not null && CategoryTabs.SelectedItem is Category)
        {
            _selectedIndex = -1;
            ExitSelection();
            CloseOpenFolder();
            RenderCards(resetScroll: true);
        }
    }

    private void SelectCategory(Category category)
    {
        CategoryTabs.SelectedItem = category;
        CategoryTabs.ScrollIntoView(category);
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (AppRows is null) return;
        if (SearchBox.Text.Length > 0) SetSearchExpanded(true);
        SearchHint.Visibility = SearchBox.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchAction.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _pendingSearch ??= Dispatcher.InvokeAsync(() =>
        {
            _pendingSearch = null;
            RenderCards(resetScroll: true);
        }, DispatcherPriority.Background);
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        if (SearchBox.Text.Length == 0)
            SetSearchExpanded(false);
        else
        {
            SearchBox.Clear();
            SearchBox.Focus();
        }
    }

    private void AddTab(object sender, RoutedEventArgs e)
    {
        if (_controller.AddTab() is not Guid id)
            return;

        var category = CategoryTabs.Items.Cast<Category>().First(tab => tab.TabId == id);
        SearchBox.Clear();
        SelectCategory(category);
    }

    private void ShowTabActions(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && CategoryTabs.SelectedItem is Category { TabId: Guid tabId })
        {
            var menu = new ContextMenu();
            if (_controller.FillTabMenu(menu, tabId))
                OpenMenu(menu, button);
        }
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => _controller.OpenSettings();

    internal async Task OpenItemAsync(LauncherItem item)
    {
        if (_suppressOpen)
            return;

        if ((IsSelecting || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) && _folder is null && !Searching)
        {
            ToggleSelection(item);
            return;
        }
        if (item is AppCard card)
            await _controller.LaunchAsync(card);
        else if (item is FolderCard folder)
            OpenFolder(folder.Id);
    }

    internal void OpenFolder(Guid id)
    {
        if (_folder?.FolderId == id)
        {
            _folder.Activate();
            return;
        }

        var category = CategoryTabs.SelectedItem as Category ?? DesktopCategory;
        var query = SearchBox.Text.Trim();
        if (_controller.GetFolder(id, category.Scope, category.TabId, query) is not { Apps.Length: > 0 } folder)
            return;

        CloseOpenFolder();
        var window = new FolderWindow(this, FilterFolder(folder, false));
        _folder = window;
        window.Deactivated += (_, _) => HideIfOutside();
        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_folder, window))
                return;
            _folder = null;
            SetFolderFocus(false);
        };
        SetFolderFocus(true);
        window.Show();
    }

    private void CloseOpenFolder()
    {
        var window = _folder;
        _folder = null;
        if (window is null)
            return;
        SetFolderFocus(false);
        window.Close();
    }

    /// <summary>Blurs and dims the launcher behind an open folder, the way a folder takes focus in a launchpad.</summary>
    private void SetFolderFocus(bool active)
    {
        if (!SystemTheme.Animate)
        {
            FolderScrim.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            FolderScrim.Opacity = active ? 1 : 0;
            Stage.Effect = null;
            return;
        }
        var duration = TimeSpan.FromMilliseconds(active ? 220 : 145);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (active)
        {
            FolderScrim.Visibility = Visibility.Visible;
            if (Stage.Effect is not BlurEffect)
                Stage.Effect = new BlurEffect { Radius = 0, RenderingBias = RenderingBias.Performance };
        }

        FolderScrim.BeginAnimation(OpacityProperty, new DoubleAnimation(active ? 1 : 0, duration) { EasingFunction = ease });
        if (Stage.Effect is BlurEffect blur)
        {
            var radius = new DoubleAnimation(active ? 16 : 0, duration) { EasingFunction = ease };
            if (!active)
            {
                // Drop the effect afterwards so labels render with ClearType again.
                radius.Completed += (_, _) =>
                {
                    if (_folder is not null)
                        return;
                    Stage.Effect = null;
                    FolderScrim.Visibility = Visibility.Collapsed;
                };
            }
            blur.BeginAnimation(BlurEffect.RadiusProperty, radius);
        }
    }

    internal bool PrepareItemMenu(ContextMenu menu, LauncherItem item)
    {
        menu.Items.Clear();
        if (item is AppCard app)
            _controller.FillMenu(menu, app);
        else if (item is FolderCard folder && !_controller.FillFolderMenu(menu, folder))
            return false;

        if (menu.Items.Count == 0) return false;
        TrackMenu(menu);
        return true;
    }

    internal void ShowItemMenu(Button anchor, LauncherItem item)
    {
        var menu = new ContextMenu();
        if (PrepareItemMenu(menu, item))
            OpenMenu(menu, anchor);
    }

    private void OpenMenu(ContextMenu menu, Button anchor)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        TrackMenu(menu);
        menu.IsOpen = true;
    }

    private void TrackMenu(ContextMenu menu)
    {
        MenuLifetime.Prepare(menu);
        menu.Closed -= MenuClosed;
        menu.Closed += MenuClosed;
        _menu = menu;
    }

    private void MenuClosed(object sender, RoutedEventArgs args)
    {
        if (sender != _menu) return;
        _menu.Closed -= MenuClosed;
        _menu = null;
        HideIfOutside();
    }

    /// <summary>Asks the tile that next shows <paramref name="key"/> to play an arrival animation.</summary>
    internal void QueueTilePop(string key, TilePop kind) =>
        _pendingPop = (key, kind, Environment.TickCount64 + 1500);

    internal TilePop? TakeTilePop(string key)
    {
        if (_pendingPop is not { } pending || pending.Key != key)
            return null;
        _pendingPop = null;
        return Environment.TickCount64 <= pending.Until ? pending.Kind : null;
    }

    internal void DragItem(Button source, LauncherItem item, UIElement? visualToDim = null)
    {
        if (_draggedKey is not null || IsSelecting)
            return;

        var key = DockController.ItemKey(item);
        _draggedKey = key;
        ActiveDragAppKey = item is AppCard app ? app.App.Key : null;
        _suppressOpen = true;

        var dimmed = visualToDim ?? source;
        var previousOpacity = dimmed.Opacity;
        dimmed.Opacity = 0.30;

        System.Windows.Media.Imaging.BitmapSource? cachedIcon = null;
        if (item is AppCard appCard)
            _controller.TryGetCachedIcon(appCard, out cachedIcon);

        using var ghost = DragGhost.ShowTile(item, cachedIcon);
        GiveFeedbackEventHandler feedback = (_, e) =>
        {
            ghost.MoveToCursor();
            e.UseDefaultCursors = false;
            Mouse.SetCursor(e.Effects == DragDropEffects.None ? Cursors.No : Cursors.Hand);
            e.Handled = true;
        };
        source.GiveFeedback += feedback;
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(AppTransfer, key), DragDropEffects.Move);
        }
        finally
        {
            source.GiveFeedback -= feedback;
            dimmed.Opacity = previousOpacity;
            _draggedKey = null;
            ActiveDragAppKey = null;
            Dispatcher.InvokeAsync(() => _suppressOpen = false, DispatcherPriority.Input);
        }
    }

    internal string? ReadDrag(IDataObject data) => _draggedKey is not null && data.GetDataPresent(AppTransfer, false)
        && data.GetData(AppTransfer, false) as string == _draggedKey ? _draggedKey : null;

    private void AddApps(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        _controller.FillAddMenu(menu, ShowSaved);
        OpenMenu(menu, (Button)sender);
    }
    private void HideManager(object sender, RoutedEventArgs e) => HideAnimated();

    private void FilesOver(object sender, DragEventArgs e)
    {
        var effects = DragDropEffects.None;
        var showFileOverlay = false;
        if (ReadDrag(e.Data) is not null)
        {
            if (!FlatView && new Rect(AppArea.RenderSize).Contains(e.GetPosition(AppArea)))
                effects = DragDropEffects.Move;
        }
        else if (e.Data.GetData(DataFormats.FileDrop, false) is string[] paths && paths.Length > 0)
        {
            effects = DragDropEffects.Copy;
            showFileOverlay = true;
        }

        FileDropOverlay.Visibility = showFileOverlay ? Visibility.Visible : Visibility.Collapsed;
        e.Effects = effects & e.AllowedEffects;
        e.Handled = true;
    }

    private void FilesLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
            FileDropOverlay.Visibility = Visibility.Collapsed;
    }

    private void FilesDropped(object sender, DragEventArgs e)
    {
        FilesOver(sender, e);
        FileDropOverlay.Visibility = Visibility.Collapsed;
        if (e.Effects == DragDropEffects.Move && ReadDrag(e.Data) is { } key)
        {
            if (_controller.MoveToGrid(key))
                QueueTilePop(key, TilePop.Moved);
            else
                e.Effects = DragDropEffects.None;
        }
        else if (e.Effects == DragDropEffects.Copy && e.Data.GetData(DataFormats.FileDrop, false) is string[] paths)
        {
            _controller.AddPortableApps(paths);
            ShowSaved();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        GlassBackdrop.Apply(this, roundCorners: false);
    }

    private void BackdropDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking anywhere on the launcher closes an open folder first, without triggering what is underneath.
        if (_folder is { IsVisible: true })
        {
            CloseOpenFolder();
            e.Handled = true;
            return;
        }
        if (InDesktopView && IsDesktopBackground(e.OriginalSource as DependencyObject) && _selectedIndex >= 0)
        {
            _selectedIndex = -1;
            SelectionVisualChanged?.Invoke(this, EventArgs.Empty);
            AppRows.Focus();
        }
        if (_searchExpanded && SearchBox.Text.Length == 0 && !SearchHost.IsMouseOver)
            SetSearchExpanded(false);
    }

    private void SearchPressed(object sender, MouseButtonEventArgs e) => SetSearchExpanded(true);
    private void SearchFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_initialSearchFocus && e.OldFocus is Visual previous && IsAncestorOf(previous))
            SetSearchExpanded(true);
    }
    private void SearchUnfocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (SearchBox.Text.Length == 0) SetSearchExpanded(false);
    }

    private void SetSearchExpanded(bool expanded)
    {
        if (_searchExpanded == expanded) return;
        _searchExpanded = expanded;
        SearchHint.Text = expanded ? "输入名称、别名或拼音首字母" : "搜索应用、文件和网页";
        SearchKey.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        SetSearchWidth(IsVisible && SystemTheme.Animate);
    }

    private void SetSearchWidth(bool animate)
    {
        var width = ActualWidth - Stage.Margin.Left - Stage.Margin.Right;
        var available = ActualWidth < 900 ? width : width - 420;
        var target = Math.Clamp(available, 160, _searchExpanded ? 560 : 376);
        var from = SearchHost.Width;
        if (!animate && from == target && !SearchHost.HasAnimatedProperties) return;
        SearchHost.BeginAnimation(WidthProperty, null);
        SearchHost.Width = target;
        if (animate && Math.Abs(from - target) > 1)
            SearchHost.BeginAnimation(WidthProperty, new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
            });
    }

    private void ManagerTextInput(object sender, TextCompositionEventArgs e)
    {
        if (SearchBox.IsKeyboardFocusWithin || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0]))
            return;

        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0)
            return;

        SearchBox.Focus();
        SearchBox.AppendText(e.Text);
        SearchBox.CaretIndex = SearchBox.Text.Length;
        e.Handled = true;
    }

    private void ManagerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None && _folder is null
            && !Searching && !(SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0))
        {
            if (IsSelecting && BatchRecycle.IsVisible)
            {
                e.Handled = true;
                if (!e.IsRepeat) RecycleBatch(this, e);
            }
            else if (!IsSelecting && _selectedIndex >= 0 && _selectedIndex < _flatCards.Length
                && _flatCards[_selectedIndex] is AppCard selection && _controller.CanRecycle([selection.App.Key]))
            {
                e.Handled = true;
                if (!e.IsRepeat) _ = _controller.RecycleAsync([selection.App.Key]);
            }
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_folder is not null)
                CloseOpenFolder();
            else if (IsSelecting)
                ExitSelection();
            else if (SearchBox.Text.Length > 0)
            {
                SearchBox.Clear();
                SearchBox.Focus();
            }
            else
                HideAnimated();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && !IsSelecting
            && !(SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0)
            && _selectedIndex >= 0 && _selectedIndex < _flatCards.Length
            && _flatCards[_selectedIndex] is AppCard { App.IsFileItem: true } selected)
        {
            e.Handled = true;
            if (!e.IsRepeat) _controller.PreviewFile(selected);
            return;
        }

        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && !Searching)
        {
            e.Handled = true;
            ExitSelection();
            _controller.Undo();
            return;
        }
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && !Searching)
        {
            e.Handled = true;
            SelectAllBatch(this, e);
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SetSearchExpanded(true);
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            SearchBox.Clear();
            CycleCategory(backward: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
            e.Handled = true;
            return;
        }

        if (_pendingSearch is not null && e.Key is Key.Enter or Key.Up or Key.Down or Key.Left or Key.Right)
            RenderCards(resetScroll: true);

        if (e.Key == Key.Enter && _flatCards.Length > 0 && ShouldHandleGridEnter())
        {
            var idx = _selectedIndex >= 0 ? _selectedIndex : 0;
            e.Handled = true;
            _ = OpenItemAsync(_flatCards[idx]);
            return;
        }

        if (_flatCards.Length == 0 || Keyboard.Modifiers != ModifierKeys.None)
            return;

        var inNonEmptySearch = SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0;
        switch (e.Key)
        {
            case Key.Down:
                SetSelectedIndex(_selectedIndex < 0 ? 0 : Math.Min(_flatCards.Length - 1, _selectedIndex + (Searching ? 1 : _columns)));
                e.Handled = true;
                break;
            case Key.Up:
                if (_selectedIndex >= 0)
                {
                    SetSelectedIndex(Math.Max(0, _selectedIndex - (Searching ? 1 : _columns)));
                    e.Handled = true;
                }
                break;
            case Key.Right when !inNonEmptySearch:
                SetSelectedIndex(_selectedIndex < 0 ? 0 : Math.Min(_flatCards.Length - 1, _selectedIndex + 1));
                e.Handled = true;
                break;
            case Key.Left when !inNonEmptySearch:
                if (_selectedIndex >= 0)
                {
                    SetSelectedIndex(Math.Max(0, _selectedIndex - 1));
                    e.Handled = true;
                }
                break;
        }
    }

    private bool ShouldHandleGridEnter()
    {
        if (SearchBox.IsKeyboardFocusWithin)
            return true;
        return Keyboard.FocusedElement is Button { DataContext: LauncherItem or SearchHit }
            || Keyboard.FocusedElement is not Button and not ListBoxItem;
    }

    private void CycleCategory(bool backward)
    {
        var count = CategoryTabs.Items.Count;
        if (count <= 1)
            return;
        var current = Math.Max(0, CategoryTabs.SelectedIndex);
        var next = (current + (backward ? -1 : 1) + count) % count;
        if (CategoryTabs.Items[next] is Category category)
            SelectCategory(category);
    }

    protected override void OnActivated(EventArgs e)
    {
        Topmost = true;
        base.OnActivated(e);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_controller.PinPanelOpen)
            YieldToForeground();
        else
            HideIfOutside();
    }

    private void HideIfOutside() => Dispatcher.InvokeAsync(async () =>
    {
        var delay = _justShownUntil - Environment.TickCount64;
        if (delay > 0) await Task.Delay((int)delay);
        if (Environment.TickCount64 < _justShownUntil) return;
        if (IsVisible && !_isHiding && !_controller.PinPanelOpen && !IsActive && _folder?.IsActive != true && DialogDepth == 0
            && _menu?.IsOpen != true && _draggedKey is null)
            HideAnimated();
    }, DispatcherPriority.Background);

    /// <summary>
    /// A pinned launcher stays open when another app takes focus, but steps down from topmost and slides in
    /// right behind that app, so it behaves like a desktop instead of blocking the screen.
    /// </summary>
    private void YieldToForeground() => Dispatcher.InvokeAsync(() =>
    {
        if (!IsVisible || _isHiding || IsActive || !_controller.PinPanelOpen || DialogDepth > 0 || _folder?.IsActive == true)
            return;

        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return;
        GetWindowThreadProcessId(foreground, out var process);
        if (process == (uint)Environment.ProcessId)
            return;

        CloseOpenFolder();
        Topmost = false;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
            SetWindowPos(handle, foreground, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }, DispatcherPriority.Background);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            HideAnimated();
        }
        else
        {
            SaveWindowPlacement();
            CloseOpenFolder();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        StopModeMove();
        _toastTimer.Stop();
        _pendingSearch?.Abort();
        _controller.Changed -= CatalogChanged;
        _controller.StatusChanged -= StatusChanged;
        base.OnClosed(e);
    }
}
