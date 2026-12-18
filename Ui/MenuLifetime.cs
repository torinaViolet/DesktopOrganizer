using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DesktopOrganizer.Ui;

// The desktop Dock deliberately never activates. Its popups cannot rely on a Window.Deactivated
// notification, or on WPF retaining mouse capture when the foreground belongs to another process.
internal sealed class MenuLifetime
{
    private static MenuLifetime? _current;
    private readonly ContextMenu _menu;
    private readonly FrameworkElement? _anchor;
    private readonly HwndSource _popup;
    private readonly IntPtr _visibleOwner;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(32) };
    private IntPtr _foreground;
    private int _down;

    public static void Prepare(ContextMenu menu)
    {
        // Release the previous popup's capture before WPF starts opening the next one.
        if (_current?._menu != menu) Dismiss();
        menu.StaysOpen = false;
        menu.Opened -= Opened;
        menu.Opened += Opened;
    }

    public static void Dismiss() => _current?.Close();

    private static void Opened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { IsOpen: true } menu || PresentationSource.FromVisual(menu) is not HwndSource source)
            return;
        if (_current?._menu == menu) _current.Detach();
        else Dismiss();
        var session = _current = new MenuLifetime(menu, source);
        // Only the notification-area menu needs foreground ownership. A Dock button is
        // hosted by a non-activating HwndSource, so Window.GetWindow(button) is also null.
        if (session._anchor is null)
            SetForegroundWindow(source.Handle);
        session._foreground = GetForegroundWindow();
    }

    private MenuLifetime(ContextMenu menu, HwndSource popup)
    {
        _menu = menu;
        _anchor = menu.PlacementTarget as FrameworkElement;
        _popup = popup;
        if (_anchor is not null && PresentationSource.FromVisual(_anchor)?.RootVisual is DockView dock)
            dock.ResetHover();
        // Our template already animates opening. A native fade keeps the old HWND alive long
        // enough to steal capture from the next menu when right-clicking between icons.
        if (menu.Parent is Popup host) host.PopupAnimation = PopupAnimation.None;
        if (_anchor is not null && PresentationSource.FromVisual(_anchor) is HwndSource owner && IsWindowVisible(owner.Handle))
            _visibleOwner = owner.Handle;
        _down = Pressed();
        menu.Closed += Closed;
        menu.PreviewKeyDown += KeyDown;
        menu.AddHandler(MenuItem.ClickEvent, new RoutedEventHandler(ItemClick), true);
        if (_anchor is not null)
        {
            _anchor.Unloaded += AnchorUnloaded;
            _anchor.IsVisibleChanged += VisibilityChanged;
        }
        popup.AddHook(OnMessage);
        _timer.Tick += CheckOutside;
        _timer.Start();
    }

    private void Closed(object sender, RoutedEventArgs args) => Detach();

    private void Detach()
    {
        _timer.Stop();
        _timer.Tick -= CheckOutside;
        _menu.Closed -= Closed;
        _menu.PreviewKeyDown -= KeyDown;
        _menu.RemoveHandler(MenuItem.ClickEvent, new RoutedEventHandler(ItemClick));
        if (!_popup.IsDisposed) _popup.RemoveHook(OnMessage);
        if (_anchor is not null)
        {
            _anchor.Unloaded -= AnchorUnloaded;
            _anchor.IsVisibleChanged -= VisibilityChanged;
        }
        if (_current == this) _current = null;
    }

    private void Close()
    {
        if (_current != this) return;
        Detach();
        if (_menu.IsOpen) _menu.IsOpen = false;
    }

    private void KeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        Close();
    }

    private void ItemClick(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is MenuItem { HasItems: false, StaysOpenOnClick: false }) Close();
    }

    private void AnchorUnloaded(object sender, RoutedEventArgs args) => Close();
    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false) Close();
    }

    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int cancelMode = 0x001F, activateApp = 0x001C;
        if (message == cancelMode || (message == activateApp && wParam == IntPtr.Zero))
            _menu.Dispatcher.InvokeAsync(Close, DispatcherPriority.Input);
        return IntPtr.Zero;
    }

    // Only while a menu is open. Check fresh presses, so releasing the opening click is harmless.
    private static int Pressed() => (GetAsyncKeyState(1) < 0 ? 1 : 0) | (GetAsyncKeyState(2) < 0 ? 2 : 0)
        | (GetAsyncKeyState(4) < 0 ? 4 : 0) | (GetAsyncKeyState(0x1B) < 0 ? 8 : 0);

    private void CheckOutside(object? sender, EventArgs args)
    {
        var foreground = GetForegroundWindow();
        var down = Pressed();
        var pressed = down & ~_down;
        _down = down;
        Point? click = (pressed & 7) != 0 && GetCursorPos(out var cursor) ? new Point(cursor.X, cursor.Y) : null;
        InspectInput(foreground, (pressed & 8) != 0, click);
    }

    private void InspectInput(IntPtr foreground, bool escape, Point? click)
    {
        if ((_visibleOwner != IntPtr.Zero && !IsWindowVisible(_visibleOwner))
            || (foreground != _foreground && foreground != IntPtr.Zero && foreground != _popup.Handle)
            || escape || (click is { } point && !Contains(_menu, point)))
            Close();
        if (foreground != IntPtr.Zero) _foreground = foreground;
    }

    // A submenu has its own HWND and can be on a monitor with a different display scale.
    internal static bool Contains(ItemsControl items, Point screenPoint)
    {
        if (PresentationSource.FromVisual(items) is not null
            && new Rect(items.RenderSize).Contains(items.PointFromScreen(screenPoint))) return true;
        foreach (var entry in items.Items)
        {
            if (entry is not MenuItem { IsSubmenuOpen: true } item
                || item.Template?.FindName("PART_Popup", item) is not Popup { Child: { } child }) continue;
            if ((PresentationSource.FromVisual(child) is not null
                && new Rect(child.RenderSize).Contains(child.PointFromScreen(screenPoint))) || Contains(item, screenPoint))
                return true;
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point point);
}
