using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopOrganizer.Ui;

/// <summary>How a tile arrives after a drag: a fresh folder springs in, a folder that took an app bounces.</summary>
internal enum TilePop { Created, Absorbed, Moved }

public partial class LauncherTile : UserControl
{
    private enum DropPosition { None, Into, Before, After }
    private Point _dragOrigin;
    private bool _singlePress;
    private MainWindow? _subscribedHost;
    private bool _mergePreview;
    private bool _pressed;

    public static readonly DependencyProperty HostProperty = DependencyProperty.Register(
        nameof(Host), typeof(MainWindow), typeof(LauncherTile), new PropertyMetadata(null, OnHostChanged));

    public MainWindow? Host
    {
        get => (MainWindow?)GetValue(HostProperty);
        set => SetValue(HostProperty, value);
    }

    public LauncherTile() => InitializeComponent();

    private static void OnHostChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var tile = (LauncherTile)d;
        tile.RebindHostSelection();
        if (tile.DataContext is AppCard && tile.TileIcon is not null)
            tile.SetIcon(tile.TileIcon);
    }

    private void TileLoaded(object sender, RoutedEventArgs e)
    {
        RebindHostSelection();
        TryPlayPop();
    }

    private void TileUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribedHost is not null)
        {
            _subscribedHost.SelectionVisualChanged -= OnSelectionVisualChanged;
            _subscribedHost = null;
        }
    }

    private void RebindHostSelection()
    {
        if (_subscribedHost is not null)
        {
            _subscribedHost.SelectionVisualChanged -= OnSelectionVisualChanged;
            _subscribedHost = null;
        }

        if (IsLoaded && Host is { } host && Window.GetWindow(this) is MainWindow)
        {
            _subscribedHost = host;
            host.SelectionVisualChanged += OnSelectionVisualChanged;
        }
        UpdateSelectionVisual();
    }

    private void OnSelectionVisualChanged(object? sender, EventArgs e) => UpdateSelectionVisual();

    private void UpdateSelectionVisual()
    {
        if (SelectionMarker is null)
            return;

        var selected = _subscribedHost?.SelectedKey is { } selectedKey
            && DataContext is LauncherItem item
            && DockController.ItemKey(item) == selectedKey;
        var selecting = _subscribedHost?.IsSelecting == true;
        var marked = selecting && DataContext is LauncherItem entry && _subscribedHost!.IsChecked(entry);
        SelectionMarker.Visibility = (selecting ? marked : selected) ? Visibility.Visible : Visibility.Collapsed;
        CheckBadge.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        CheckBadge.SetResourceReference(Border.BackgroundProperty, marked ? "Accent" : "Field");
        Tick.Visibility = marked ? Visibility.Visible : Visibility.Collapsed;
        FolderPreviewHost.IsHitTestVisible = !selecting;
        if (selecting) TileOptions.Visibility = Visibility.Collapsed;
        else TileOptions.ClearValue(VisibilityProperty);
    }

    private void ItemChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (FolderPreview is null)
            return;

        var folder = e.NewValue as FolderCard;
        var isFolder = folder is not null;
        SingleAppMark.Visibility = isFolder ? Visibility.Collapsed : Visibility.Visible;
        FolderMark.Visibility = isFolder ? Visibility.Visible : Visibility.Collapsed;
        FolderPreviewHost.Visibility = FolderMark.Visibility;

        if (folder is not null)
        {
            var hasOverflow = folder.Apps.Length > 4;
            FolderPreview.ItemsSource = hasOverflow ? folder.Apps.Take(3).ToArray() : folder.Apps.Take(4).ToArray();
            FolderOverflowBadge.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
            FolderOverflowText.Text = hasOverflow ? $"+{folder.Apps.Length - 3}" : "";
            OpenTile.ToolTip = folder.TotalCount > folder.Apps.Length
                ? $"{folder.Name}（当前分类 {folder.Apps.Length}/{folder.TotalCount} 个项目）"
                : $"{folder.Name}（{folder.Apps.Length} 个项目）";
        }
        else
        {
            FolderPreview.ItemsSource = null;
            FolderOverflowBadge.Visibility = Visibility.Collapsed;
            OpenTile.ToolTip = e.NewValue is AppCard { App.IsFileItem: true } file
                ? $"{file.Name}\n双击打开 · 空格预览" : (e.NewValue as LauncherItem)?.Name;
        }

        // Recycled containers must not carry another item's drag or arrival state.
        ResetTransientVisuals();
        UpdateSelectionVisual();
        if (IsLoaded)
            TryPlayPop();
    }

    private async void Open(object sender, RoutedEventArgs e)
    {
        var single = _singlePress;
        _singlePress = false;
        if (Host is not { } host || sender is not Button { DataContext: LauncherItem item }) return;
        if (single && !host.IsSelecting && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            && item is AppCard { App.IsFileItem: true } file)
        {
            if (Window.GetWindow(this) is not FolderWindow && ReferenceEquals(sender, OpenTile))
                host.SelectFile(file);
            return;
        }
        await host.OpenItemAsync(item);
    }

    private void TileMenu(object sender, ContextMenuEventArgs e)
    {
        if (Host is { } host && sender is Button { DataContext: LauncherItem item, ContextMenu: { } menu })
            host.PrepareItemMenu(menu, item);
    }

    private void MoreActions(object sender, RoutedEventArgs e)
    {
        if (Host is { } host && DataContext is LauncherItem item && sender is Button anchor)
            host.ShowItemMenu(anchor, item);
    }

    private void BeginDrag(object sender, MouseButtonEventArgs e)
    {
        _singlePress = e.ClickCount != 2;
        _dragOrigin = e.GetPosition(this);
        if (ReferenceEquals(sender, OpenTile))
            SetPressed(true);
    }

    private void ReleasePress(object sender, RoutedEventArgs e) => SetPressed(false);

    /// <summary>Tile sinks slightly while held and springs back on release.</summary>
    private void SetPressed(bool pressed)
    {
        if (_pressed == pressed)
            return;
        _pressed = pressed;

        if (!SystemTheme.Animate) return;
        var animation = pressed
            ? new DoubleAnimation(0.92, TimeSpan.FromMilliseconds(90)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } }
            : new DoubleAnimation(1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { Amplitude = 0.55, EasingMode = EasingMode.EaseOut } };
        PressScale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        PressScale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    private void DragApp(object sender, MouseEventArgs e)
    {
        if (Host is not { IsSelecting: false } host || sender is not Button { DataContext: LauncherItem item } button
            || e.LeftButton != MouseButtonState.Pressed || Mouse.Captured != button)
            return;

        var delta = e.GetPosition(this) - _dragOrigin;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        e.Handled = true;
        SetPressed(false);
        host.DragItem(button, item, visualToDim: ReferenceEquals(button, OpenTile) ? TileSurface : button);
    }

    private void TileOver(object sender, DragEventArgs e)
    {
        if (Host?.ReadDrag(e.Data) is not { } source)
            return;

        var position = PositionFor(e, source);
        ShowDropMarker(position);
        e.Effects = position == DropPosition.None ? DragDropEffects.None : DragDropEffects.Move & e.AllowedEffects;
        e.Handled = true;
    }

    private void TileLeave(object sender, DragEventArgs e) => ShowDropMarker(DropPosition.None);

    private void TileDrop(object sender, DragEventArgs e)
    {
        if (Host is not { } host || host.ReadDrag(e.Data) is not { } source || DataContext is not LauncherItem target)
            return;

        var position = PositionFor(e, source);
        ShowDropMarker(DropPosition.None);

        bool moved;
        if (Window.GetWindow(this) is FolderWindow folderWindow)
        {
            if (target is AppCard targetApp && position is DropPosition.Before or DropPosition.After
                && folderWindow.Folder.Apps.Any(app => app.App.Key == source))
            {
                moved = host.Controller.ReorderInFolder(folderWindow.FolderId, source, targetApp.App.Key, after: position == DropPosition.After);
            }
            else if (position != DropPosition.None)
            {
                moved = host.Controller.GroupApp(source, folderWindow.Folder);
            }
            else
            {
                moved = false;
            }

            if (moved)
                host.QueueTilePop(source, TilePop.Moved);
        }
        else
        {
            moved = position switch
            {
                DropPosition.Into => host.Controller.GroupApp(source, target),
                DropPosition.Before => host.Controller.MoveToGrid(source, target, after: false),
                DropPosition.After => host.Controller.MoveToGrid(source, target),
                _ => false
            };

            if (moved && position == DropPosition.Into && host.Controller.FolderKeyContaining(source) is { } folderKey)
                host.QueueTilePop(folderKey, target is FolderCard ? TilePop.Absorbed : TilePop.Created);
            else if (moved)
                host.QueueTilePop(source, TilePop.Moved);
        }

        e.Effects = moved ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private DropPosition PositionFor(DragEventArgs e, string source)
    {
        if (Host is not { } host || DataContext is not LauncherItem target || !host.Controller.CanDrop(source, target))
            return DropPosition.None;

        if (host.FlatView && Window.GetWindow(this) is not FolderWindow) return DropPosition.None;
        var x = e.GetPosition(this).X;
        if (Window.GetWindow(this) is FolderWindow folderWindow)
        {
            if (DockController.IsFolderKey(source))
                return DropPosition.None;
            if (target is AppCard && folderWindow.Folder.Apps.Any(app => app.App.Key == source))
                return x < ActualWidth * 0.5 ? DropPosition.Before : DropPosition.After;
            return host.Controller.CanGroup(source, folderWindow.Folder) ? DropPosition.Into : DropPosition.None;
        }

        if (DockController.IsFolderKey(source))
            return x < ActualWidth * 0.5 ? DropPosition.Before : DropPosition.After;

        if (x < ActualWidth * 0.28)
            return DropPosition.Before;
        if (x > ActualWidth * 0.72)
            return DropPosition.After;

        if (host.Controller.CanGroup(source, target))
            return DropPosition.Into;
        return x < ActualWidth * 0.5 ? DropPosition.Before : DropPosition.After;
    }

    private void ShowDropMarker(DropPosition position)
    {
        BeforeMarker.Visibility = position == DropPosition.Before ? Visibility.Visible : Visibility.Collapsed;
        AfterMarker.Visibility = position == DropPosition.After ? Visibility.Visible : Visibility.Collapsed;
        ShowMergePreview(position == DropPosition.Into);
    }

    /// <summary>
    /// Hovering an app over another app's center grows a folder plate behind the target and shrinks its icon,
    /// previewing the folder that a drop will create; over a folder the folder swells to take the app.
    /// </summary>
    private void ShowMergePreview(bool active)
    {
        if (_mergePreview == active)
            return;
        _mergePreview = active;

        var duration = TimeSpan.FromMilliseconds(active ? 260 : 180);
        IEasingFunction ease = active
            ? new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut }
            : new CubicEase { EasingMode = EasingMode.EaseOut };

        Animate(MergePlateScale, active ? 1 : 0.6, duration, ease);
        MergePlate.BeginAnimation(OpacityProperty, new DoubleAnimation(active ? 1 : 0, TimeSpan.FromMilliseconds(active ? 160 : 140)));

        if (DataContext is FolderCard)
        {
            Animate(FolderMarkScale, active ? 1.1 : 1, duration, ease);
            Animate(FolderPreviewScale, active ? 1.1 : 1, duration, ease);
        }
        else
        {
            Animate(AppIconScale, active ? 0.78 : 1, duration, ease);
        }
    }

    private void TryPlayPop()
    {
        if (SystemTheme.Animate && Host is { } host && DataContext is LauncherItem item && host.TakeTilePop(DockController.ItemKey(item)) is { } kind)
            PlayPop(kind);
    }

    private void PlayPop(TilePop kind)
    {
        switch (kind)
        {
            case TilePop.Created:
            {
                var spring = new DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(560))
                {
                    EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 4, EasingMode = EasingMode.EaseOut }
                };
                TileScale.BeginAnimation(ScaleTransform.ScaleXProperty, spring);
                TileScale.BeginAnimation(ScaleTransform.ScaleYProperty, spring);
                TileSurface.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
                break;
            }
            case TilePop.Absorbed:
            {
                var gulp = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(440) };
                gulp.KeyFrames.Add(new EasingDoubleKeyFrame(1.14, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)),
                    new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                gulp.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(440)),
                    new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut }));
                TileScale.BeginAnimation(ScaleTransform.ScaleXProperty, gulp);
                TileScale.BeginAnimation(ScaleTransform.ScaleYProperty, gulp);
                break;
            }
            case TilePop.Moved:
            {
                var settle = new DoubleAnimation(0.82, 1, TimeSpan.FromMilliseconds(320))
                {
                    EasingFunction = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut }
                };
                TileScale.BeginAnimation(ScaleTransform.ScaleXProperty, settle);
                TileScale.BeginAnimation(ScaleTransform.ScaleYProperty, settle);
                TileSurface.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(220)));
                break;
            }
        }
    }

    private void ResetTransientVisuals()
    {
        _mergePreview = false;
        _pressed = false;
        _singlePress = false;
        BeforeMarker.Visibility = Visibility.Collapsed;
        AfterMarker.Visibility = Visibility.Collapsed;
        if (MergePlate.HasAnimatedProperties) MergePlate.BeginAnimation(OpacityProperty, null);
        MergePlate.Opacity = 0;
        if (TileSurface.HasAnimatedProperties) TileSurface.BeginAnimation(OpacityProperty, null);
        Reset(MergePlateScale, 0.6);
        foreach (var scale in new[] { AppIconScale, FolderMarkScale, FolderPreviewScale, TileScale, PressScale })
            Reset(scale, 1);
    }

    private static void Animate(ScaleTransform scale, double to, TimeSpan duration, IEasingFunction ease)
    {
        var animation = new DoubleAnimation(to, duration) { EasingFunction = ease };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    private static void Reset(ScaleTransform scale, double value)
    {
        if (scale.HasAnimatedProperties)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
        if (scale.ScaleX != value) scale.ScaleX = value;
        if (scale.ScaleY != value) scale.ScaleY = value;
    }

    private void LoadIcon(object sender, RoutedEventArgs e) => SetIcon((Image)sender);
    private void IconChanged(object sender, DependencyPropertyChangedEventArgs e) => SetIcon((Image)sender);

    private async void SetIcon(Image element)
    {
        if (Host is not { } host || element.DataContext is not AppCard app)
        {
            element.Source = null;
            return;
        }

        if (ReferenceEquals(element.Tag, app)) return;
        if (host.Controller.TryGetCachedIcon(app, out var cached))
        {
            element.Source = cached;
            return;
        }

        element.Source = null;
        element.Tag = app;
        var source = await host.Controller.IconAsync(app);
        if (ReferenceEquals(element.Tag, app)) element.Tag = null;
        if (ReferenceEquals(element.DataContext, app))
            element.Source = source;
    }
}
