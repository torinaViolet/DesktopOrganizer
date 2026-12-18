using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace DesktopOrganizer.Core;

internal sealed class DesktopLayer(
    Func<FrameworkElement> createView,
    Func<int> desiredWidth,
    int height,
    Func<bool>? managerVisible = null,
    Func<string?>? monitorName = null,
    Func<DockDisplayMode>? displayMode = null,
    Func<bool>? overlayActive = null) : IDisposable
{
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMoveSizeEnd = 0x000B;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint EventSystemDesktopSwitch = 0x0020;
    private const uint EventObjectReorder = 0x8004;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const nint WsCaption = 0x00C00000;
    private const nint WsExTopMost = 0x00000008;
    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);
    private static readonly uint OwnProcessId = (uint)Environment.ProcessId;

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _watchdog = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<IntPtr> _hooks = [];
    private WinEventDelegate? _winEventCallback;
    private HwndSource? _window;
    private IntPtr _host;
    private Drawing.Rectangle _bounds;
    private bool _visible;
    private bool _isTopMost;
    private bool _useForeground;
    private DateTime _foregroundFallbackSince;
    private bool _pendingUpdate;
    private bool _disposed;

    public IntPtr Handle => _window is { IsDisposed: false } window ? window.Handle : IntPtr.Zero;
    public string? LastError { get; private set; }

    public void Start()
    {
        if (_disposed)
            return;

        _watchdog.Tick += OnWatchdog;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        InstallWinEventHooks();
        Update();
        _watchdog.Start();
    }

    private void InstallWinEventHooks()
    {
        _winEventCallback = OnWinEvent;
        var flags = WinEventOutOfContext | WinEventSkipOwnProcess;
        TryAddHook(EventSystemForeground, EventSystemForeground, flags);
        TryAddHook(EventSystemMoveSizeEnd, EventSystemMoveSizeEnd, flags);
        TryAddHook(EventSystemMinimizeStart, EventSystemMinimizeEnd, flags);
        TryAddHook(EventSystemDesktopSwitch, EventSystemDesktopSwitch, flags);
        TryAddHook(EventObjectReorder, EventObjectReorder, flags);
    }

    private void TryAddHook(uint minEvent, uint maxEvent, uint flags)
    {
        var hook = SetWinEventHook(minEvent, maxEvent, IntPtr.Zero, _winEventCallback!, 0, 0, flags);
        if (hook != IntPtr.Zero)
            _hooks.Add(hook);
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (eventType == EventObjectReorder)
        {
            if (idObject == 0 && (hwnd == IntPtr.Zero || hwnd == _host))
                ScheduleUpdate();
            return;
        }

        if (idObject == 0)
            ScheduleUpdate();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => ScheduleUpdate();

    private void OnWatchdog(object? sender, EventArgs e) => Update();

    private void ScheduleUpdate()
    {
        if (_disposed || _pendingUpdate)
            return;

        _pendingUpdate = true;
        _dispatcher.InvokeAsync(() =>
        {
            _pendingUpdate = false;
            if (!_disposed)
                Update();
        }, DispatcherPriority.Input);
    }

    public void Update()
    {
        if (_disposed)
            return;

        var screen = ResolveScreen();
        if (screen is null)
            return;

        // While the fullscreen launcher is up the Dock floats above it, whatever the configured mode.
        var mode = overlayActive?.Invoke() == true
            ? DockDisplayMode.AlwaysOnTop
            : displayMode?.Invoke() ?? DockDisplayMode.AlwaysOnTop;
        var host = FindDesktopHost();
        if (mode == DockDisplayMode.DesktopOnly && host == IntPtr.Zero)
        {
            LastError = "正在等待 Windows 桌面";
            return;
        }

        var dpi = ResolveDpi(screen, host);
        var area = screen.WorkingArea;
        var padding = Scale(10, dpi);
        var widthDip = Math.Clamp(desiredWidth(), 320, 1920);
        var dockWidth = Math.Clamp(Scale(widthDip, dpi), 1, Math.Max(1, area.Width - padding * 2));
        var dockHeight = Math.Min(Scale(height, dpi), area.Height);
        var bounds = new Drawing.Rectangle(
            area.Left + (area.Width - dockWidth) / 2,
            Math.Max(area.Top, area.Bottom - dockHeight - padding),
            dockWidth, dockHeight);

        // Keep the Dock HwndSource and DockView alive permanently once created — never destroy/reload on host/DPI changes.
        if (Handle == IntPtr.Zero)
        {
            try
            {
                _window = CreateWindow(bounds, createView());
                _host = host;
                _useForeground = false;
                _isTopMost = false;
                LastError = null;
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or ArgumentException)
            {
                LastError = $"桌面底栏载入失败。{exception.Message}";
                return;
            }
        }
        else if (host != IntPtr.Zero && host != _host)
        {
            _host = host;
            _useForeground = false;
        }

        var foreground = GetForegroundWindow();
        var coversFullscreen = CoversScreen(foreground, host, screen.Bounds);

        if (mode == DockDisplayMode.AlwaysOnTop)
        {
            _useForeground = false;
            var visible = !coversFullscreen;
            var needsTopMost = !_isTopMost || (GetExStyle(Handle) & WsExTopMost) == 0;
            if (bounds != _bounds || visible != _visible || (visible && (!IsWindowVisible(Handle) || needsTopMost || IsIconic(Handle))))
            {
                if (visible && IsIconic(Handle))
                    ShowWindow(Handle, 4);

                if (Place(bounds, HwndTopMost, visible, noZOrder: !visible && _isTopMost))
                    _isTopMost = visible;
            }
            return;
        }

        // DesktopOnly mode: stay permanently pinned right above the desktop icon layer without reloading.
        if (_isTopMost || (GetExStyle(Handle) & WsExTopMost) != 0)
        {
            SetWindowPos(Handle, HwndNoTopMost, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010 | 0x0001 | 0x0002);
            _isTopMost = false;
        }

        if (_useForeground && (DateTime.UtcNow - _foregroundFallbackSince) >= TimeSpan.FromSeconds(3))
            _useForeground = false;

        var desktopVisible = !coversFullscreen;
        var adjacent = GetWindow(host, 3);
        var layeredCorrectly = adjacent == Handle;
        if (_useForeground)
            desktopVisible &= ForegroundShowsDesktop(foreground, host) || managerVisible?.Invoke() == true;

        if (bounds != _bounds || desktopVisible != _visible
            || (desktopVisible && (!IsWindowVisible(Handle) || (!_useForeground && !layeredCorrectly) || IsIconic(Handle))))
        {
            if (desktopVisible && IsIconic(Handle))
                ShowWindow(Handle, 4);

            var after = _useForeground ? IntPtr.Zero : adjacent;
            if (after != IntPtr.Zero && (GetExStyle(after) & WsExTopMost) != 0)
                after = HwndNoTopMost;

            if (!Place(bounds, after, desktopVisible, layeredCorrectly || !desktopVisible) && !_useForeground)
            {
                _useForeground = true;
                _foregroundFallbackSince = DateTime.UtcNow;
                desktopVisible &= ForegroundShowsDesktop(foreground, host) || managerVisible?.Invoke() == true;
                Place(bounds, IntPtr.Zero, desktopVisible, !desktopVisible);
            }
        }
    }

    /// <summary>Raises the Dock above every other topmost window, e.g. after the launcher was activated.</summary>
    public void BringToTop()
    {
        if (_disposed)
            return;

        Update();
        const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010;
        if (Handle != IntPtr.Zero && _visible && GetWindow(Handle, 3) != IntPtr.Zero
            && SetWindowPos(Handle, HwndTopMost, 0, 0, 0, 0, noSize | noMove | noActivate))
            _isTopMost = true;
    }

    private Forms.Screen? ResolveScreen()
    {
        var preferred = monitorName?.Invoke();
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var matched = Forms.Screen.AllScreens.FirstOrDefault(s =>
                string.Equals(s.DeviceName, preferred, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                return matched;
        }
        return Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens.FirstOrDefault();
    }

    internal static uint ResolveDpi(Forms.Screen screen, IntPtr host)
    {
        try
        {
            var area = screen.WorkingArea;
            var center = new NativePoint(area.Left + area.Width / 2, area.Top + area.Height / 2);
            var monitor = MonitorFromPoint(center, 2);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
                return dpiX;
        }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { }

        var hostDpi = host != IntPtr.Zero ? GetDpiForWindow(host) : 0u;
        return hostDpi == 0 ? 96u : hostDpi;
    }

    private bool Place(Drawing.Rectangle bounds, IntPtr after, bool visible, bool noZOrder)
    {
        const uint noActivate = 0x0010;
        const uint keepZOrder = 0x0004;
        const uint showWindow = 0x0040;
        const uint hideWindow = 0x0080;
        const uint noMove = 0x0002, noSize = 0x0001;
        var flags = noActivate | (noZOrder ? keepZOrder : 0u);
        if (visible != IsWindowVisible(Handle)) flags |= visible ? showWindow : hideWindow;
        if (_bounds == bounds) flags |= noMove | noSize;
        if (!SetWindowPos(Handle, after, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags))
        {
            LastError = "窗口定位失败。" + new Win32Exception(Marshal.GetLastPInvokeError()).Message;
            return false;
        }
        _bounds = bounds;
        _visible = visible;
        LastError = null;
        return true;
    }

    private static bool ForegroundShowsDesktop(IntPtr window, IntPtr host) =>
        window == IntPtr.Zero || window == host || ClassName(window) is "Progman" or "WorkerW";

    private static HwndSource CreateWindow(Drawing.Rectangle bounds, FrameworkElement view)
    {
        const int popup = unchecked((int)0x80000000);
        const int clipSiblings = 0x04000000;
        const int noActivate = 0x08000000;
        const int toolWindow = 0x00000080;
        var parameters = new HwndSourceParameters("桌面收纳 Dock", bounds.Width, bounds.Height)
        {
            PositionX = bounds.X,
            PositionY = bounds.Y,
            WindowStyle = popup | clipSiblings,
            ExtendedWindowStyle = noActivate | toolWindow,
            UsesPerPixelOpacity = true,
            TreatAsInputRoot = true
        };

        var source = new HwndSource(parameters);
        source.AddHook(WindowMessage);
        source.RootVisual = view;
        return source;
    }

    private static IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int mouseActivate = 0x0021;
        if (message == mouseActivate)
        {
            handled = true;
            return new IntPtr(3);
        }

        return IntPtr.Zero;
    }

    private IntPtr FindDesktopHost()
    {
        var shell = GetShellWindow();
        if (shell == IntPtr.Zero)
            return IntPtr.Zero;

        var pid = ProcessId(shell);
        if (HasDesktopView(_host, pid))
            return _host;
        if (HasDesktopView(shell, pid))
            return shell;

        var result = IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            if (!HasDesktopView(window, pid))
                return true;
            result = window;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    private static bool HasDesktopView(IntPtr window, uint shellProcess) =>
        window != IntPtr.Zero && ProcessId(window) == shellProcess && ClassName(window) is "Progman" or "WorkerW"
        && FindWindowEx(window, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero;

    private static bool CoversScreen(IntPtr window, IntPtr host, Drawing.Rectangle screen)
    {
        if (window == IntPtr.Zero || window == host || ProcessId(window) == OwnProcessId
            || ClassName(window) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            || IsIconic(window) || !IsWindowVisible(window))
            return false;
        if (ReadDwmWindowFlag(window, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        // Ignore normal titled maximized windows even if the Windows taskbar is auto-hidden.
        if (IsZoomed(window) && (GetStyle(window) & WsCaption) == WsCaption)
            return false;

        if (DwmGetWindowAttribute(window, 9, out var rect, Marshal.SizeOf<NativeRect>()) != 0 && !GetWindowRect(window, out rect))
            return false;

        const int tolerance = 2;
        return rect.Left <= screen.Left + tolerance && rect.Top <= screen.Top + tolerance
            && rect.Right >= screen.Right - tolerance && rect.Bottom >= screen.Bottom - tolerance;
    }

    private static nint GetStyle(IntPtr window) =>
        IntPtr.Size == 8 ? GetWindowLongPtr(window, GwlStyle) : GetWindowLong(window, GwlStyle);

    private static nint GetExStyle(IntPtr window) =>
        IntPtr.Size == 8 ? GetWindowLongPtr(window, GwlExStyle) : GetWindowLong(window, GwlExStyle);

    private static uint ProcessId(IntPtr window)
    {
        GetWindowThreadProcessId(window, out var id);
        return id;
    }

    private static string ClassName(IntPtr window)
    {
        var name = new StringBuilder(128);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    private static int Scale(int units, uint dpi) => (int)Math.Round(units * dpi / 96.0);

    private void ReleaseWindow()
    {
        if (_window is { IsDisposed: false } window)
        {
            window.RootVisual = null;
            window.Dispose();
        }

        _window = null;
        _host = IntPtr.Zero;
        _bounds = Drawing.Rectangle.Empty;
        _visible = false;
        _isTopMost = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _watchdog.Stop();
        _watchdog.Tick -= OnWatchdog;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        foreach (var hook in _hooks)
            UnhookWinEvent(hook);
        _hooks.Clear();
        _winEventCallback = null;
        ReleaseWindow();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    private delegate bool OnWindow(IntPtr window, IntPtr state);
    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(OnWindow action, IntPtr state);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int maximumCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadDwmWindowFlag(IntPtr window, int attribute, out int value, int size);
}
