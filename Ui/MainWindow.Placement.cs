using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace DesktopOrganizer.Ui;

public partial class MainWindow
{
    private sealed record ModeMove(Drawing.Rectangle From, Drawing.Rectangle To, double Scale,
        double StartMargin, double StartOpacity, int Columns, bool Reflow, string? Anchor, long Started);

    private ModeMove? _modeMove;
    private readonly ScaleTransform _gridScale = new();
    // WPF can suspend Rendering when the source is obscured, off-screen or on a sleeping monitor.
    private readonly DispatcherTimer _modeFallback = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
    private long _lastFrame;
    private bool _inModeFrame;
    internal bool ChangingMode => _modeMove is not null;

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (!ChangingMode && !_controller.Settings.PanelFullscreen && e.ChangedButton == MouseButton.Left)
        {
            e.Handled = true;
            DragMove();
        }
    }

    private void ToggleWindowMode(object sender, RoutedEventArgs e)
    {
        if (_isHiding) return;
        var handle = new WindowInteropHelper(this).Handle;
        var screen = Forms.Screen.FromHandle(handle);
        var settings = _controller.Settings;
        // A second click reverses from the current frame, never saving that frame as the user's window.
        var bounds = settings.PanelFullscreen || ChangingMode ? settings.PanelBounds : ReadPlacement(screen);
        if (_controller.SetWindowPlacement(!settings.PanelFullscreen, bounds))
        {
            PlaceOnScreen(screen, animate: true);
            _controller.UpdateDockForPanel();
        }
    }

    private void SaveWindowPlacement()
    {
        if (ChangingMode || !IsVisible || WindowState != WindowState.Normal || _controller.Settings.PanelFullscreen) return;
        var placement = ReadPlacement(Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle));
        if (placement is not null && placement != _controller.Settings.PanelBounds)
            _controller.SetWindowPlacement(false, placement);
    }

    private WindowPlacement? ReadPlacement(Forms.Screen screen)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (!GetWindowRect(handle, out var rect)) return _controller.Settings.PanelBounds;
        var scale = DesktopLayer.ResolveDpi(screen, handle) / 96.0;
        var width = (rect.Right - rect.Left) / scale;
        var height = (rect.Bottom - rect.Top) / scale;
        return width < 300 || height < 240 ? _controller.Settings.PanelBounds : new(rect.Left / scale, rect.Top / scale, width, height);
    }

    private void PlaceOnScreen(Forms.Screen screen, bool animate = false)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var before = ReadBounds(handle);
        var full = _controller.Settings.PanelFullscreen;
        var scale = DesktopLayer.ResolveDpi(screen, handle) / 96.0;
        var area = screen.WorkingArea;
        var bounds = screen.Bounds;
        MinWidth = full ? 0 : Math.Min(600, area.Width / scale);
        MinHeight = full ? 0 : Math.Min(380, area.Height / scale);
        if (!full)
        {
            var saved = _controller.Settings.PanelBounds;
            var workWidth = area.Width / scale;
            var workHeight = area.Height / scale;
            var width = (int)Math.Round(Math.Clamp(saved?.Width ?? Math.Min(1000, workWidth * 0.9), MinWidth, workWidth) * scale);
            var height = (int)Math.Round(Math.Clamp(saved?.Height ?? Math.Min(680, workHeight * 0.85), MinHeight, workHeight) * scale);
            var x = area.Left + (area.Width - width) / 2;
            var y = area.Top + (area.Height - height) / 2;
            if (saved is not null)
            {
                var previous = new Drawing.Rectangle((int)Math.Round(saved.Left * scale), (int)Math.Round(saved.Top * scale), width, height);
                if (area.IntersectsWith(previous))
                {
                    x = Math.Clamp(previous.X, area.Left, area.Right - width);
                    y = Math.Clamp(previous.Y, area.Top, area.Bottom - height);
                }
            }
            bounds = new(x, y, width, height);
        }
        WindowModeButton.Content = full ? "\uE923" : "\uE740";
        var label = full ? "切换到窗口模式" : "切换到全屏模式";
        WindowModeButton.ToolTip = label;
        AutomationProperties.SetName(WindowModeButton, label);
        if (animate && IsVisible && SystemTheme.Animate && before.Width > 0 && before != bounds)
            StartModeMove(before, bounds, scale);
        else
            ApplyPlacement(bounds);
    }

    private static Drawing.Rectangle ReadBounds(IntPtr handle) => GetWindowRect(handle, out var rect)
        ? Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : Drawing.Rectangle.Empty;

    private void StartModeMove(Drawing.Rectangle before, Drawing.Rectangle target, double scale)
    {
        WindowAnimations.CancelAnimations(RootCard);
        CompositionTarget.Rendering -= MoveFrame;
        var margin = _controller.Settings.PanelFullscreen ? 48 : 22;
        var columns = ColumnCount(target.Width / scale - margin * 2);
        if (!Searching && columns > _columns)
            AppRows.PrepareCapacity(columns, Math.Max(0, target.Height / scale - 248));
        _modeMove = new(before, target, scale, Stage.Margin.Left, AppArea.Opacity, columns,
            !Searching && columns != _columns,
            !Searching && AppRows.IsRealized(_selectedIndex) ? SelectedKey : null, Stopwatch.GetTimestamp());
        AppRows.RenderTransform = _gridScale;
        WindowChrome.GetWindowChrome(this).ResizeBorderThickness = new Thickness(0);
        _lastFrame = 0;
        _modeFallback.Tick -= MoveFrame;
        _modeFallback.Tick += MoveFrame;
        _modeFallback.Start();
        CompositionTarget.Rendering += MoveFrame;
    }

    private void MoveFrame(object? sender, EventArgs e)
    {
        // Native resizes can synchronously re-enter WPF's render loop.
        if (_inModeFrame || _modeMove is not { } move) return;
        if (_lastFrame != 0 && Stopwatch.GetElapsedTime(_lastFrame).TotalMilliseconds < (sender == _modeFallback ? 25 : 7)) return;
        _lastFrame = Stopwatch.GetTimestamp();
        _inModeFrame = true;
        try { DrawModeFrame(move); }
        finally { _inModeFrame = false; }
    }

    private void DrawModeFrame(ModeMove move)
    {
        var time = Stopwatch.GetElapsedTime(move.Started).TotalMilliseconds / 260;
        if (time >= 1 || !IsVisible || !SystemTheme.Animate)
        {
            FinishModeMove();
            return;
        }
        var progress = time * time * (3 - 2 * time);
        var rect = InterpolateBounds(move.From, move.To, progress);
        var margin = move.StartMargin + ((_controller.Settings.PanelFullscreen ? 48 : 22) - move.StartMargin) * progress;
        SetModeSpacing(margin);
        var handle = new WindowInteropHelper(this).Handle;
        if (ReadBounds(handle) != rect)
            SetWindowPos(handle, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height, SwpNoZOrder | SwpNoActivate);
        if (_modeMove != move) return;

        // Keep one grid topology on either side of the transition. Rebuilding a virtualized row
        // for each intermediate column count makes a large library visibly stutter.
        if (time >= 0.5 && !Searching && _columns != move.Columns)
        {
            _columns = move.Columns;
            AppRows.SetItems(this, _flatCards, _columns, CellWidth, false);
            if (move.Anchor != null && move.Anchor == SelectedKey) AppRows.Reveal(_selectedIndex);
        }
        if (_modeMove != move) return;
        var fit = Searching ? 1 : Math.Clamp((rect.Width / move.Scale - margin * 2 - 14) / (_columns * CellWidth), 0.2, 1);
        _gridScale.ScaleX = _gridScale.ScaleY = fit;
        var opacity = move.StartOpacity + (1 - move.StartOpacity) * progress;
        AppArea.Opacity = move.Reflow ? opacity - (opacity - 0.48) * Math.Pow(Math.Sin(Math.PI * time), 4) : opacity;
    }

    internal static Drawing.Rectangle InterpolateBounds(Drawing.Rectangle from, Drawing.Rectangle to, double progress)
    {
        int Lerp(int start, int end) => (int)Math.Round(start + (end - start) * progress);
        return Drawing.Rectangle.FromLTRB(Lerp(from.Left, to.Left), Lerp(from.Top, to.Top),
            Lerp(from.Right, to.Right), Lerp(from.Bottom, to.Bottom));
    }

    private void SetModeSpacing(double margin)
    {
        var full = (margin - 22) / 26;
        Stage.Margin = new Thickness(margin, 16 + 10 * full, margin, 0);
        Toast.Margin = new Thickness(18, 0, 18, 24 + 99 * full);
        DockReserve.Height = new GridLength(16 + 96 * full);
    }

    private void FinishModeMove()
    {
        if (_modeMove is { } move) ApplyPlacement(move.To);
    }

    private void ApplyPlacement(Drawing.Rectangle bounds)
    {
        var anchor = _modeMove?.Anchor;
        StopModeMove();
        var full = _controller.Settings.PanelFullscreen;
        ResizeMode = full ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowChrome.GetWindowChrome(this).ResizeBorderThickness = new Thickness(full ? 0 : 6);
        SetModeSpacing(full ? 48 : 22);
        AppRows.RenderTransform = Transform.Identity;
        _gridScale.ScaleX = _gridScale.ScaleY = 1;
        AppArea.Opacity = 1;
        var handle = new WindowInteropHelper(this).Handle;
        // Repeat only if moving monitors caused WPF to accept a different WM_DPICHANGED rectangle.
        for (var pass = 0; pass < 2 && ReadBounds(handle) != bounds; pass++)
            SetWindowPos(handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, SwpNoZOrder | SwpNoActivate);
        if (IsVisible) UpdateHeader(ActualWidth);
        if (anchor != null && anchor == SelectedKey && !Searching) AppRows.Reveal(_selectedIndex);
    }

    private void StopModeMove()
    {
        CompositionTarget.Rendering -= MoveFrame;
        _modeFallback.Stop();
        _modeFallback.Tick -= MoveFrame;
        _modeMove = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
}
