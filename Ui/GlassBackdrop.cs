using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DesktopOrganizer.Ui;

internal static class GlassBackdrop
{
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmSystemBackdropType = 38;
    private const int CornerDoNotRound = 1;
    private const int CornerRound = 2;
    private const int BackdropTransientAcrylic = 3;

    public static void Apply(Window window, bool roundCorners = true)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var target = HwndSource.FromHwnd(handle)?.CompositionTarget;
        if (target is null || SystemParameters.HighContrast)
            return;

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, SystemTheme.Light ? 0 : 1, sizeof(int));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            DwmSetWindowAttribute(handle, DwmWindowCornerPreference, roundCorners ? CornerRound : CornerDoNotRound, sizeof(int));

        var margins = new FrameMargins(-1, -1, -1, -1);
        if (DwmExtendFrameIntoClientArea(handle, in margins) < 0)
            return;

        // Prefer official Windows 11 22H2+ DWM acrylic backdrop (smooth during DragMove / Resize).
        var applied = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)
            && DwmSetWindowAttribute(handle, DwmSystemBackdropType, BackdropTransientAcrylic, sizeof(int)) >= 0;

        if (!applied && !EnableLegacyTintedAcrylic(handle))
            return;

        window.Background = Brushes.Transparent;
        target.BackgroundColor = Color.FromArgb(0, 0, 0, 0);
    }

    private static bool EnableLegacyTintedAcrylic(IntPtr handle)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
            return false;

        // Tint is ABGR. Keep the compositor tint light enough for the wallpaper to show through.
        var policy = new AccentPolicy { State = 4, Color = 0x30291D17 };
        int size = Marshal.SizeOf<AccentPolicy>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, buffer, false);
            var data = new CompositionAttribute { Attribute = 19, Data = buffer, Size = (nuint)size };
            return SetWindowCompositionAttribute(handle, in data);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct FrameMargins(int left, int right, int top, int bottom)
    {
        public readonly int Left = left;
        public readonly int Right = right;
        public readonly int Top = top;
        public readonly int Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int State;
        public uint Flags;
        public uint Color;
        public uint Animation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionAttribute
    {
        public int Attribute;
        public IntPtr Data;
        public nuint Size;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr window, in FrameMargins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowCompositionAttribute(IntPtr window, in CompositionAttribute data);
}
