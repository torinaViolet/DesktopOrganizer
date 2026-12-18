using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CSharp.RuntimeBinder;

namespace DesktopOrganizer.Core;

internal sealed record ExecutableTarget(string Path, string Arguments, string WorkingDirectory);

internal readonly record struct AppRevision(long Source, long Target, string? Package);

internal sealed record CatalogApp(
    string Key, string Name, string LaunchPath, string? SourcePath, string? ShellId,
    ExecutableTarget? Executable, bool IsDesktop, Guid? ManualId, UninstallOption? Uninstall)
{
    public EntryKind Kind { get; init; }
    public string? Keywords { get; init; }
    public bool IsMissing { get; init; }
    public bool IsDesktopFile { get; init; }
    public AppRevision Revision { get; init; }
    public bool IsFileItem => Kind is EntryKind.Document or EntryKind.Directory || IsDesktopFile;
    public bool IsManual => ManualId is not null;
    public string IconPath => Kind == EntryKind.Website ? "" : ShellId is not null ? WindowsApps.AppsFolderPath(ShellId) : LaunchPath;
    public string? LocationPath => Kind is EntryKind.Website or EntryKind.SystemPlace ? null
        : Kind is EntryKind.Document or EntryKind.Directory ? LaunchPath : File.Exists(Executable?.Path) ? Executable!.Path
        : File.Exists(SourcePath) ? SourcePath : File.Exists(LaunchPath) ? LaunchPath : null;
}

internal readonly record struct CacheStats(bool Preview, int Links, int Packages, int Matches, bool Written);

internal sealed record CatalogSnapshot(CatalogApp[] Apps, Dictionary<string, string> KeyAliases, CacheStats Cache = default);

internal sealed record InitialCatalog(Task<CatalogApp[]> Preview, Task<CatalogSnapshot> Complete);

internal static partial class AppCatalog
{
    private static readonly HashSet<string> GenericRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        TrimSlash(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
        TrimSlash(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
        TrimSlash(Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
        TrimSlash(Environment.SystemDirectory),
        TrimSlash(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
        TrimSlash(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))
    };

    private static readonly string[] NonUninstallablePrefixes =
    [
        "Microsoft.Windows.Explorer",
        "windows.immersivecontrolpanel",
        "Microsoft.Windows.ShellExperienceHost",
        "Microsoft.Windows.Search"
    ];

    public static Task<CatalogSnapshot> ReadAsync(DockStore store, ManualApp[] manual, bool force = false) =>
        OnShellThread(() => Read(store, manual, null, force));

    internal static InitialCatalog BeginInitialRead(DockStore store, ManualApp[] manual, bool force = false)
    {
        var preview = new TaskCompletionSource<CatalogApp[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = OnShellThread(() =>
        {
            try { return Read(store, manual, preview.SetResult, force); }
            finally { preview.TrySetCanceled(); }
        });
        return new(preview.Task, complete);
    }

    public static Task<T> OnShellThread<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(action()); }
            catch (Exception exception) { result.SetException(exception); }
        }) { IsBackground = true, Name = "DesktopOrganizer.WindowsShell" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static CatalogSnapshot Read(DockStore store, ManualApp[] manual, Action<CatalogApp[]>? previewReady, bool force)
    {
        var apps = new Dictionary<string, CatalogApp>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var cache = new CatalogCache(store, manual, force);
        var desktop = DesktopFiles.Entries(store.DesktopPath);
        var fromCache = previewReady is not null && cache.CanPreview;
        if (fromCache) previewReady!(cache.Preview(manual, desktop));
        bool shellComplete;
        object? wscript = CreateCom("WScript.Shell");
        try
        {
            // Parse shortcuts once. The desktop is usable while AppsFolder, Start Menu and
            // uninstall metadata are still being enumerated on this same STA.
            var local = new List<CatalogApp>();
            foreach (var item in manual)
                local.Add(item.Kind == EntryKind.Application
                    ? FileApp(item.SourcePath, store.LaunchPath(item), false, wscript, item, cache)
                    : Favorite(item));

            var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            var files = string.Equals(common, store.DesktopPath, StringComparison.OrdinalIgnoreCase)
                ? desktop : desktop.Concat(DesktopFiles.Entries(common));
            foreach (var file in files.Where(path => DockStore.SupportedPath(path) && File.Exists(path)))
                local.Add(FileApp(file, file, true, wscript, cache: cache));

            if (previewReady is not null && !fromCache)
            {
                var preview = new Dictionary<string, CatalogApp>(StringComparer.Ordinal);
                var temporaryAliases = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in local) Add(preview, item);
                SystemPlaces.AddTo(preview, temporaryAliases);
                IncludeDesktopFiles(desktop, preview, temporaryAliases);
                previewReady(preview.Values.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
            }

            var shellApps = ReadShellApps(cache, out shellComplete);
            if (!shellComplete && shellApps.Count == 0 && cache.CanPreview)
                throw new IOException("Windows 应用库暂时不可用，已保留上次的应用列表。");
            var links = shellApps.Where(app => app.SourcePath is not null && app.Executable is not null)
                .ToLookup(app => app.SourcePath!, StringComparer.OrdinalIgnoreCase);
            void AddFile(CatalogApp file)
            {
                // Advertised MSI shortcuts can report their cached icon executable as their target.
                var shell = links[file.SourcePath!].FirstOrDefault(app =>
                    string.Equals(app.Executable!.Arguments.Trim(), file.Executable?.Arguments.Trim() ?? "", StringComparison.Ordinal));
                if (shell is not null && file.Key != shell.Key && (!file.IsManual || file.Executable is null
                    || file.Executable.Path.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer") + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    aliases[file.Key] = shell.Key;
                    file = file with { Key = shell.Key, Executable = shell.Executable };
                }
                Add(apps, file);
            }
            foreach (var item in local)
            {
                if (item.Kind == EntryKind.Application) AddFile(item);
                else Add(apps, item);
            }

            foreach (var item in shellApps)
                Add(apps, item);

            foreach (var shortcut in WindowsApps.ReadStartMenu())
                AddFile(FileApp(shortcut.Path, shortcut.Path, false, wscript, cache: cache));
        }
        finally
        {
            ReleaseCom(wscript);
        }

        SystemPlaces.AddTo(apps, aliases);
        MergeInstallations(apps, aliases);
        IncludeDesktopFiles(desktop, apps, aliases);
        var installed = ReadUninstallIndex();
        var registryHash = installed.Fingerprint();
        // Match the final launch target, never a discarded duplicate or an MSI shortcut's icon.
        var catalog = apps.Values.Select(cache.WithRevision)
            .Select(app => app.Kind == EntryKind.Application && !app.IsMissing && app.ShellId?.Contains('!') != true
                ? cache.Match(app, installed, registryHash) : app)
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var written = shellComplete && wscript is not null && cache.Save(catalog, registryHash);
        return new(catalog, aliases, new(fromCache, cache.LinksReused, cache.PackagesReused, cache.MatchesReused, written));
    }

    internal static CatalogApp Favorite(ManualApp item)
    {
        var missing = item.Kind switch
        {
            EntryKind.Document => !File.Exists(item.SourcePath),
            EntryKind.Directory => !Directory.Exists(item.SourcePath),
            _ => false
        };
        return new($"favorite:{item.Id:N}", item.Name, item.SourcePath, item.SourcePath, null, null, false, item.Id, null)
            { Kind = item.Kind, IsMissing = missing };
    }

    internal static string DesktopKey(string path) => "desktop:" + Hash(path.ToUpperInvariant());

    internal static CatalogApp ArchivedItem(ManualApp item) => item.Kind == EntryKind.Application
        ? FileApp(item.SourcePath, item.SourcePath, false, null, item) : Favorite(item);

    internal static string ManualKey(ManualApp item) => item.Kind == EntryKind.Application
        ? ArchivedItem(item).Key : $"favorite:{item.Id:N}";

    internal static CatalogApp DesktopItem(string path, EntryKind kind, CatalogApp? saved = null)
    {
        var item = saved ?? new CatalogApp(DesktopKey(path), Path.GetFileName(path), path, path, null, null, true, null, null) { Kind = kind };
        return item with { IsDesktop = true, IsDesktopFile = true, IsMissing = false };
    }

    internal static void IncludeDesktopFiles(string[] paths, Dictionary<string, CatalogApp> apps, Dictionary<string, string> aliases)
    {
        var saved = apps.Values.Where(app => app.Kind is EntryKind.Directory or EntryKind.Document
            || (app.IsDesktop && app.Kind == EntryKind.Application && DockStore.IsExecutable(app.LaunchPath)))
            .ToLookup(app => app.LaunchPath, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var directory = Directory.Exists(path);
            if (!directory && (DockStore.IsAnyShortcut(path) || !File.Exists(path))) continue;
            var kind = directory ? EntryKind.Directory : EntryKind.Document;
            var match = saved[path].FirstOrDefault(app => app.Kind == kind || (!directory && app.Kind == EntryKind.Application));
            if (match is null && !directory && DockStore.IsExecutable(path)) continue;
            var item = DesktopItem(path, kind, match);
            if (match is not null && item.IsManual && kind == item.Kind) aliases[DesktopKey(path)] = item.Key;
            apps[item.Key] = item;
        }
    }

    private static CatalogApp FileApp(
        string original, string launchPath, bool desktop, object? wscript, ManualApp? manual = null, CatalogCache? cache = null)
    {
        ExecutableTarget? target = null;
        string identity;
        var invalidLink = false;
        if (DockStore.IsExecutable(launchPath))
        {
            target = ToExecutable(launchPath, "", "");
            identity = target is not null ? ExecutableKey(target) : "file:" + Hash(original.ToUpperInvariant());
        }
        else if (DockStore.IsInternetShortcut(launchPath))
        {
            var url = ReadInternetShortcutUrl(launchPath);
            invalidLink = string.IsNullOrWhiteSpace(url);
            identity = !invalidLink
                ? "url:" + Hash(url!.Trim().ToUpperInvariant())
                : "file:" + Hash(original.ToUpperInvariant());
        }
        else
        {
            ExecutableTarget? Resolve() => ReadLink(launchPath, wscript, out invalidLink);
            target = cache is null ? Resolve() : cache.ResolveLink(launchPath, Resolve);
            identity = target is not null ? ExecutableKey(target) : "file:" + Hash(original.ToUpperInvariant());
        }

        var name = manual?.Name ?? Path.GetFileNameWithoutExtension(original);
        return new(identity, name, launchPath, original, null, target, desktop, manual?.Id, null)
        {
            IsMissing = !File.Exists(launchPath) || (target is not null && !File.Exists(target.Path)) || invalidLink
        };
    }

    private static string? ReadInternetShortcutUrl(string path)
    {
        try
        {
            var inSection = false;
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inSection = line.Equals("[InternetShortcut]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inSection && line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                    return line[4..].Trim();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static ExecutableTarget? ReadLink(string path, object? wscript, out bool missing)
    {
        missing = false;
        if (wscript is null || !File.Exists(path))
            return null;

        object? rawLink = null;
        try
        {
            rawLink = ((dynamic)wscript).CreateShortcut(path);
            dynamic link = rawLink!;
            string target = link.TargetPath;
            if (string.IsNullOrWhiteSpace(target)) return null;
            var expanded = Environment.ExpandEnvironmentVariables(target);
            // Shell namespace targets need not be files. Check only literal filesystem paths.
            if (Path.IsPathFullyQualified(expanded) && !DockStore.IsExecutable(expanded))
                missing = !Path.Exists(expanded);
            return ToExecutable(target, (string)link.Arguments, (string)link.WorkingDirectory);
        }
        catch (Exception exception) when (IsComFailure(exception))
        {
            return null;
        }
        finally
        {
            ReleaseCom(rawLink);
        }
    }

    private static List<CatalogApp> ReadShellApps(CatalogCache cache, out bool complete)
    {
        complete = false;
        var apps = new List<CatalogApp>();
        object? shell = CreateCom("Shell.Application");
        object? folder = null;
        object? items = null;
        if (shell is null)
            return apps;

        try
        {
            folder = ((dynamic)shell).NameSpace("shell:AppsFolder");
            if (folder is null)
                return apps;
            items = ((dynamic)folder).Items();
            if (items is not IEnumerable listing)
                return apps;

            var failed = false;
            foreach (object item in listing)
            {
                try
                {
                    dynamic shellItem = item;
                    var name = (string)shellItem.Name;
                    var id = (string)shellItem.Path;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id))
                        continue;
                    var fullName = id.Contains('!') ? PackageFullName(item) : null;
                    if (fullName != null && cache.FindPackage(id, name, fullName) is { } cached)
                    {
                        apps.Add(cached);
                        continue;
                    }
                    var path = (object?)shellItem.ExtendedProperty("System.Link.TargetParsingPath") as string;
                    var arguments = (object?)shellItem.ExtendedProperty("System.Link.Arguments") as string ?? "";
                    var target = path is null ? null : ToExecutable(path, arguments, "");
                    var key = target is not null ? ExecutableKey(target) : "shell:" + Hash(id.ToUpperInvariant());
                    var uninstall = IsPackagedUninstallable(id) ? PackageOption(item, id, name) : null;
                    var app = new CatalogApp(key, name, WindowsApps.AppsFolderPath(id), BestShortcut(item), id, target,
                        false, null, uninstall);
                    apps.Add(app);
                    if (fullName != null) cache.RememberPackage(fullName, app);
                }
                catch (Exception exception) when (IsComFailure(exception)) { failed = true; }
                finally
                {
                    ReleaseCom(item);
                }
            }
            complete = !failed && apps.Count > 0;
        }
        catch (Exception exception) when (IsComFailure(exception)) { }
        finally
        {
            ReleaseCom(items);
            ReleaseCom(folder);
            ReleaseCom(shell);
        }

        return apps;
    }

    private static string? PackageFullName(object item)
    {
        try
        {
            return ((dynamic)item).ExtendedProperty("System.AppUserModel.PackageFullName") is string { Length: > 0 } name
                ? name : null;
        }
        catch (Exception ex) when (IsComFailure(ex)) { return null; }
    }

    private static bool IsPackagedUninstallable(string shellId) =>
        shellId.Contains('!')
        && !NonUninstallablePrefixes.Any(prefix => shellId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static string? NormalizeDirectory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(expanded))
            return null;
        try
        {
            var full = TrimSlash(Path.GetFullPath(expanded));
            if (full.Length <= 3 || GenericRoots.Contains(full))
                return null;
            return full;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? ParseIconExecutable(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var text = raw.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end > 1)
                text = text[1..end];
        }
        else
        {
            var comma = text.LastIndexOf(',');
            if (comma > 0)
                text = text[..comma];
        }
        var expanded = Environment.ExpandEnvironmentVariables(text.Trim());
        if (!Path.IsPathFullyQualified(expanded) || !DockStore.IsExecutable(expanded))
            return null;
        try { return Path.GetFullPath(expanded); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static ExecutableTarget? ToExecutable(string path, string arguments, string directory)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        if (!Path.IsPathFullyQualified(expanded) || !DockStore.IsExecutable(expanded))
            return null;

        var executable = Path.GetFullPath(expanded);
        var working = Environment.ExpandEnvironmentVariables(directory);
        return new(executable, arguments, Path.IsPathFullyQualified(working) ? working : Path.GetDirectoryName(executable)!);
    }

    // Deduplicate by executable path + normalized arguments (ignore WorkingDirectory differences across shortcuts).
    private static string ExecutableKey(ExecutableTarget target) =>
        "exe:" + Hash($"{target.Path.ToUpperInvariant()}\0{target.Arguments.Trim()}");

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string TrimSlash(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void Add(IDictionary<string, CatalogApp> apps, CatalogApp candidate)
    {
        if (!apps.TryGetValue(candidate.Key, out var existing))
        {
            apps.Add(candidate.Key, candidate);
            return;
        }

        var preferred = candidate.IsMissing != existing.IsMissing
            ? (candidate.IsMissing ? existing : candidate)
            : (candidate.IsManual && !existing.IsManual)
            || (candidate.IsDesktop && !existing.IsDesktop && !existing.IsManual)
            ? candidate : existing;
        apps[candidate.Key] = preferred with
        {
            IsDesktop = existing.IsDesktop || candidate.IsDesktop,
            ManualId = existing.ManualId ?? candidate.ManualId,
            IsMissing = existing.IsMissing && candidate.IsMissing,
            SourcePath = preferred.SourcePath ?? existing.SourcePath ?? candidate.SourcePath
        };
    }

    private static bool IsComFailure(Exception exception) => exception is COMException or RuntimeBinderException or InvalidCastException;

    private static object? CreateCom(string progId)
    {
        try { return Type.GetTypeFromProgID(progId) is { } type ? Activator.CreateInstance(type) : null; }
        catch (COMException) { return null; }
    }

    private static void ReleaseCom(object? item)
    {
        if (item is not null && Marshal.IsComObject(item))
            Marshal.ReleaseComObject(item);
    }

    [GeneratedRegex(@"\s*(\([^)]*\)|\[[^\]]*\]|(?:(?:version|版本|v)\s*)?\d+(\.\d+){1,3}(\s*[a-zA-Z0-9._-]+)?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingVersionOrTag();

    private static string NormalizeAppName(string name)
    {
        var current = name.Trim();
        for (var i = 0; i < 3; i++)
        {
            var next = TrailingVersionOrTag().Replace(current, "").Trim();
            if (next == current || next.Length == 0)
                break;
            current = next;
        }
        return current;
    }
}
