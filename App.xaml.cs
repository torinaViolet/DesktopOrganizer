using System;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using DesktopOrganizer.Ui;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace DesktopOrganizer;

public partial class App : Application
{
    private Mutex? _instance;
    private EventWaitHandle? _reopenSignal;
    private RegisteredWaitHandle? _reopenWait;
    private Forms.NotifyIcon? _tray;
    private Drawing.Icon? _trayIcon;
    private DockController? _controller;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            var silent = false;
            string? customDirectory = null;
            for (var i = 0; i < e.Args.Length; i++)
            {
                if (string.Equals(e.Args[i], "--silent", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Args[i], "--background", StringComparison.OrdinalIgnoreCase))
                {
                    silent = true;
                }
                else if (string.Equals(e.Args[i], "--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                {
                    customDirectory = e.Args[++i];
                }
            }

            var directory = customDirectory is not null
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(customDirectory))
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopOrganizer");

            var instanceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())))[..24];
            _reopenSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\DesktopOrganizer.Dock.Reopen.{instanceKey}");
            _instance = new Mutex(true, $@"Local\DesktopOrganizer.Dock.{instanceKey}", out _ownsInstance);
            if (!_ownsInstance)
            {
                _reopenSignal.Set();
                Shutdown();
                return;
            }

            var store = new DockStore(directory);
            var (state, notice) = store.Load();
            // Let the shell thread work while WPF builds the first window and tray icon.
            var initial = AppCatalog.BeginInitialRead(store, state.Manual);
            SystemTheme.Attach(this, state.Settings);
            var controller = _controller = new DockController(store, state, notice);
            MainWindow = controller.Panel;
            _reopenWait = ThreadPool.RegisterWaitForSingleObject(_reopenSignal, (_, _) =>
                Dispatcher.InvokeAsync(() => controller.ShowPanel()), null, Timeout.InfiniteTimeSpan, executeOnlyOnce: false);

            _trayIcon = LoadTrayIcon();
            _tray = new Forms.NotifyIcon
            {
                Icon = _trayIcon ?? Drawing.SystemIcons.Application,
                Text = "桌面收纳 Dock",
                Visible = true
            };
            _tray.MouseUp += (_, args) =>
            {
                if (args.Button == Forms.MouseButtons.Left)
                    Dispatcher.InvokeAsync(() => controller.ShowPanel());
                else if (args.Button == Forms.MouseButtons.Right)
                    Dispatcher.InvokeAsync(() => ShowTrayMenu(controller));
            };

            _tray.BalloonTipClicked += (_, _) => Dispatcher.InvokeAsync(() => controller.OpenSettings(updates: true));
            controller.InstallRequested += InstallUpdate;
            controller.Start(initial);
            _ = WatchUpdatesAsync(controller, _lifetime.Token);
            if (!silent)
                controller.ShowPanel();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or WaitHandleCannotBeOpenedException or Win32Exception or System.Windows.Markup.XamlParseException)
        {
            MessageBox.Show($"桌面收纳无法启动。\n\n{exception.Message}", "桌面收纳", MessageBoxButton.OK, MessageBoxImage.Error);
            Quit(1);
        }
    }

    private async Task WatchUpdatesAsync(DockController controller, CancellationToken cancellation)
    {
        Version? notified = null;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), cancellation);
            while (!cancellation.IsCancellationRequested)
            {
                if (controller.Settings.CheckForUpdates)
                {
                    try
                    {
                        var release = await controller.Updates.CheckAsync(cancellation);
                        if (release != null && release.Version != notified && !cancellation.IsCancellationRequested
                            && controller.Settings.CheckForUpdates)
                        {
                            _tray?.ShowBalloonTip(6000, $"桌面收纳 {release.Version} 已发布",
                                "点击查看更新并下载离线安装包。", Forms.ToolTipIcon.Info);
                            notified = release.Version;
                        }
                    }
                    catch (Exception ex) when (GitHubUpdates.IsExpectedError(ex) || ex is Win32Exception)
                    {
                        // Background checks are best effort. The manual check reports connection errors.
                    }
                }
                await Task.Delay(TimeSpan.FromDays(1), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private void InstallUpdate(VerifiedInstaller installer)
    {
        if (_controller is not { Archiving: false }) return;
        try
        {
            installer.Start();
        }
        catch (Exception ex) when (GitHubUpdates.IsExpectedError(ex) || ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show($"无法启动安装程序。\n\n{ex.Message}", "桌面收纳", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Quit();
    }

    private static Drawing.Icon? LoadTrayIcon()
    {
        try
        {
            if (GetResourceStream(new Uri("pack://application:,,,/Assets/Organizer.ico")) is { Stream: var stream })
            {
                using (stream)
                    return new Drawing.Icon(stream);
            }
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException) { }

        try
        {
            return Environment.ProcessPath is { } path ? Drawing.Icon.ExtractAssociatedIcon(path) : null;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or Win32Exception)
        {
            return null;
        }
    }

    private void ShowTrayMenu(DockController controller)
    {
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };

        var hotkeySuffix = string.IsNullOrWhiteSpace(controller.CurrentHotkey) ? "" : $"  ({controller.CurrentHotkey})";
        AddTrayItem(menu, $"打开应用管理器{hotkeySuffix}", "\uE8A7", () => controller.ShowPanel());
        AddTrayItem(menu, "刷新应用列表与图标", "\uE72C", () => _ = controller.RefreshAsync(report: true));
        controller.AddDockStyles(menu);
        AddTrayItem(menu, "设置…", "\uE713", () => controller.OpenSettings());
        AddTrayItem(menu, "检查更新…", "\uE895", () => controller.OpenSettings(updates: true));

        var autoStartItem = AddTrayItem(menu, "开机自启动", null, () => ToggleAutoStart());
        autoStartItem.IsCheckable = true;
        autoStartItem.IsChecked = WindowsApps.IsAutoStartEnabled();
        autoStartItem.IsEnabled = WindowsApps.CanConfigureAutoStart();

        menu.Items.Add(new Separator());
        var quitItem = AddTrayItem(menu, "退出桌面收纳", "\uE7E8", () => Quit());
        quitItem.IsEnabled = !controller.Archiving;
        quitItem.SetResourceReference(Control.ForegroundProperty, "MenuDanger");

        MenuLifetime.Prepare(menu);
        menu.IsOpen = true;
    }

    private static MenuItem AddTrayItem(ContextMenu menu, string label, string? glyph, Action action)
    {
        var item = new MenuItem { Header = new TextBlock { Text = label } };
        if (glyph is not null)
        {
            var icon = new TextBlock { Text = glyph, FontSize = 16 };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            item.Icon = icon;
        }
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    private void ToggleAutoStart()
    {
        try
        {
            WindowsApps.SetAutoStart(!WindowsApps.IsAutoStartEnabled());
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException or IOException)
        {
            MessageBox.Show($"切换开机自启动失败。\n\n{exception.Message}", "桌面收纳", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        MessageBox.Show($"桌面收纳遇到意外错误，已尝试继续运行。\n\n{e.Exception.Message}", "桌面收纳",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }

    private void Quit(int code = 0)
    {
        if (code == 0 && _controller is { Archiving: true }) return;
        _controller?.Dispose();
        _controller = null;
        Shutdown(code);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        SystemTheme.Detach();
        _reopenWait?.Unregister(null);
        _controller?.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }

        _trayIcon?.Dispose();
        if (_ownsInstance)
            _instance?.ReleaseMutex();
        _instance?.Dispose();
        _reopenSignal?.Dispose();
        base.OnExit(e);
    }

}
