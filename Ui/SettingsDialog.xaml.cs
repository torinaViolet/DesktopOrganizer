using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.IO;
using DesktopOrganizer.Core;
using Forms = System.Windows.Forms;

namespace DesktopOrganizer.Ui;

public partial class SettingsDialog : Window
{
    private sealed record MonitorOption(string? DeviceName, string Label);
    private sealed record DockModeOption(DockDisplayMode Mode, string Label);

    private readonly DockController _controller;
    private readonly bool _initialAutoStart;
    private string _hotkey;
    private bool _ready;
    private bool _hotkeyEdited;

    internal SettingsDialog(DockController controller)
    {
        _controller = controller;
        _hotkey = controller.Settings.Hotkey;
        InitializeComponent();
        VersionLabel.Text = $"桌面收纳   {typeof(SettingsDialog).Assembly.GetName().Version?.ToString(3)}";

        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 24);
        MaxWidth = Math.Max(510, SystemParameters.WorkArea.Width - 24);
        UpdateHotkeyBox();
        PopulateDockModes(controller.Settings.DockMode);
        PopulateMonitors(controller.Settings.Monitor);

        MaxPinnedSlider.Value = controller.Settings.MaxPinned;
        MaxRecentSlider.Value = Math.Clamp(controller.Settings.MaxRecent, 0, 8);
        UpdateSliderLabels();

        _initialAutoStart = WindowsApps.IsAutoStartEnabled();
        AutoStartBox.IsChecked = _initialAutoStart;
        if (!WindowsApps.CanConfigureAutoStart())
        {
            AutoStartBox.IsEnabled = false;
            AutoStartBox.ToolTip = "请直接运行编译后的 .exe 程序以配置开机自启";
        }
        var settings = controller.Settings;
        HideDesktopIconsBox.IsChecked = settings.HideDesktopIcons;
        CheckForUpdatesBox.IsChecked = settings.CheckForUpdates;
        CurrentVersion.Text = $"当前版本   {GitHubUpdates.Current}  ·  Windows x64";
        DisplayRelease(controller.Updates.Available);
        PinPanelBox.IsChecked = settings.PinPanelOpen;
        Dark.IsChecked = settings.Theme == Appearance.Dark;
        Light.IsChecked = settings.Theme == Appearance.Light;
        FollowSystem.IsChecked = settings.Theme == Appearance.System;
        DensityBox.ItemsSource = new[] { "标准", "紧凑", "宽松" };
        DensityBox.SelectedIndex = (int)settings.Density;
        var styles = Enum.GetValues<DockLook>().Select(DockController.DockStyleLabel).ToArray();
        DockStylePicker.ItemsSource = styles;
        DockStyleBox.ItemsSource = styles;
        DockStylePicker.SelectedIndex = (int)settings.DockStyle;
        Motion.IsChecked = settings.Motion;
        Wave.IsChecked = settings.DockWave;
        Running.IsChecked = settings.RunningDots;
        foreach (var control in new System.Windows.Controls.Primitives.ToggleButton[]
            { Dark, Light, FollowSystem, Motion, Wave, Running })
        {
            control.Checked += PreviewChange;
            if (control is CheckBox) control.Unchecked += PreviewChange;
        }
        DensityBox.SelectionChanged += PreviewChange;
        DockStylePicker.SelectionChanged += PreviewChange;
        if (_hotkey.Length > 0 && controller.CurrentHotkey.Length == 0)
            HotkeyHint.Text = "此快捷键尚未注册，可重新录制或更换。其他设置可以正常保存。";
        _ready = true;
        Closed += (_, _) =>
        {
            _ready = false;
            _updateRequest?.Cancel();
            if (DialogResult != true) _controller.Preview(null);
        };
    }

    private void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sections is null || Pages.SelectedIndex < 0) return;
        for (var i = 0; i < Sections.Children.Count; i++)
            Sections.Children[i].Visibility = i == Pages.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        OptionsScroll.ScrollToHome();
    }

    private void PreviewChange(object sender, RoutedEventArgs e)
    {
        if (_ready) _controller.Preview(VisualChoices());
    }

    private DockSettings VisualChoices() => _controller.Settings with
    {
        Theme = FollowSystem.IsChecked == true ? Appearance.System : Light.IsChecked == true ? Appearance.Light : Appearance.Dark,
        Density = (GridDensity)Math.Max(0, DensityBox.SelectedIndex),
        DockStyle = (DockLook)Math.Max(0, DockStylePicker.SelectedIndex),
        Motion = Motion.IsChecked == true,
        DockWave = Wave.IsChecked == true,
        RunningDots = Running.IsChecked == true,
        MaxPinned = (int)MaxPinnedSlider.Value,
        MaxRecent = (int)MaxRecentSlider.Value
    };

    private void ShowDirectory(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _controller.DirectoryPath;
            Directory.CreateDirectory(path);
            WindowsApps.Open(path, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ErrorText.Text = exception.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private void DialogLoaded(object sender, RoutedEventArgs e) =>
        WindowAnimations.AnimateOpen(RootCard, fromScale: 0.96, fromOffsetY: 10, durationMs: 175);

    private void PopulateDockModes(DockDisplayMode current)
    {
        DockModeOption[] options =
        [
            new(DockDisplayMode.AlwaysOnTop, "始终固定显示（置顶常驻，仅全屏应用时隐藏）"),
            new(DockDisplayMode.DesktopOnly, "仅贴附桌面层（被普通窗口覆盖，切回桌面立即可见）")
        ];
        DockModeBox.ItemsSource = options;
        DockModeBox.SelectedItem = options.FirstOrDefault(o => o.Mode == current) ?? options[0];
    }

    private void PopulateMonitors(string? currentDevice)
    {
        var options = new List<MonitorOption> { new(null, "跟随主屏幕（自动）") };
        var screens = Forms.Screen.AllScreens;
        for (var i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var tag = s.Primary ? "主屏，" : "";
            options.Add(new MonitorOption(s.DeviceName, $"显示器 {i + 1}（{tag}{s.Bounds.Width}×{s.Bounds.Height}）"));
        }

        MonitorBox.ItemsSource = options;
        MonitorBox.SelectedItem = options.FirstOrDefault(o =>
            string.Equals(o.DeviceName, currentDevice, StringComparison.OrdinalIgnoreCase)) ?? options[0];
    }

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && !Pages.IsMouseOver)
        {
            e.Handled = true;
            DragMove();
        }
    }

    private void HotkeyFocused(object sender, RoutedEventArgs e)
    {
        HotkeyHint.Text = "请直接按下想要设置的组合键（例如 Alt+Space、Ctrl+Shift+D）…";
    }

    private void HotkeyUnfocused(object sender, RoutedEventArgs e)
    {
        HotkeyHint.Text = "点击输入框后直接按下组合键（需包含 Ctrl / Alt / Shift / Win 之一）";
    }

    private void CaptureHotkey(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            Keyboard.ClearFocus();
            return;
        }
        if (key is Key.Back or Key.Delete)
        {
            _hotkey = "";
            _hotkeyEdited = true;
            UpdateHotkeyBox();
            return;
        }
        if (GlobalHotkey.IsModifierKey(key))
            return;

        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.None)
        {
            HotkeyHint.Text = "需要配合 Ctrl / Alt / Shift / Win 至少一个修饰键";
            return;
        }

        _hotkey = GlobalHotkey.Format(modifiers, key);
        _hotkeyEdited = true;
        UpdateHotkeyBox();
        HotkeyHint.Text = $"已录制快捷键：{_hotkey}";
    }

    private void DefaultHotkey(object sender, RoutedEventArgs e)
    {
        _hotkey = "Alt+Space";
        _hotkeyEdited = true;
        UpdateHotkeyBox();
    }

    private void ClearHotkey(object sender, RoutedEventArgs e)
    {
        _hotkey = "";
        _hotkeyEdited = true;
        UpdateHotkeyBox();
    }

    private void UpdateHotkeyBox()
    {
        HotkeyBox.Text = string.IsNullOrWhiteSpace(_hotkey) ? "未启用" : _hotkey;
    }

    private void SliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSliderLabels();
        PreviewChange(sender, e);
    }

    private void UpdateSliderLabels()
    {
        if (MaxPinnedLabel is not null)
            MaxPinnedLabel.Text = $"{(int)MaxPinnedSlider.Value} 个";
        if (MaxRecentLabel is not null)
        {
            var val = (int)MaxRecentSlider.Value;
            MaxRecentLabel.Text = val == 0 ? "0 个（隐藏）" : $"{val} 个";
        }
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (_updateRequest == null && SaveSettings()) DialogResult = true;
    }

    private bool SaveSettings()
    {
        var selectedMonitor = (MonitorBox.SelectedItem as MonitorOption)?.DeviceName;
        var selectedMode = (DockModeBox.SelectedItem as DockModeOption)?.Mode ?? DockDisplayMode.AlwaysOnTop;
        var next = VisualChoices() with
        {
            Hotkey = _hotkey,
            DockMode = selectedMode,
            Monitor = selectedMonitor,
            HideDesktopIcons = HideDesktopIconsBox.IsChecked == true,
            CheckForUpdates = CheckForUpdatesBox.IsChecked == true,
            PinPanelOpen = PinPanelBox.IsChecked == true
        };
        if (!_controller.UpdateSettings(next, "已保存设置", verifyHotkey: _hotkeyEdited))
        {
            if (_hotkey != _controller.CurrentHotkey) Pages.SelectedIndex = 3;
            ErrorText.Text = _controller.Status;
            ErrorText.Visibility = Visibility.Visible;
            return false;
        }

        var wantAutoStart = AutoStartBox.IsChecked == true;
        if (AutoStartBox.IsEnabled && wantAutoStart != _initialAutoStart)
        {
            try
            {
                WindowsApps.SetAutoStart(wantAutoStart);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException
                or System.IO.IOException or System.Security.SecurityException)
            {
                ErrorText.Text = $"快捷键与底栏设置已保存。设置开机自启失败。{exception.Message}";
                ErrorText.Visibility = Visibility.Visible;
                return false;
            }
        }

        return true;
    }
}
