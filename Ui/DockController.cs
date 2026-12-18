using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using Microsoft.Win32;

namespace DesktopOrganizer.Ui;

internal abstract record LauncherItem(string Name)
{
    public bool IsMissing => this is AppCard { App.IsMissing: true };
    public virtual string FallbackGlyph => "\uE8B7";
}
internal sealed record FolderCard(Guid Id, string Name, AppCard[] Apps, int TotalCount = 0) : LauncherItem(Name);
internal sealed record AppCard(CatalogApp App, string Name, bool IsPinned, bool HasScript, int IconVersion) : LauncherItem(Name)
{
    private readonly string? _executableName = Path.GetFileNameWithoutExtension(App.Executable?.Path);
    public override string FallbackGlyph => App.Kind switch
    {
        EntryKind.Directory => "\uE8B7", EntryKind.Website => "\uE774",
        EntryKind.SystemPlace when App.Key == "system:recycle-bin" => "\uE74D",
        EntryKind.SystemPlace when App.Key == "system:computer" => "\uE7F4",
        EntryKind.SystemPlace => "\uE8B7",
        EntryKind.Document => "\uE8A5", _ => "\uECAA"
    };
    public int Score(PinyinSearch.Query query) => query.Score(Name, Name == App.Name ? null : App.Name, _executableName ?? App.Keywords);
    public override string ToString() => Name;
}

internal sealed partial class DockController : IDisposable
{
    private readonly DockStore _store;
    private readonly ShellIcons _icons = new();
    private readonly GlobalHotkey _hotkey = new();
    private readonly DesktopIcons _desktopIcons = new();
    private readonly HashSet<string> _launching = new(StringComparer.Ordinal);
    private readonly HashSet<UninstallOption> _uninstalling = [];
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly DispatcherTimer _watchDebounce;
    private readonly DesktopLayer _layer;
    private DockState _state;
    private CatalogApp[] _catalog = [];
    private DateTime _lastScanUtc = DateTime.MinValue;
    private bool _catalogDirty = true;
    private int _iconVersion;
    private bool _refreshAgain;
    private bool _reportNextRefresh;
    private bool _loading;
    private bool _backupBeforeNextSave;
    private bool _disposed;

    private readonly Func<CatalogApp, IReadOnlyDictionary<string, string?>?, Task> _launch;

    public DockController(DockStore store, DockState state, string? notice)
        : this(store, state, notice, AppLauncher.LaunchAsync) { }

    internal DockController(DockStore store, DockState state, string? notice,
        Func<CatalogApp, IReadOnlyDictionary<string, string?>?, Task> launch)
    {
        _launch = launch;
        _store = store;
        _state = state;
        Status = notice ?? "";
        Panel = new MainWindow(this);
        _layer = new DesktopLayer(
            () => new DockView(this),
            DesiredDockWidth,
            90,
            () => Panel.IsVisible,
            () => _state.Settings.Monitor,
            () => _state.Settings.DockMode,
            () => Panel.IsVisible && Panel.Topmost && _state.Settings.PanelFullscreen);
        Panel.Activated += (_, _) => { if (_started) UpdateDockForPanel(); };
        Panel.IsVisibleChanged += (_, _) => { if (_started) _layer.Update(); };
        _watchDebounce = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        _watchDebounce.Tick += (_, _) =>
        {
            _watchDebounce.Stop();
            _ = RefreshAsync(silentIfUnchanged: true);
        };
        _hotkey.Pressed += (_, _) => TogglePanel();
    }

    public event EventHandler? Changed;
    public event EventHandler? StatusChanged;
    public MainWindow Panel { get; }
    public string Status { get; private set; }
    public DockOrder Order => _state.Order;
    private DockSettings? _preview;
    private bool _started;
    public string DirectoryPath => _store.DirectoryPath;
    internal DockSettings VisualSettings => _preview ?? _state.Settings;
    public DockSettings Settings => _state.Settings;

    public void Preview(DockSettings? settings)
    {
        _preview = settings;
        SystemTheme.Use(VisualSettings);
        Changed?.Invoke(this, EventArgs.Empty);
        if (_started) _layer.Update();
    }
    public bool PinPanelOpen => _state.Settings.PinPanelOpen;
    public string CurrentHotkey => _hotkey.CurrentGesture;
    public bool IsLoading => _loading;
    internal bool WaitingForCatalog => _loading && _catalog.Length == 0;
    public IReadOnlyList<DockTab> Tabs => _state.Tabs;

    public void Start(InitialCatalog initial)
    {
        _started = true;
        if (!_hotkey.TryRegister(_state.Settings.Hotkey, out var warning) && warning is not null)
            SetStatus(warning);
        RegisterWorkspaces();
        _ = RefreshAsync(initial: initial);
        InstallDirectoryWatchers();
        _layer.Start();
        if (Settings.HideDesktopIcons) _ = HideIconsAfterLoginAsync();
    }

    private async Task HideIconsAfterLoginAsync()
    {
        // Explorer and startup applications can be launched concurrently at sign-in.
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(i == 0 ? 300 : 2000);
            if (_disposed || !Settings.HideDesktopIcons || TrySetDesktopIcons(true, out _)) return;
        }
        SetStatus("暂时无法隐藏 Windows 桌面图标，请在设置中重试。");
    }

    private bool TrySetDesktopIcons(bool hide, out string? error)
    {
        error = null;
        try { _desktopIcons.Apply(hide); return true; }
        catch (Exception ex) when (ex is ExternalException or InvalidCastException or InvalidOperationException
            or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            error = $"无法切换 Windows 桌面图标。{ex.Message}";
            return false;
        }
    }

    private int DesiredDockWidth()
    {
        // Reserve a slot for the overflow button so it doesn't displace the last requested pin.
        var maxSideSlots = Math.Max(Math.Clamp(VisualSettings.MaxPinned, 1, 16), Math.Clamp(VisualSettings.MaxRecent, 0, 8)) + 1;
        var desired = maxSideSlots * 52 * 2 + 52 + 32;
        return Math.Max(desired, 460);
    }

    private void InstallDirectoryWatchers()
    {
        (string Path, bool Subdirs)[] targets =
        [
            (_store.DesktopPath, false),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), false),
            (Environment.GetFolderPath(Environment.SpecialFolder.Programs), true),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), true)
        ];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, subdirs) in targets)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || !seen.Add(folder))
                continue;
            try
            {
                var watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = subdirs,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true
                };
                watcher.Changed += OnWatchedFileChanged;
                watcher.Created += OnWatchedFileChanged;
                watcher.Deleted += OnWatchedFileChanged;
                watcher.Renamed += OnWatchedFileChanged;
                _watchers.Add(watcher);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    private void OnWatchedFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        // Saving edits doesn't change a document's card. Preview always reads the live file.
        if (e.ChangeType == WatcherChangeTypes.Changed && !DockStore.SupportedPath(e.FullPath)) return;
        _catalogDirty = true;
        Panel.Dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                _watchDebounce.Stop();
                _watchDebounce.Start();
            }
        }, DispatcherPriority.Background);
    }

    public async Task RefreshAsync(bool report = false, bool silentIfUnchanged = false, InitialCatalog? initial = null)
    {
        if (_disposed)
            return;
        if (Archiving) return;
        if (_loading)
        {
            _refreshAgain = true;
            _reportNextRefresh |= report;
            return;
        }

        do
        {
            _refreshAgain = false;
            _loading = true;
            var hadCatalog = _catalog.Length > 0;
            if (!hadCatalog || report)
                Changed?.Invoke(this, EventArgs.Empty);
            if (report)
            {
                _iconVersion++;
                _icons.Clear();
            }

            var changed = !hadCatalog || report;
            try
            {
                var previousCatalog = _catalog;
                var manual = _state.Manual;
                Task<CatalogSnapshot> reading;
                if (!hadCatalog)
                {
                    var pending = initial ?? AppCatalog.BeginInitialRead(_store, manual, force: report);
                    initial = null;
                    reading = pending.Complete;
                    // If startup has already loaded the previous catalog, use it for the very first layout.
                    if (!pending.Preview.IsCompleted)
                    {
                        await Task.WhenAny(reading, pending.Preview);
                        await Dispatcher.Yield(DispatcherPriority.Background);
                    }
                    if (pending.Preview.IsCompletedSuccessfully && !reading.IsCompletedSuccessfully &&
                        !_disposed && !Archiving && ReferenceEquals(manual, _state.Manual)
                        && ReferenceEquals(previousCatalog, _catalog))
                    {
                        _catalog = previousCatalog = await pending.Preview;
                        InvalidateViews();
                        Changed?.Invoke(this, EventArgs.Empty);
                        changed = report;
                        silentIfUnchanged = true;
                    }
                }
                else reading = AppCatalog.ReadAsync(_store, manual, force: report);

                var scan = await reading;
                if (Archiving) return;
                if (!ReferenceEquals(manual, _state.Manual) || !ReferenceEquals(previousCatalog, _catalog))
                {
                    _refreshAgain = true;
                    _reportNextRefresh |= report;
                    continue;
                }
                if (_disposed)
                    return;

                var catalog = scan.Apps;
                var migrated = _state.RemapKeys(scan.KeyAliases);
                if (!ReferenceEquals(migrated, _state))
                {
                    _backupBeforeNextSave = true;
                    _undo.Clear();
                    _state = migrated;
                    InvalidateViews();
                    Save(migrated, notify: false);
                    changed = true;
                }
                var sameCatalog = catalog.SequenceEqual(_catalog);
                if (!sameCatalog || report)
                {
                    if (!report && _catalog.Length != 0)
                    {
                        var current = catalog.ToDictionary(a => a.Key, StringComparer.Ordinal);
                        foreach (var old in _catalog)
                            if (!current.TryGetValue(old.Key, out var app) || app.IconPath != old.IconPath ||
                                app.Revision != old.Revision || app.IsMissing != old.IsMissing)
                                _icons.Remove(old.IconPath);
                    }
                    _catalog = catalog;
                    InvalidateViews();
                }
                _lastScanUtc = DateTime.UtcNow;
                _catalogDirty = false;
                if (!sameCatalog)
                    changed = true;

                if (!_state.Initialized && catalog.Length > 0)
                {
                    var defaults = catalog.Where(app => app.Name is "文件资源管理器" or "资源管理器" or "File Explorer" or "设置" or "Settings" or "Microsoft Edge")
                        .Select(app => app.Key).Take(2).ToArray();
                    Save(_state with { Initialized = true, Pinned = _state.Pinned.Length == 0 ? defaults : _state.Pinned }, notify: false);
                    changed = true;
                }
                if (report && !_backupBeforeNextSave)
                    SetStatus($"已刷新 {_catalog.Length} 个项目");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or COMException or ArgumentException)
            {
                SetStatus($"读取应用失败。{exception.Message}");
            }
            finally
            {
                _loading = false;
                if (!_disposed && (changed || !silentIfUnchanged))
                    Changed?.Invoke(this, EventArgs.Empty);
                // A concurrent edit can restart the scan via 'continue'. An explicit
                // refresh queued during that scan must still bypass the cache.
                report = _reportNextRefresh;
                _reportNextRefresh = false;
            }
        } while (_refreshAgain && !_disposed);
    }

    public AppCard[] Pinned()
    {
        var byKey = VisibleCards();
        return _state.Pinned.Where(byKey.ContainsKey).Select(key => byKey[key]).ToArray();
    }

    public AppCard[] Dynamic()
    {
        var limit = Math.Clamp(VisualSettings.MaxRecent, 0, 8);
        if (limit == 0)
            return [];

        var available = _catalog.Where(app => !IsHidden(app.Key) && _state.Usage.ContainsKey(app.Key) && !_state.Pinned.Contains(app.Key))
            .Select(app => (App: app, Use: _state.Usage[app.Key]));
        if (Order == DockOrder.Frequent)
            available = available.OrderByDescending(item => item.Use.Count).ThenByDescending(item => item.Use.LastUsed);
        else
            available = available.OrderByDescending(item => item.Use.LastUsed);
        return available.Take(limit).Select(item => Card(item.App)).ToArray();
    }

    public void ToggleRightOrder()
    {
        Save(_state with { Order = Order == DockOrder.Recent ? DockOrder.Frequent : DockOrder.Recent });
    }

    public void TogglePinPanelOpen()
    {
        var pinned = !_state.Settings.PinPanelOpen;
        if (Save(_state with { Settings = _state.Settings with { PinPanelOpen = pinned } }))
            SetStatus(pinned ? "已固定启动台：切到其他窗口时会退到它们后面" : "已取消固定启动台");
    }

    public bool UpdateSettings(DockSettings next, string status, bool verifyHotkey = false)
    {
        var oldHide = Settings.HideDesktopIcons;
        var toggleIcons = _started && next.HideDesktopIcons != oldHide;
        if (toggleIcons && !TrySetDesktopIcons(next.HideDesktopIcons, out var error))
        {
            SetStatus(error!);
            return false;
        }
        bool Persist() => Save(_state with { Settings = next }, notify: false);
        string? warning = null;
        var checkHotkey = verifyHotkey || next.Hotkey != _state.Settings.Hotkey;
        var saved = checkHotkey ? _hotkey.TryRegister(next.Hotkey, out warning, Persist) : Persist();
        if (!saved)
        {
            if (toggleIcons) TrySetDesktopIcons(oldHide, out _);
            if (warning is not null)
                SetStatus(warning);
            return false;
        }

        _preview = null;
        SystemTheme.Use(next);
        Changed?.Invoke(this, EventArgs.Empty);
        if (_started) _layer.Update();
        SetStatus(status);
        return true;
    }

    internal bool SetWindowPlacement(bool fullscreen, WindowPlacement? bounds) =>
        Save(_state with { Settings = _state.Settings with { PanelFullscreen = fullscreen, PanelBounds = bounds } }, notify: false);

    internal void UpdateDockForPanel()
    {
        if (!_started) return;
        if (_state.Settings.PanelFullscreen || _state.Settings.DockMode == DockDisplayMode.AlwaysOnTop)
            _layer.BringToTop();
        else
            _layer.Update();
    }

    internal GitHubUpdates Updates { get; } = new();
    internal event Action<VerifiedInstaller>? InstallRequested;

    public void OpenSettings(bool updates = false)
    {
        if (_disposed || Panel.DialogDepth != 0)
            return;

        var dialog = new SettingsDialog(this) { Owner = VisiblePanel() };
        if (dialog.Owner is null)
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (updates) dialog.ShowUpdatePage();
        if (WithDialog(dialog.ShowDialog) == true && !_disposed && dialog.InstallOnClose is { } installer)
            InstallRequested?.Invoke(installer);
    }

    public void ShowPanel(bool pinnedFirst = false)
    {
        if (_disposed || Panel.DialogDepth != 0)
            return;

        MenuLifetime.Dismiss();
        Panel.PrepareToShow(pinnedFirst);
        Panel.BringToFront();
        Panel.FocusSearch();
        _layer.Update();
        if (_layer.LastError is { } notice && Status.Length == 0)
            SetStatus(notice);

        if (!_loading && (_catalog.Length == 0 || _catalogDirty || (DateTime.UtcNow - _lastScanUtc) > TimeSpan.FromSeconds(60)))
            _ = RefreshAsync(silentIfUnchanged: true);
    }

    public void TogglePanel()
    {
        if (Panel.DialogDepth != 0 || _launchGroup) return;
        if (Panel.IsVisible && (Panel.IsActive || Panel.Topmost))
            Panel.HideAnimated();
        else
            ShowPanel();
    }

    internal static string DockStyleLabel(DockLook style) => style switch
    {
        DockLook.Light => "浅色玻璃",
        DockLook.Dark => "深色玻璃",
        DockLook.Transparent => "完全透明",
        _ => "跟随主题"
    };

    public void AddDockStyles(ContextMenu menu)
    {
        var options = CreateMenuItem("底栏外观", "\uE790");
        foreach (var style in Enum.GetValues<DockLook>())
        {
            var item = AddMenuItem(options, DockStyleLabel(style), () =>
            {
                if (Panel.DialogDepth == 0)
                    UpdateSettings(Settings with { DockStyle = style }, $"底栏外观已设为{DockStyleLabel(style)}");
            });
            item.IsCheckable = true;
            item.IsChecked = Settings.DockStyle == style;
        }
        options.IsEnabled = Panel.DialogDepth == 0;
        menu.Items.Add(options);
    }

    public void FillDockMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        AddMenuItem(menu, "打开应用管理器", () => ShowPanel(), "\uE8A7");
        var places = CreateMenuItem("系统位置", "\uE7F4");
        foreach (var card in Cards(LauncherScope.SystemPlaces, null, "").OfType<AppCard>())
            AddMenuItem(places, card.Name, () => _ = LaunchAsync(card), card.FallbackGlyph);
        if (places.HasItems) menu.Items.Add(places);
        var spaces = CreateMenuItem("工作空间", "\uE8A9");
        FillWorkspaceMenu(spaces);
        menu.Items.Add(spaces);
        AddDockStyles(menu);
        menu.Items.Add(new Separator());
        var alwaysOnTop = _state.Settings.DockMode == DockDisplayMode.AlwaysOnTop;
        var pinModeItem = AddMenuItem(menu, "始终固定显示（仅全屏隐藏）", () =>
            UpdateSettings(_state.Settings with { DockMode = DockDisplayMode.AlwaysOnTop }, "底栏已设为始终固定显示"));
        pinModeItem.IsCheckable = true;
        pinModeItem.IsChecked = alwaysOnTop;

        var desktopModeItem = AddMenuItem(menu, "仅贴附桌面层显示", () =>
            UpdateSettings(_state.Settings with { DockMode = DockDisplayMode.DesktopOnly }, "底栏已设为仅贴附桌面层"));
        desktopModeItem.IsCheckable = true;
        desktopModeItem.IsChecked = !alwaysOnTop;

        menu.Items.Add(new Separator());
        AddMenuItem(menu, "刷新应用列表与图标", () => _ = RefreshAsync(report: true), "\uE72C");
        AddMenuItem(menu, "设置…", () => OpenSettings(), "\uE713");
    }

    public async Task LaunchAsync(AppCard card)
    {
        if (_disposed || IsHidden(card.App.Key) || !_launching.Add(card.App.Key))
            return;

        try
        {
            var app = card.App;
            var recipe = app.Kind == EntryKind.Application ? Preference(app).Script : null;
            IReadOnlyDictionary<string, string?>? variables = null;
            if (recipe is { Enabled: true })
            {
                SetStatus($"正在执行「{card.Name}」的启动脚本…");
                var result = await RunStartupScriptAsync(app.Key, recipe);
                if (_disposed)
                    return;

                if (!result.Success)
                {
                    SetStatus($"「{card.Name}」的启动脚本失败");
                    if (!recipe.ContinueOnFailure && !ConfirmFailure(card.Name, result.Details))
                        return;
                }
                variables = result.Environment;
            }

            await _launch(app, variables);
            if (_disposed)
                return;

            var count = _state.Usage.TryGetValue(app.Key, out var usage) ? usage.Count : 0;
            var next = new Dictionary<string, AppUsage>(_state.Usage)
            {
                [app.Key] = new(count < long.MaxValue ? count + 1 : count, DateTimeOffset.UtcNow)
            };
            if (Save(_state with { Usage = next }) && PinPanelOpen && Panel.IsVisible)
                SetStatus($"已打开「{card.Name}」");
            if (Panel.IsVisible && !PinPanelOpen && !_launchGroup)
                Panel.HideAnimated();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidOperationException or ArgumentException or COMException)
        {
            SetStatus($"无法启动「{card.Name}」。{exception.Message}");
            ShowResult(Status, "启动失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _launching.Remove(card.App.Key);
        }
    }

    private async Task<ScriptResult> RunStartupScriptAsync(string appKey, ScriptSettings recipe)
    {
        try { return await AppLauncher.RunScriptAsync(_store.PrepareScript(appKey, recipe)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(false, $"无法写入启动脚本。{exception.Message}");
        }
    }

    private bool ConfirmFailure(string app, string details)
    {
        var dialog = new ScriptFailureDialog(app, details) { Owner = VisiblePanel() };
        return WithDialog(() => dialog.ShowDialog() == true);
    }

    public bool TryGetCachedIcon(AppCard card, out BitmapSource? bitmap) =>
        _icons.TryGetCached(card.App.IconPath, out bitmap);

    public async Task<BitmapSource?> IconAsync(AppCard card)
    {
        try { return await _icons.GetAsync(card.App.IconPath).ConfigureAwait(false); }
        catch (Exception exception) when (exception is ExternalException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public bool ChoosePortableApps()
    {
        var dialog = new OpenFileDialog
        {
            Title = "收藏文件或添加应用",
            Filter = "所有文件 (*.*)|*.*|应用程序和快捷方式 (*.exe;*.lnk;*.url)|*.exe;*.lnk;*.url",
            Multiselect = true, CheckFileExists = true, DereferenceLinks = false
        };
        if (WithDialog(() => VisiblePanel() is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog()) != true)
            return false;

        AddPortableApps(dialog.FileNames);
        return true;
    }

    public void AddPortableApps(string[] paths)
    {
        var existing = _state.Manual.Where(app => app.Kind != EntryKind.Website)
            .Select(app => app.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = new List<ManualApp>();
        var skipped = 0;
        foreach (var path in paths)
        {
            var directory = Directory.Exists(path);
            if (!Path.IsPathFullyQualified(path) || (!directory && !File.Exists(path)))
            {
                skipped++;
                continue;
            }

            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!existing.Add(source))
            {
                skipped++;
                continue;
            }
            var kind = directory ? EntryKind.Directory : DockStore.SupportedPath(source) ? EntryKind.Application : EntryKind.Document;
            var name = kind == EntryKind.Application ? Path.GetFileNameWithoutExtension(source) : Path.GetFileName(source);
            var app = new ManualApp(Guid.NewGuid(), string.IsNullOrWhiteSpace(name) ? source : name, source, Kind: kind);
            try
            {
                _store.CopyShortcut(app);
                additions.Add(app);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _store.DiscardShortcut(app);
                skipped++;
            }
        }
        if (additions.Count > 0 && !Save(_state with { Manual = [.. _state.Manual, .. additions] }))
        {
            foreach (var app in additions)
                _store.DiscardShortcut(app);
            return;
        }

        SetStatus(skipped == 0 ? $"已收藏 {additions.Count} 项" : $"已收藏 {additions.Count} 项，跳过 {skipped} 项");
        _ = RefreshAsync();
    }

    public void MovePin(string source, string target)
    {
        if (source == target || !_state.Pinned.Contains(source))
            return;
        var pins = _state.Pinned.ToList();
        var index = pins.IndexOf(target);
        if (index < 0)
            return;
        pins.Remove(source);
        pins.Insert(index, source);
        Save(_state with { Pinned = pins.ToArray() });
    }

    public bool PinApp(string appKey, string? targetPinKey = null, bool after = false)
    {
        if (appKey == targetPinKey || IsFolderKey(appKey) || IsHidden(appKey)
            || _catalog.FirstOrDefault(app => app.Key == appKey) is not { } app)
            return false;

        var pins = _state.Pinned.Where(k => k != appKey).ToList();
        var insertAt = targetPinKey is null ? pins.Count : pins.IndexOf(targetPinKey);
        if (insertAt < 0) return false;
        pins.Insert(targetPinKey is not null && after ? insertAt + 1 : insertAt, appKey);
        if (pins.SequenceEqual(_state.Pinned)) return false;

        if (!Save(_state with { Pinned = pins.ToArray() }))
            return false;

        SetStatus($"已将「{Card(app).Name}」放到底栏左侧");
        return true;
    }

    public void FillMenu(ContextMenu menu, AppCard card)
    {
        var app = card.App;
        var pinned = _state.Pinned.Contains(app.Key);
        menu.Items.Clear();
        AddMenuItem(menu, app.Kind == EntryKind.Directory ? "在资源管理器中打开" : "打开", () => _ = LaunchAsync(card), "\uE8A7");
        AddFileActions(menu, card);
        AddMenuItem(menu, pinned ? "取消固定" : "固定到底栏左侧", () =>
        {
            var pins = pinned ? _state.Pinned.Where(key => key != app.Key).ToArray() : [.. _state.Pinned, app.Key];
            if (Save(_state with { Pinned = pins }))
                SetStatus(pinned ? $"已取消固定「{card.Name}」" : $"已固定「{card.Name}」");
        }, pinned ? "\uE77A" : "\uE718");
        if (pinned)
        {
            var index = Array.IndexOf(_state.Pinned, app.Key);
            if (index > 0)
            {
                var prior = _state.Pinned[index - 1];
                AddMenuItem(menu, "向左移动", () => MovePin(app.Key, prior), "\uE76B");
            }
            if (index >= 0 && index < _state.Pinned.Length - 1)
            {
                var next = _state.Pinned[index + 1];
                AddMenuItem(menu, "向右移动", () => MovePin(app.Key, next), "\uE76C");
            }
        }
        menu.Items.Add(new Separator());
        AddMenuItem(menu, app.IsFileItem ? "修改显示名称…" : "重命名…", () => Rename(card), "\uE8AC");
        var sourcePath = app.SourcePath;
        var filePath = app.LocationPath;
        if (filePath is not null)
            AddMenuItem(menu, "复制文件路径", () => CopyPath(filePath), "\uE8C8");
        if (app.Kind == EntryKind.Website)
            AddMenuItem(menu, "复制网址", () => CopyPath(app.LaunchPath), "\uE8C8");
        if (app.Kind == EntryKind.Application && sourcePath is not null && sourcePath != filePath && DockStore.IsAnyShortcut(sourcePath) && File.Exists(sourcePath))
            AddMenuItem(menu, "复制快捷方式路径", () => CopyPath(sourcePath), "\uE71B");
        if (filePath is not null)
            AddMenuItem(menu, "打开文件位置", () => TryShellAction(() => WindowsApps.ShowFile(filePath), "文件位置"), "\uE838");

        if (app.Kind == EntryKind.Application)
            AddMenuItem(menu, "启动前脚本…", () => EditScript(card), "\uE943");
        var categories = CreateMenuItem("标签分类", "\uE8EC");
        foreach (var tab in _state.Tabs)
        {
            var membership = AddMenuItem(categories, tab.Name, () => ToggleTabMembership(tab.Id, app.Key));
            membership.IsCheckable = true;
            membership.IsChecked = tab.AppKeys.Contains(app.Key, StringComparer.Ordinal);
        }
        if (_state.Tabs.Length > 0)
            categories.Items.Add(new Separator());
        AddMenuItem(categories, "新建标签…", () => EditTab(null, app.Key), "\uE710");
        menu.Items.Add(categories);

        if (FolderOf(app.Key) is not null)
            AddMenuItem(menu, "移出文件夹", () => MoveToGrid(app.Key), "\uE8D9");

        menu.Items.Add(new Separator());
        if (app is { Kind: EntryKind.Application, IsMissing: false, Uninstall: { } option })
        {
            if (option.Direct)
            {
                var uninstall = AddMenuItem(menu, "卸载…", () => _ = UninstallAsync(card, option), "\uE7B8");
                uninstall.IsEnabled = !_uninstalling.Contains(option) && Panel.DialogDepth == 0;
                uninstall.ToolTip = option.PackageId == null ? $"启动「{option.Name}」的卸载程序" : $"调用「{option.Name}」的系统卸载操作";
            }
            else
                AddMenuItem(menu, "在 Windows 中管理…", () => TryShellAction(WindowsApps.OpenUninstallSettings, "Windows 应用设置"), "\uE713")
                    .ToolTip = "无法确认唯一的交互式卸载程序，可手动管理已安装的应用";
        }
        if (app.ManualId is Guid id)
            AddMenuItem(menu, "从所有空间移除收藏…", () => RemovePortableApp(id, card), "\uE738");
        if (RecycleItem.Source(app, _store.DesktopPath) is { } source)
        {
            var recycle = AddMenuItem(menu, DockStore.IsAnyShortcut(source) ? "将桌面快捷方式移入回收站…" : "移入回收站…",
                () => _ = RecycleAsync([app.Key]), "\uE74D");
            recycle.IsEnabled = !Archiving;
            recycle.SetResourceReference(Control.ForegroundProperty, "MenuDanger");
        }
        AddMenuItem(menu, "在当前空间隐藏", () => HideApp(card), "\uED1A");
    }

    private void Rename(AppCard card)
    {
        var dialog = new NameDialog("重命名应用", card.Name, 80, null) { Owner = VisiblePanel() };
        if (WithDialog(dialog.ShowDialog) == true)
        {
            var pref = Preference(card.App);
            UpdatePreference(card.App, pref with { Alias = dialog.Value == card.App.Name ? null : dialog.Value });
        }
    }

    private void CopyPath(string path)
    {
        try
        {
            Clipboard.SetText(path);
            SetStatus("已复制到剪贴板");
        }
        catch (ExternalException)
        {
            SetStatus("剪贴板正忙，请重试");
        }
    }

    private void EditScript(AppCard card)
    {
        var pref = Preference(card.App);
        var dialog = new ScriptDialog(card.Name, pref.Script, card.App.Executable is not null) { Owner = VisiblePanel() };
        if (WithDialog(dialog.ShowDialog) == true)
            UpdatePreference(card.App, pref with { Script = dialog.Value });
    }

    public Guid? AddTab() => EditTab(null);

    public bool FillTabMenu(ContextMenu menu, Guid tabId)
    {
        if (_state.Tabs.FirstOrDefault(tab => tab.Id == tabId) is not { } tab)
            return false;

        AddMenuItem(menu, "重命名标签…", () => EditTab(tab), "\uE8AC");
        AddMenuItem(menu, "删除标签…", () =>
        {
            var confirmation = $"确定删除「{tab.Name}」标签？其中的应用仍可从「全部」打开。";
            if (ShowResult(confirmation, "删除标签", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK
                && Save(_state with { Tabs = _state.Tabs.Where(current => current.Id != tabId).ToArray() }))
                SetStatus($"已删除标签「{tab.Name}」");
        }, "\uE74D");
        return true;
    }

    private Guid? EditTab(DockTab? tab, string? appKey = null)
    {
        var owner = VisiblePanel();
        var dialog = new NameDialog(tab is null ? "新建标签" : "重命名标签", tab?.Name ?? "", 32, name => CheckTabName(name, tab?.Id))
        {
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        if (WithDialog(dialog.ShowDialog) != true)
            return null;

        var updated = tab is null ? new DockTab(Guid.NewGuid(), dialog.Value, appKey is null ? [] : [appKey])
            : tab with { Name = dialog.Value };
        var tabs = tab is null ? [.. _state.Tabs, updated] : _state.Tabs.Select(current => current.Id == updated.Id ? updated : current).ToArray();
        if (!Save(_state with { Tabs = tabs }))
            return null;

        SetStatus(tab is null ? $"已新建标签「{updated.Name}」" : $"已重命名标签「{updated.Name}」");
        return updated.Id;
    }

    private void ToggleTabMembership(Guid tabId, string appKey)
    {
        if (_state.Tabs.FirstOrDefault(tab => tab.Id == tabId) is not { } tab)
            return;

        var contained = tab.AppKeys.Contains(appKey, StringComparer.Ordinal);
        string[] keys = contained ? tab.AppKeys.Where(key => key != appKey).ToArray() : [.. tab.AppKeys, appKey];
        var tabs = _state.Tabs.Select(current => current.Id == tabId ? current with { AppKeys = keys } : current).ToArray();
        if (Save(_state with { Tabs = tabs }))
            SetStatus(contained ? $"已从「{tab.Name}」移出应用" : $"已将应用加入「{tab.Name}」");
    }

    private async Task UninstallAsync(AppCard card, UninstallOption option)
    {
        if (_disposed || !option.Direct || Panel.DialogDepth != 0 || !_uninstalling.Add(option)) return;
        try
        {
            TryGetCachedIcon(card, out var icon);
            var dialog = new UninstallDialog(card, option, icon) { Owner = VisiblePanel() };
            if (dialog.Owner == null) dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (WithDialog(dialog.ShowDialog) != true || _disposed) return;
            if (!PinPanelOpen) Panel.HideAnimated();
            using var process = await AppCatalog.OnShellThread(() => AppCatalog.StartUninstall(card.App, option));
            if (_disposed) return;
            SetStatus($"已请求卸载「{option.Name}」");
            _catalogDirty = true;
            if (process != null)
            {
                // A launcher may exit immediately or hand off to an elevated helper.
                try { await process.WaitForExitAsync(); }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
            }
            await Task.Delay(1200);
            if (!_disposed) await RefreshAsync(silentIfUnchanged: true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            if (!_disposed) SetStatus("已取消卸载");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or COMException or System.Security.SecurityException)
        {
            if (_disposed) return;
            ShowResult($"无法启动「{option.Name}」的卸载程序。\n\n{ex.Message}", "卸载应用", MessageBoxButton.OK, MessageBoxImage.Warning);
            _ = RefreshAsync(silentIfUnchanged: true);
        }
        finally { _uninstalling.Remove(option); }
    }

    private void RemovePortableApp(Guid id, AppCard card)
    {
        if (ShowResult($"从所有工作空间移除「{card.Name}」的收藏？磁盘文件会保留，自动收录的应用仍可在应用库中找到。",
            "移除收藏", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var app = _state.Manual.FirstOrDefault(item => item.Id == id);
        if (app is not null && RemoveFavorite(id, card.App))
        {
            _store.DiscardShortcut(app);
            SetStatus($"已移出手动入口「{card.Name}」");
            _ = RefreshAsync();
        }
    }

    private void TryShellAction(Action action, string label)
    {
        try { action(); }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException or COMException or UnauthorizedAccessException)
        {
            ShowResult($"无法打开{label}。{exception.Message}", "桌面收纳", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static MenuItem AddMenuItem(ItemsControl menu, string name, Action command, string? symbol = null)
    {
        var item = CreateMenuItem(name, symbol);
        item.Click += (_, _) => command();
        menu.Items.Add(item);
        return item;
    }

    private static MenuItem CreateMenuItem(string name, string? symbol)
    {
        var item = new MenuItem { Header = new TextBlock { Text = name } };
        if (symbol is not null)
        {
            var icon = new TextBlock { Text = symbol, FontSize = 16 };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            item.Icon = icon;
        }
        AutomationProperties.SetName(item, name);
        return item;
    }

    private MessageBoxResult ShowResult(string message, string title, MessageBoxButton buttons, MessageBoxImage icon) =>
        WithDialog(() => VisiblePanel() is { } owner ? MessageBox.Show(owner, message, title, buttons, icon)
            : MessageBox.Show(message, title, buttons, icon));

    private Window? VisiblePanel() => Panel.DialogOwner;

    private T WithDialog<T>(Func<T> display)
    {
        Panel.DialogDepth++;
        try
        {
            MenuLifetime.Dismiss();
            return display();
        }
        finally { Panel.DialogDepth--; }
    }

    private AppPreference Preference(CatalogApp app) => _state.Preferences.TryGetValue(app.Key, out var pref) ? pref : new();

    private AppCard Card(CatalogApp app) => Card(app, _state.Pinned.Contains(app.Key));

    private AppCard Card(CatalogApp app, bool pinned)
    {
        var pref = Preference(app);
        return new(app, pref.Alias ?? app.Name, pinned, app.Kind == EntryKind.Application && pref.Script is { Enabled: true }, _iconVersion);
    }

    private void UpdatePreference(CatalogApp app, AppPreference pref)
    {
        var updated = new Dictionary<string, AppPreference>(_state.Preferences);
        if (pref.Alias is null && pref.Script is null)
            updated.Remove(app.Key);
        else
            updated[app.Key] = pref;

        if (Save(_state with { Preferences = updated }))
        {
            if (pref.Script is null || (pref.Script.Content is not null && string.IsNullOrWhiteSpace(pref.Script.Content)))
                _store.DeleteScript(app.Key);
            _store.PruneScripts(updated.Where(p => p.Value.Script is { Content.Length: > 0 }).Select(p => p.Key));
            SetStatus("已保存应用设置");
        }
    }

    private bool Save(DockState next, bool notify = true, bool trackUndo = true)
    {
        try
        {
            _store.Save(next, _backupBeforeNextSave);
            _backupBeforeNextSave = false;
            if (_state.WorkspaceId != next.WorkspaceId)
                _undo.Clear();
            else if (trackUndo && !_undoing && _state.HasLayoutChange(next))
            {
                _undo.Add(_state.Snapshot());
                if (_undo.Count > 30) _undo.RemoveAt(0);
            }
            _state = next;
            InvalidateViews();
            if (notify)
                Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus($"保存失败。{exception.Message}");
            return false;
        }
    }

    private void SetStatus(string message)
    {
        Status = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        TrySetDesktopIcons(false, out _);
        MenuLifetime.Dismiss();
        _watchDebounce.Stop();
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        _watchers.Clear();
        foreach (var shortcut in _workspaceHotkeys.Values) shortcut.Dispose();
        _hotkey.Dispose();
        _icons.Dispose();
        _layer.Dispose();
        Panel.AllowClose = true;
        Panel.Close();
    }
}
