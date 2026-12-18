using System;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

internal static class SystemTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static Application? _app;
    private static bool? _appliedLight;

    public static bool Light => _appliedLight == true;
    public static event Action? PaletteChanged;
    public static bool Animate => _motion && SystemParameters.ClientAreaAnimation;
    private static Appearance _theme;
    private static bool _motion = true;

    public static void Use(DockSettings settings)
    {
        _theme = settings.Theme;
        _motion = settings.Motion;
        if (_app is not null)
        {
            var (height, mark, icon) = settings.Density switch
            {
                GridDensity.Compact => (115d, 64d, 50d),
                GridDensity.Spacious => (148d, 94d, 74d),
                _ => (132d, 80d, 64d)
            };
            var resources = _app.Resources;
            resources["TileHeight"] = height;
            resources["IconSize"] = icon;
            resources["MarkHeight"] = new GridLength(mark);
            resources["FolderSize"] = Math.Max(icon + 8, 60);
            resources["PreviewMargin"] = new Thickness(0, 9 + (mark - 56) / 2, 0, 0);
        }
        Apply();
    }

    public static void Attach(Application app, DockSettings settings)
    {
        _app = app;
        Use(settings);
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
    }

    public static void Detach()
    {
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        _app = null;
        _appliedLight = null;
    }

    public static bool AppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Color)
            _app?.Dispatcher.InvokeAsync(Apply);
    }

    private static void Apply()
    {
        if (_app is null)
            return;

        var light = _theme == Appearance.Light || (_theme == Appearance.System && AppsUseLightTheme());
        if (_appliedLight == light)
            return;
        _appliedLight = light;

        var resources = _app.Resources;
        Set(resources, "Ink", light ? 0xFF16243Au : 0xFFF4F7FEu);
        Set(resources, "Muted", light ? 0xFF485970u : 0xFFBDCAE0u);
        Set(resources, "Subtle", light ? 0xFF5D6D81u : 0xFFA6B5CAu);
        Set(resources, "Accent", light ? 0xFF175CC6u : 0xFF9BCBFFu);
        Set(resources, "AccentInk", light ? 0xFFFFFFFFu : 0xFF0E294Bu);
        Set(resources, "AccentHover", light ? 0xFF104EA9u : 0xFFB8DDFFu);
        Set(resources, "Selected", light ? 0xDAFFFFFFu : 0x32D2E7FFu);
        Set(resources, "AccentSoft", light ? 0x1C1569F3u : 0x294EABFFu);
        Set(resources, "Hover", light ? 0x11182F54u : 0x17FFFFFFu);
        Set(resources, "Outline", light ? 0x29132D52u : 0x30D5E5FFu);
        Set(resources, "Hairline", light ? 0x17153154u : 0x19D5E5FFu);
        Set(resources, "Field", light ? 0xEEFFFFFFu : 0xFF192334u);
        Set(resources, "Raised", light ? 0xC8FFFFFFu : 0x34B4C9EDu);
        Set(resources, "Pane", light ? 0xECF8FBFFu : 0xE9202B40u);
        Set(resources, "DialogSurface", light ? 0xFFF3F6FBu : 0xFF1D2738u);
        Set(resources, "Sidebar", light ? 0xFFE9EEF6u : 0xFF172030u);
        resources["LaunchpadScrim"] = light ? Wash(0xD9F2F7FF, 0xCBE2EBF7) : Wash(0x9C1B2842, 0xB9121B2C);
        resources["FolderWash"] = light ? Wash(0xFDF3F8FF, 0xEAE3EDF9) : Wash(0xF4303D55, 0xEF1B273A);
        Set(resources, "MenuSurface", light ? 0xFFF9F9F9u : 0xFF2C2C2Cu);
        Set(resources, "MenuStroke", light ? 0x17000000u : 0x1FFFFFFFu);
        Set(resources, "MenuText", light ? 0xE4000000u : 0xFFFFFFFFu);
        Set(resources, "MenuTextSecondary", light ? 0x9E000000u : 0xC5FFFFFFu);
        Set(resources, "MenuTextDisabled", light ? 0x5C000000u : 0x5DFFFFFFu);
        Set(resources, "MenuHover", light ? 0x0A000000u : 0x0FFFFFFFu);
        Set(resources, "MenuPressed", light ? 0x06000000u : 0x0AFFFFFFu);
        Set(resources, "MenuDivider", light ? 0x0F000000u : 0x15FFFFFFu);
        Set(resources, "MenuDanger", light ? 0xFFC42B1Cu : 0xFFFF99A4u);
        PaletteChanged?.Invoke();
    }

    // The dock lives in its own HwndSource. WPF does not invalidate application
    // resources there when it walks Application.Windows on a theme change.
    public static void ApplyDockPalette(ResourceDictionary resources, bool light)
    {
        Set(resources, "DockInk", light ? 0xFF16243Au : 0xFFF4F7FEu);
        Set(resources, "DockAccent", light ? 0xFF175CC6u : 0xFF9BCBFFu);
        Set(resources, "DockHover", light ? 0x16182F54u : 0x20FFFFFFu);
        Set(resources, "DockOutline", light ? 0x29132D52u : 0x30D5E5FFu);
        Set(resources, "DockDotEdge", light ? 0xFFF3F6FBu : 0xFF1D2738u);
        Set(resources, "DockEdge", light ? 0xDAFFFFFFu : 0x60E6EFFFu);
        Set(resources, "DockDividerBrush", light ? 0x48112E5Au : 0x66E9F2FFu);
        Set(resources, "DockControl", light ? 0xDDF6F9FEu : 0xC6304059u);
        resources["DockGlass"] = light ? Wash(0xDDF9FCFF, 0xBFD3E2F3) : Wash(0xB9475872, 0xD21B2538);
    }

    private static LinearGradientBrush Wash(uint start, uint end)
    {
        static Color From(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        var brush = new LinearGradientBrush(From(start), From(end), 82);
        brush.Freeze();
        return brush;
    }

    private static void Set(ResourceDictionary resources, string key, uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        resources[key] = brush;
    }
}
