using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DesktopOrganizer.Core;

// One instance per scan, owned by the Shell STA. Only complete scans are published.
// The preview never supplies key migrations, profile settings or desktop documents.
internal sealed class CatalogCache
{
    private sealed record Shortcut(FileStamp Stamp, ExecutableTarget Target);
    private sealed record Package(string FullName, CatalogApp App);
    private sealed record Snapshot(ManualApp[] Manual, CatalogApp[] Applications, Dictionary<string, Shortcut> Links,
        Dictionary<string, Package> Packages, string RegistryHash);

    private readonly record struct FileStamp(long Written, long Created, long Length)
    {
        internal static FileStamp? Read(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new(info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks, info.Length) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    // CatalogApp.LocationPath probes the filesystem. Never serialize computed properties.
    private static readonly JsonSerializerOptions Json = new() { IgnoreReadOnlyProperties = true };
    private const int Limit = 16 * 1024 * 1024;
    private readonly string _path;
    private readonly byte[] _entropy;
    private readonly Snapshot? _previous;
    private readonly ManualApp[] _manual;
    private readonly Dictionary<string, Shortcut> _links = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Package> _packages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CatalogApp> _byKey;
    internal int LinksReused { get; private set; }
    internal int PackagesReused { get; private set; }
    internal int MatchesReused { get; private set; }
    internal bool CanPreview => _previous is not null && _previous.Manual.SequenceEqual(_manual);

    internal CatalogCache(DockStore store, ManualApp[] manual, bool force)
    {
        _path = Path.Combine(store.DirectoryPath, "cache", "catalog.dat");
        _manual = manual.Where(m => m.Kind == EntryKind.Application).ToArray();
        _entropy = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', "DesktopOrganizer.Catalog.v2",
            Path.GetFullPath(store.DirectoryPath), store.DesktopPath, CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name)));
        _previous = force ? null : Load();
        _byKey = _previous?.Applications.ToDictionary(a => a.Key, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
    }

    private Snapshot? Load()
    {
        try
        {
            var file = new FileInfo(_path);
            if (!file.Exists || file.Length is <= 0 or > Limit ||
                DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromDays(7)) return null;

            var data = ProtectedData.Unprotect(File.ReadAllBytes(_path), _entropy, DataProtectionScope.CurrentUser);
            var saved = JsonSerializer.Deserialize<Snapshot>(data, Json);
            if (saved is not { Manual: not null, Applications: { Length: > 0 }, Links: not null,
                    Packages: not null, RegistryHash: not null }) return null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (saved.Applications.Any(a => a is not { Kind: EntryKind.Application }
                || string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.Key)
                || string.IsNullOrWhiteSpace(a.LaunchPath) || !keys.Add(a.Key))) return null;
            return saved;
        }
        catch (Exception ex) when (CacheError(ex)) { return null; }
    }

    private static bool CacheError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        CryptographicException or JsonException or NotSupportedException or System.Security.SecurityException;

    internal CatalogApp[] Preview(ManualApp[] manual, string[] desktop)
    {
        var apps = new Dictionary<string, CatalogApp>(StringComparer.Ordinal);
        var paths = desktop.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var app in _previous!.Applications)
        {
            // Never offer a moved desktop executable for archival, even during startup.
            if (app.IsDesktopFile && (!paths.Contains(app.LaunchPath) || !File.Exists(app.LaunchPath))) continue;
            // A shortcut can point at a different app now. Don't offer it under the old
            // identity (with the old app's startup script) while it is being reparsed.
            if (app.ShellId is null && DockStore.IsAnyShortcut(app.LaunchPath)
                && Modified(app.LaunchPath) != app.Revision.Source) continue;
            apps.Add(app.Key, app);
        }
        foreach (var item in manual.Where(m => m.Kind != EntryKind.Application))
        {
            var favorite = AppCatalog.Favorite(item);
            apps[favorite.Key] = favorite;
        }
        foreach (var place in SystemPlaces.All) apps[place.Key] = place;
        AppCatalog.IncludeDesktopFiles(desktop, apps, new());
        return apps.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal ExecutableTarget? ResolveLink(string path, Func<ExecutableTarget?> resolve)
    {
        var stamp = FileStamp.Read(path);
        if (stamp is null) return resolve();
        if (_previous is not null && _previous.Links.TryGetValue(path, out var link) && link.Stamp == stamp
            && File.Exists(link.Target.Path))
        {
            _links[path] = link;
            LinksReused++;
            return link.Target;
        }
        var target = resolve();
        // Do not cache failed lookups or a target that was being replaced as we read it.
        if (target is not null && FileStamp.Read(path) == stamp) _links[path] = new(stamp.Value, target);
        return target;
    }

    internal CatalogApp? FindPackage(string id, string name, string fullName)
    {
        if (_previous is null || !_previous.Packages.TryGetValue(id, out var package) ||
            package.FullName != fullName || package.App.Name != name) return null;
        _packages[id] = package;
        PackagesReused++;
        return package.App;
    }

    internal void RememberPackage(string fullName, CatalogApp app) => _packages[app.ShellId!] = new(fullName, app);

    private static long Modified(string? path) => path is null || path.StartsWith(@"\\", StringComparison.Ordinal)
        ? 0 : FileStamp.Read(path)?.Written ?? 0;

    // A replacement icon at the same path also needs to invalidate a live WPF tile.
    internal CatalogApp WithRevision(CatalogApp app)
    {
        if (app.Kind != EntryKind.Application) return app;
        if (app.ShellId != null && _packages.TryGetValue(app.ShellId, out var package))
            return app with { Revision = new(0, 0, package.FullName) };
        var source = app.ShellId == null ? app.LaunchPath : app.SourcePath;
        var modified = source != null && _links.TryGetValue(source, out var link) ? link.Stamp.Written : Modified(source);
        var target = app.Executable?.Path;
        return app with { Revision = new(modified, target == source ? modified : Modified(target), null) };
    }

    internal CatalogApp Match(CatalogApp app, AppCatalog.UninstallIndex installed, string registryHash)
    {
        if (_previous?.RegistryHash == registryHash && _byKey.TryGetValue(app.Key, out var prior)
            && prior with { Uninstall = null } == app)
        {
            MatchesReused++;
            return prior;
        }
        return app with { Uninstall = installed.Find(app.Name, app.Executable) };
    }

    internal bool Save(CatalogApp[] catalog, string registryHash)
    {
        var apps = catalog.Where(a => a.Kind == EntryKind.Application).ToArray();
        if (apps.Length == 0) return false;
        if (CanPreview && _previous!.RegistryHash == registryHash && _previous.Applications.SequenceEqual(apps)
            && _previous.Links.SequenceEqual(_links) && _previous.Packages.SequenceEqual(_packages)) return false;
        try
        {
            var snapshot = new Snapshot(_manual, apps, _links, _packages, registryHash);
            var data = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
            if (data.Length > Limit) return false;
            var bytes = ProtectedData.Protect(data, _entropy, DataProtectionScope.CurrentUser);
            if (bytes.Length > Limit) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            DockStore.WriteAtomically(_path, stream => stream.Write(bytes));
            return true;
        }
        catch (Exception ex) when (CacheError(ex)) { return false; }
    }
}
