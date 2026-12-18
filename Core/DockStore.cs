using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DesktopOrganizer.Core;

internal enum Appearance { Dark, Light, System }
internal enum DockLook { FollowTheme, Light, Dark, Transparent }
internal enum GridDensity { Comfortable, Compact, Spacious }
internal enum EntryKind { Application, Document, Directory, Website, SystemPlace }
internal enum DockOrder { Recent, Frequent }
internal enum DockDisplayMode { AlwaysOnTop, DesktopOnly }

internal sealed record ScriptSettings(string Path, string[] Arguments, bool Enabled, bool UseEnvironment,
    bool ContinueOnFailure, int TimeoutSeconds, string? Content = null);
internal sealed record AppPreference(string? Alias = null, ScriptSettings? Script = null);
internal sealed record AppUsage(long Count, DateTimeOffset LastUsed);
internal sealed record ManualApp(Guid Id, string Name, string SourcePath, bool LegacyCopy = false, EntryKind Kind = EntryKind.Application);
internal sealed record DockTab(Guid Id, string Name, string[] AppKeys);
internal sealed record DockFolder(Guid Id, string Name, string[] AppKeys);
internal sealed record WindowPlacement(double Left, double Top, double Width, double Height);

internal sealed record DockSettings
{
    public Appearance Theme { get; init; } = Appearance.Dark;
    public GridDensity Density { get; init; }
    public DockLook DockStyle { get; init; }
    // Accept 2.4.0's transparency flag and preserve it for older readers.
    public bool ClearDock
    {
        get => DockStyle == DockLook.Transparent;
        init { if (value) DockStyle = DockLook.Transparent; }
    }
    public bool DockWave { get; init; } = true;
    public bool RunningDots { get; init; } = true;
    public bool HideDesktopIcons { get; init; }
    public bool CheckForUpdates { get; init; } = true;
    public bool Motion { get; init; } = true;
    public string Hotkey { get; init; } = "Alt+Space";
    public int MaxPinned { get; init; } = 8;
    public int MaxRecent { get; init; } = 3;
    public bool PinPanelOpen { get; init; }
    public string? Monitor { get; init; }
    public WindowPlacement? PanelBounds { get; init; }
    public bool PanelFullscreen { get; init; } = true;
    public DockDisplayMode DockMode { get; init; } = DockDisplayMode.AlwaysOnTop;
}

internal sealed partial record DockState(
    string[] Pinned,
    Dictionary<string, AppPreference> Preferences,
    Dictionary<string, AppUsage> Usage,
    ManualApp[] Manual,
    DockOrder Order,
    bool Initialized)
{
    public Guid WorkspaceId { get; init; }
    public string WorkspaceName { get; init; } = "默认空间";
    public string WorkspaceHotkey { get; init; } = "";
    public Workspace[] OtherWorkspaces { get; init; } = [];
    public DockTab[] Tabs { get; init; } = [];
    public DockFolder[] Folders { get; init; } = [];
    public string[] HiddenApps { get; init; } = [];
    public string[] LayoutOrder { get; init; } = [];
    public DockSettings Settings { get; init; } = new();

    public static DockState Empty() => new([], new(), new(), [], DockOrder.Recent, false);
}

internal sealed class DockStore(string directory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static readonly Encoding ScriptEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    private bool _upgradeBackup;
    internal string DesktopPath { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public string DirectoryPath => Path.GetDirectoryName(_configuration)!;
    private readonly string _configuration = Path.Combine(directory, "dock.json");
    private readonly string _copies = Path.Combine(directory, "dock-shortcuts");
    private readonly string _scripts = Path.Combine(directory, "dock-scripts");

    public (DockState State, string? Notice) Load()
    {
        if (!File.Exists(_configuration))
            return (ReadLegacy(), null);

        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(_configuration));
            var state = json.Deserialize<DockState>(JsonOptions);
            if (state is not null && Valid(state))
            {
                _upgradeBackup = !json.RootElement.TryGetProperty(nameof(DockState.WorkspaceId), out _);
                return (state, null);
            }
        }
        catch (JsonException)
        {
            // Back up unreadable settings before proceeding.
        }

        var backup = $"{_configuration}.{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak";
        File.Move(_configuration, backup);
        return (ReadLegacy(), $"配置文件已备份到 {backup}");
    }

    public void Save(DockState state, bool backUpPrevious = false)
    {
        Directory.CreateDirectory(directory);
        var reason = _upgradeBackup ? "2.4" : "app-merge";
        var backup = (_upgradeBackup || backUpPrevious) && File.Exists(_configuration)
            ? Path.Combine(directory, $"dock.before-{reason}-{Guid.NewGuid():N}.json") : null;
        WriteAtomically(_configuration, stream => JsonSerializer.Serialize(stream, state, JsonOptions), backup);
        _upgradeBackup = false;
    }

    public ScriptSettings PrepareScript(string appKey, ScriptSettings settings)
    {
        if (settings.Content is not { } content)
            return settings;

        Directory.CreateDirectory(_scripts);
        var path = ManagedScriptPath(appKey);
        WriteAtomically(path, stream =>
        {
            using var writer = new StreamWriter(stream, ScriptEncoding, leaveOpen: true);
            writer.Write(content);
        });
        return settings with { Path = path };
    }

    public void DeleteScript(string appKey) => TryDelete(ManagedScriptPath(appKey));

    public void PruneScripts(IEnumerable<string> activeAppKeys)
    {
        if (!Directory.Exists(_scripts))
            return;

        var keep = activeAppKeys.Select(ManagedScriptFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_scripts, "*.ps1"))
            {
                if (!keep.Contains(Path.GetFileName(file)))
                    TryDelete(file);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string ManagedScriptPath(string appKey) => Path.Combine(_scripts, ManagedScriptFileName(appKey));
    private static string ManagedScriptFileName(string appKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(appKey))) + ".ps1";

    internal static void WriteAtomically(string path, Action<FileStream> write, string? backup = null)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"dock-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            if (backup is null)
                File.Move(temporary, path, overwrite: true);
            else
                File.Replace(temporary, path, backup);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    public string LaunchPath(ManualApp app)
    {
        if (app.Kind == EntryKind.Application && IsAnyShortcut(app.SourcePath))
        {
            var folder = app.LegacyCopy ? Path.Combine(directory, "shortcuts") : _copies;
            var ext = Path.GetExtension(app.SourcePath).ToLowerInvariant();
            var copy = Path.Combine(folder, $"{app.Id:N}{ext}");
            if (File.Exists(copy))
                return copy;
        }
        return app.SourcePath;
    }

    public void CopyShortcut(ManualApp app)
    {
        if (app.Kind == EntryKind.Application && IsAnyShortcut(app.SourcePath))
        {
            Directory.CreateDirectory(_copies);
            var ext = Path.GetExtension(app.SourcePath).ToLowerInvariant();
            File.Copy(app.SourcePath, Path.Combine(_copies, $"{app.Id:N}{ext}"), overwrite: true);
        }
    }

    public void DiscardShortcut(ManualApp app)
    {
        if (!app.LegacyCopy && app.Kind == EntryKind.Application && IsAnyShortcut(app.SourcePath))
        {
            var ext = Path.GetExtension(app.SourcePath).ToLowerInvariant();
            TryDelete(Path.Combine(_copies, $"{app.Id:N}{ext}"));
        }
    }

    public static bool IsShortcut(string path) => Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase);
    public static bool IsInternetShortcut(string path) => Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase);
    public static bool IsAnyShortcut(string path) => IsShortcut(path) || IsInternetShortcut(path);
    public static bool IsExecutable(string path) => Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);
    public static bool IsPowerShellScript(string path) => Path.GetExtension(path).Equals(".ps1", StringComparison.OrdinalIgnoreCase);
    public static bool SupportedPath(string path) => IsAnyShortcut(path) || IsExecutable(path);

    private DockState ReadLegacy()
    {
        var legacy = Path.Combine(directory, "panel.json");
        try
        {
            if (File.Exists(legacy))
            {
                var parsed = JsonSerializer.Deserialize<LegacyPanel>(File.ReadAllText(legacy), JsonOptions);
                var items = (parsed?.Entries ?? []).Where(ValidManual).DistinctBy(item => item.Id)
                    .Select(item => item with { LegacyCopy = true }).ToArray();
                return DockState.Empty() with { Manual = items };
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // A valid older profile is optional.
        }

        return DockState.Empty();
    }

    private static bool Valid(DockState state) =>
        state.OtherWorkspaces is not null && state.OtherWorkspaces.All(space => space is not null)
        && state.OtherWorkspaces.Append(state.Snapshot()).DistinctBy(space => space.Id).Count() == state.OtherWorkspaces.Length + 1
        && state.OtherWorkspaces.Append(state.Snapshot()).All(space =>
            !string.IsNullOrWhiteSpace(space.Name) && space.Hotkey is not null && ValidProfile(state.Apply(space)))
        && Enum.IsDefined(state.Settings.Theme) && Enum.IsDefined(state.Settings.Density)
        && Enum.IsDefined(state.Settings.DockStyle);

    private static bool ValidProfile(DockState state) =>
        state.Pinned is not null && state.Pinned.All(id => !string.IsNullOrWhiteSpace(id))
        && state.Preferences is not null && state.Preferences.Values.All(pref => pref is not null
            && (pref.Script is null || (pref.Script.Path is not null && pref.Script.Arguments is not null
                && pref.Script.Arguments.All(argument => argument is not null))))
        && state.Usage is not null && state.Usage.Values.All(usage => usage is not null && usage.Count >= 0)
        && state.Manual is not null && state.Manual.All(ValidManual)
        && state.Manual.DistinctBy(item => item.Id).Count() == state.Manual.Length
        && state.Tabs is not null && state.Tabs.All(tab => tab is not null && tab.Id != Guid.Empty
            && !string.IsNullOrWhiteSpace(tab.Name) && tab.AppKeys is not null
            && tab.AppKeys.All(key => !string.IsNullOrWhiteSpace(key)))
        && state.Tabs.DistinctBy(tab => tab.Id).Count() == state.Tabs.Length
        && state.Folders is not null && state.Folders.All(folder => folder is not null && folder.Id != Guid.Empty
            && !string.IsNullOrWhiteSpace(folder.Name) && folder.AppKeys is { Length: > 0 }
            && folder.AppKeys.All(key => !string.IsNullOrWhiteSpace(key)))
        && state.Folders.DistinctBy(folder => folder.Id).Count() == state.Folders.Length
        && state.Folders.SelectMany(folder => folder.AppKeys).Distinct(StringComparer.Ordinal).Count()
            == state.Folders.Sum(folder => folder.AppKeys.Length)
        && state.HiddenApps is not null && state.HiddenApps.All(key => !string.IsNullOrWhiteSpace(key))
        && state.LayoutOrder is not null && state.LayoutOrder.All(key => !string.IsNullOrWhiteSpace(key))
        && state.Settings is not null && state.Settings.Hotkey is not null
        && Enum.IsDefined(state.Settings.DockMode)
        && state.Settings.MaxPinned is >= 1 and <= 16 && state.Settings.MaxRecent is >= 0 and <= 8
        && (state.Settings.PanelBounds is null
            || (double.IsFinite(state.Settings.PanelBounds.Left) && double.IsFinite(state.Settings.PanelBounds.Top)
                && double.IsFinite(state.Settings.PanelBounds.Width) && state.Settings.PanelBounds.Width >= 300
                && double.IsFinite(state.Settings.PanelBounds.Height) && state.Settings.PanelBounds.Height >= 240))
        && Enum.IsDefined(state.Order);

    private static bool ValidManual(ManualApp? item) => item is not null && item.Id != Guid.Empty
        && !string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.SourcePath)
        && Enum.IsDefined(item.Kind) && item.Kind != EntryKind.SystemPlace
        && (item.Kind == EntryKind.Website ? IsWebAddress(item.SourcePath)
            : Path.IsPathFullyQualified(item.SourcePath) && (item.Kind != EntryKind.Application || SupportedPath(item.SourcePath)));

    internal static bool IsWebAddress(string path) => Uri.TryCreate(path, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && !string.IsNullOrWhiteSpace(uri.Host) && uri.UserInfo.Length == 0;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record LegacyPanel(ManualApp[]? Entries);
}
