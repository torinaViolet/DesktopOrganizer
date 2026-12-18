using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DesktopOrganizer.Ui;

internal sealed class DragGhost : IDisposable
{
    private const int GwlExStyle = -20;
    private const nint WsExTransparent = 0x00000020;
    private const nint WsExToolWindow = 0x00000080;
    private const nint WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopMost = new(-1);

    private readonly Window _window;
    private readonly DispatcherTimer _tracker;
    private IntPtr _hwnd;
    private bool _disposed;

    private DragGhost(UIElement visual)
    {
        _window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            IsHitTestVisible = false,
            Focusable = false,
            Left = -10000,
            Top = -10000,
            Content = visual
        };

        _window.SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(_window).Handle;
            if (_hwnd != IntPtr.Zero)
            {
                var exStyle = GetExStyle(_hwnd);
                SetExStyle(_hwnd, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate);
                MoveToCursor();
            }
        };

        _tracker = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _tracker.Tick += (_, _) => MoveToCursor();
    }

    /// <summary>Launcher drags carry just the icon, slightly enlarged and lifted off the grid by a soft shadow.</summary>
    public static DragGhost ShowTile(LauncherItem item, BitmapSource? icon)
    {
        var shadow = new DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 20,
            ShadowDepth = 7,
            Direction = 270,
            Opacity = 0.45
        };

        FrameworkElement visual;
        if (item is FolderCard)
        {
            visual = new Border
            {
                Width = 76,
                Height = 76,
                CornerRadius = new CornerRadius(21),
                Background = new SolidColorBrush(Color.FromArgb(150, 214, 224, 240)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Effect = shadow,
                Child = new TextBlock
                {
                    Text = "\uE8B7",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 30,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }
        else if (icon is not null)
        {
            var image = new Image { Source = icon, Width = 72, Height = 72, Effect = shadow };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            visual = image;
        }
        else
        {
            visual = new Border
            {
                Width = 68,
                Height = 68,
                CornerRadius = new CornerRadius(17),
                Background = new SolidColorBrush(Color.FromArgb(170, 90, 110, 140)),
                Effect = shadow,
                Child = new TextBlock
                {
                    Text = "\uE8A5",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 26,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        var host = new Grid { Margin = new Thickness(18) };
        host.Children.Add(visual);
        var ghost = new DragGhost(host);
        ghost.Start();
        return ghost;
    }

    public static DragGhost ShowDockIcon(BitmapSource? icon)
    {
        var pill = new Border
        {
            Width = 54,
            Height = 54,
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.FromArgb(224, 28, 41, 63)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(215, 187, 227, 255)),
            BorderThickness = new Thickness(1.25),
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(6, 10, 20),
                BlurRadius = 14,
                ShadowDepth = 4,
                Opacity = 0.72
            }
        };

        if (icon is not null)
        {
            var image = new Image
            {
                Source = icon,
                Width = 40,
                Height = 40,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            pill.Child = image;
        }
        else
        {
            pill.Child = new TextBlock
            {
                Text = "\uE8A5",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 18,
                Foreground = new SolidColorBrush(Color.FromRgb(187, 227, 255)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var ghost = new DragGhost(pill);
        ghost.Start();
        return ghost;
    }

    private void Start()
    {
        _window.Show();
        MoveToCursor();
        _tracker.Start();
    }

    public void MoveToCursor()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return;

        if (!GetCursorPos(out var pt) || !GetWindowRect(_hwnd, out var rect))
            return;

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            return;

        SetWindowPos(_hwnd, HwndTopMost, pt.X - width / 2, pt.Y - height / 2, 0, 0, SwpNoSize | SwpNoActivate);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _tracker.Stop();
        _window.Close();
        _hwnd = IntPtr.Zero;
    }

    private static nint GetExStyle(IntPtr hwnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr(hwnd, GwlExStyle) : GetWindowLong(hwnd, GwlExStyle);

    private static void SetExStyle(IntPtr hwnd, nint value)
    {
        if (IntPtr.Size == 8)
            SetWindowLongPtr(hwnd, GwlExStyle, value);
        else
            SetWindowLong(hwnd, GwlExStyle, (int)value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong);
}
