using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DesktopOrganizer.Ui;

public partial class DockView : UserControl
{
    private const string PinTransfer = "DesktopOrganizer.FixedApp";
    private readonly DockController _controller;
    private Point _dragOrigin;
    private bool _dragging;
    private string? _dragKey;
    private bool? _light;

    internal DockView(DockController controller)
    {
        _controller = controller;
        InitializeComponent();
        RefreshPalette();
        _activity.Tick += (_, _) => RefreshActivity();
        SizeChanged += (_, _) => Render();
    }

    private void Attach(object sender, RoutedEventArgs e)
    {
        _controller.Changed -= Refresh;
        _controller.Changed += Refresh;
        SystemTheme.PaletteChanged -= RefreshPalette;
        SystemTheme.PaletteChanged += RefreshPalette;
        Render();
        RefreshActivity();
    }

    private void Detach(object sender, RoutedEventArgs e)
    {
        _controller.Changed -= Refresh;
        SystemTheme.PaletteChanged -= RefreshPalette;
        _activity.Stop();
        _buttons.Clear();
    }
    private void Refresh(object? sender, EventArgs e) => Render();

    private void RefreshPalette()
    {
        var style = _controller.VisualSettings.DockStyle;
        var light = style switch
        {
            Core.DockLook.Light => true,
            Core.DockLook.Dark => false,
            _ => SystemTheme.Light
        };
        GlassStrip.Visibility = style == Core.DockLook.Transparent ? Visibility.Collapsed : Visibility.Visible;
        if (_light == light) return;
        _light = light;
        SystemTheme.ApplyDockPalette(Resources, light);
    }

    private void Render()
    {
        RefreshPalette();
        var width = ActualWidth > 0 ? ActualWidth : 720;
        var fixedApps = _controller.Pinned();
        var sideWidth = (width - 16 - 52) / 2 - 8;
        var maxPinned = Math.Clamp(_controller.VisualSettings.MaxPinned, 1, 16);
        var slots = Math.Max(1, (int)(sideWidth / 52));
        var overflow = fixedApps.Length > Math.Min(slots, maxPinned);
        UpdateIcons(FixedApps, fixedApps.Take(Math.Min(maxPinned, overflow ? slots - 1 : slots)).ToArray());
        MoreFixed.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        PinFirst.Visibility = fixedApps.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var maxRecent = Math.Clamp(_controller.VisualSettings.MaxRecent, 0, 8);
        var rightCapacity = Math.Max(0, (int)((sideWidth - RightMode.Width) / 52));
        UpdateIcons(RightApps, _controller.Dynamic().Take(Math.Min(maxRecent, rightCapacity)).ToArray());
        RightMode.Visibility = maxRecent > 0 ? Visibility.Visible : Visibility.Collapsed;

        var recent = _controller.Order == Core.DockOrder.Recent;
        RightModeGlyph.Text = recent ? "\uE823" : "\uE734";
        var label = recent ? "最近使用，切换到常用" : "常用应用，切换到最近";
        var leftCount = Math.Max(1, FixedApps.Items.Count + (overflow ? 1 : 0));
        var rightCount = maxRecent > 0 ? RightApps.Items.Count + 1 : 0;
        RightDivider.Visibility = RightMode.Visibility;
        GlassStrip.Margin = new Thickness(Math.Max(0, sideWidth - leftCount * 52 - 7), 0,
            Math.Max(0, sideWidth - rightCount * 52 - (rightCount == 0 ? 1 : 7)), 4);
        _buttons.Clear();
        if (_controller.VisualSettings.RunningDots && IsLoaded) _activity.Start();
        else _activity.Stop();
        Dispatcher.InvokeAsync(ApplyActivity, DispatcherPriority.Loaded);
        RightMode.ToolTip = label;
        AutomationProperties.SetName(RightMode, label);
    }

    private static void UpdateIcons(ItemsControl list, AppCard[] cards)
    {
        // Replacing an equal source unloads the menu anchor and recreates every icon.
        if (list.ItemsSource is AppCard[] current && current.SequenceEqual(cards)) return;
        list.ItemsSource = cards;
    }

    private void ToggleManager(object sender, RoutedEventArgs e) => _controller.TogglePanel();
    private void ShowFixed(object sender, RoutedEventArgs e) => _controller.ShowPanel(pinnedFirst: true);
    private void ToggleRight(object sender, RoutedEventArgs e) => _controller.ToggleRightOrder();

    private async void OpenApp(object sender, RoutedEventArgs e)
    {
        if (!_dragging && sender is Button { DataContext: AppCard app })
        {
            if (app.App.Kind == Core.EntryKind.Directory)
                await _controller.BrowseDirectoryAsync((Button)sender, app);
            else
                await _controller.LaunchAsync(app);
        }
    }

    private void AppMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu, DataContext: AppCard card })
        {
            MenuLifetime.Prepare(menu);
            _controller.FillMenu(menu, card);
            _controller.AddRunningActions(menu, card, RefreshActivity);
        }
    }

    private void ManagerMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu })
        {
            MenuLifetime.Prepare(menu);
            _controller.FillDockMenu(menu);
        }
    }

    private void LoadIcon(object sender, RoutedEventArgs e) => FillIcon((Image)sender);
    private void IconContextChanged(object sender, DependencyPropertyChangedEventArgs e) => FillIcon((Image)sender);

    private async void FillIcon(Image icon)
    {
        if (icon.DataContext is not AppCard app)
        {
            icon.Source = null;
            return;
        }

        if (_controller.TryGetCachedIcon(app, out var cached))
        {
            icon.Source = cached;
            return;
        }

        icon.Source = null;
        var bitmap = await _controller.IconAsync(app);
        if (ReferenceEquals(app, icon.DataContext))
            icon.Source = bitmap;
    }

    private void BeginDrag(object sender, MouseButtonEventArgs e) => _dragOrigin = e.GetPosition(this);

    private void DragPin(object sender, MouseEventArgs e)
    {
        if (_dragging || e.LeftButton != MouseButtonState.Pressed || sender is not Button { DataContext: AppCard { IsPinned: true } card } button
            || Mouse.Captured != button)
            return;
        var offset = e.GetPosition(this) - _dragOrigin;
        if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        e.Handled = true;
        _dragging = true;
        _dragKey = card.App.Key;
        var previousOpacity = button.Opacity;
        button.Opacity = 0.30;
        _controller.TryGetCachedIcon(card, out var cachedIcon);

        using var ghost = DragGhost.ShowDockIcon(cachedIcon);
        GiveFeedbackEventHandler feedback = (_, args) =>
        {
            ghost.MoveToCursor();
            args.UseDefaultCursors = false;
            Mouse.SetCursor(args.Effects == DragDropEffects.None ? Cursors.No : Cursors.Hand);
            args.Handled = true;
        };
        button.GiveFeedback += feedback;
        try
        {
            DragDrop.DoDragDrop(button, new DataObject(PinTransfer, card.App.Key), DragDropEffects.Move);
        }
        finally
        {
            button.GiveFeedback -= feedback;
            button.Opacity = previousOpacity;
            _dragKey = null;
            Dispatcher.InvokeAsync(() => _dragging = false, DispatcherPriority.Input);
        }
    }

    private static bool InsertAfter(object sender, DragEventArgs e) =>
        sender is Button button && e.GetPosition(button).X >= button.ActualWidth / 2;

    private static void SetInsertMarker(object sender, bool visible, bool after = false)
    {
        if (sender is Button { Parent: Grid grid }
            && grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "PinInsertMarker") is { } marker)
        {
            marker.HorizontalAlignment = after ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            marker.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private string? ReadPinOrLauncherDrag(IDataObject data, out bool fromLauncher)
    {
        fromLauncher = false;
        if (_dragKey is not null && data.GetData(PinTransfer, false) as string == _dragKey)
            return _dragKey;

        if (MainWindow.ActiveDragAppKey is { } appKey
            && data.GetDataPresent(MainWindow.AppTransfer, false)
            && data.GetData(MainWindow.AppTransfer, false) as string == appKey)
        {
            fromLauncher = true;
            return appKey;
        }

        return null;
    }

    private void PinDragOver(object sender, DragEventArgs e)
    {
        var source = ReadPinOrLauncherDrag(e.Data, out _);
        var valid = source is not null && sender is Button { DataContext: AppCard { IsPinned: true } card }
            && source != card.App.Key;
        SetInsertMarker(sender, valid, InsertAfter(sender, e));
        e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PinDragLeave(object sender, DragEventArgs e) => SetInsertMarker(sender, false);

    private void PinDrop(object sender, DragEventArgs e)
    {
        SetInsertMarker(sender, false);
        var source = ReadPinOrLauncherDrag(e.Data, out _);
        e.Effects = source is not null && sender is Button { DataContext: AppCard { IsPinned: true } target }
            && _controller.PinApp(source, target.App.Key, InsertAfter(sender, e)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PinZoneDragOver(object sender, DragEventArgs e)
    {
        var source = ReadPinOrLauncherDrag(e.Data, out var fromLauncher);
        e.Effects = source is not null && fromLauncher ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PinZoneDrop(object sender, DragEventArgs e)
    {
        var source = ReadPinOrLauncherDrag(e.Data, out var fromLauncher);
        if (source is not null && fromLauncher && _controller.PinApp(source))
            e.Effects = DragDropEffects.Move;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }
}
