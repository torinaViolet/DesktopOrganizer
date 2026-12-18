using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DesktopOrganizer.Core;
using DesktopOrganizer.Ui;

namespace DesktopOrganizer.Tests;

internal static partial class Program
{
    private static void CacheChecks(string root)
    {
        var desktop = Directory.CreateDirectory(Path.Combine(root, "cache-desktop")).FullName;
        var store = new DockStore(Path.Combine(root, "cache-profile")) { DesktopPath = desktop };
        var path = Path.Combine(store.DirectoryPath, "cache", "catalog.dat");
        var link = Path.Combine(desktop, "示例.lnk");
        File.WriteAllText(link, "first");
        var exe = Path.Combine(root, "sample.exe");
        File.WriteAllText(exe, "");
        var target = new ExecutableTarget(exe, "--sample", root);
        var registration = new UninstallOption("Sample", "1.0");
        var index = new AppCatalog.UninstallIndex();
        index.Add(registration, root, exe);
        var app = new CatalogApp("sample", "Sample", link, link, null, target, true, null, registration);
        var package = new CatalogApp("package", "测试包", @"shell:AppsFolder\demo!test", null,
            "demo!test", null, false, null, new("测试包", PackageId: "demo!test"));
        var oldDocument = AppCatalog.DesktopItem(Path.Combine(desktop, "已移走.txt"), EntryKind.Document);
        var state = DockState.Empty() with
        {
            Initialized = true, Pinned = ["sample"], Settings = new() { Hotkey = "" },
            Preferences = new() { ["sample"] = new("常用工具") }
        };
        store.Save(state);
        var settings = File.ReadAllBytes(Path.Combine(store.DirectoryPath, "dock.json"));
        var cache = new CatalogCache(store, [], false);
        Check(!cache.CanPreview && cache.ResolveLink(link, () => target) == target, "missing catalog cache falls back to resolution");
        app = cache.WithRevision(app);
        cache.RememberPackage("demo_1", package);
        Check(cache.Save([app, package, oldDocument], index.Fingerprint()), "a complete scan publishes the catalog cache");
        var bytes = File.ReadAllBytes(path);
        Check(bytes.AsSpan().IndexOf("Sample"u8) < 0 && bytes.AsSpan().IndexOf("--sample"u8) < 0,
            "cached application names and launch arguments are not plain text");
        cache = new CatalogCache(store, [], false);
        var fresh = Path.Combine(desktop, "刚刚创建.txt");
        File.WriteAllText(fresh, "");
        var site = new ManualApp(Guid.NewGuid(), "收藏网址", "https://example.org/", Kind: EntryKind.Website);
        var preview = cache.Preview([site], DesktopFiles.Entries(desktop));
        Check(cache.CanPreview && preview.Contains(app) && preview.Contains(package) && preview.Contains(AppCatalog.Favorite(site))
            && !preview.Contains(oldDocument) && preview.Single(a => a.IsDesktopFile).LaunchPath == fresh,
            "warm preview combines prior applications with current favorites and live documents");
        Check(cache.ResolveLink(link, () => throw new Exception("unexpected reparse")) == target && cache.LinksReused == 1,
            "unchanged executable shortcut skips parsing");
        Check(cache.FindPackage("demo!test", package.Name, "demo_1") == package
            && cache.FindPackage("demo!test", package.Name, "demo_2") is null
            && cache.FindPackage("demo!test", "改名", "demo_1") is null && cache.PackagesReused == 1,
            "package reuse requires the same app ID, display name and package version");
        var unmatched = app with { Uninstall = null };
        Check(cache.Match(unmatched, index, index.Fingerprint()) == app && cache.MatchesReused == 1,
            "unchanged product identity and registry reuse the previous match");
        Check(!cache.Save([app, package], index.Fingerprint()) && bytes.SequenceEqual(File.ReadAllBytes(path)),
            "an identical refresh does not rewrite the cache");
        var removed = new AppCatalog.UninstallIndex();
        Check(cache.Match(unmatched, removed, removed.Fingerprint()).Uninstall == null && cache.MatchesReused == 1,
            "removed registry entries invalidate existing uninstall matches");
        Check(!new CatalogCache(store, [], true).CanPreview
            && !new CatalogCache(store, [new(Guid.NewGuid(), "New", exe)], false).CanPreview,
            "manual refresh and a changed manual app list bypass the preview");
        var other = new DockStore(Path.Combine(root, "another-profile")) { DesktopPath = desktop };
        Directory.CreateDirectory(Path.Combine(other.DirectoryPath, "cache"));
        File.WriteAllBytes(Path.Combine(other.DirectoryPath, "cache", "catalog.dat"), bytes);
        Check(!new CatalogCache(other, [], false).CanPreview, "a cache copied from another profile is ignored");

        using var controller = new DockController(store, state, null);
        var pending = new TaskCompletionSource<CatalogSnapshot>();
        var changes = 0;
        controller.Changed += (_, _) => changes++;
        var scan = controller.RefreshAsync(initial: new(Task.FromResult(preview), pending.Task));
        var cards = controller.Cards(LauncherScope.All, null, "");
        Check(!scan.IsCompleted && controller.Pinned().Single().Name == "常用工具" && controller.Search("测试包").Length == 1,
            "cached pins, aliases and global search are available before background reconciliation");
        var before = changes;
        pending.SetResult(new(preview.ToArray(), new()));
        PumpUntil(() => scan.IsCompleted, 1500);
        Check(scan.IsCompletedSuccessfully && !controller.IsLoading && changes == before
            && ReferenceEquals(cards, controller.Cards(LauncherScope.All, null, "")),
            "identical background results preserve the view without an extra update");

        File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddMinutes(-5));
        Check(cache.WithRevision(app).Revision != app.Revision, "an in-place program update changes the tile's icon revision");
        File.AppendAllText(link, "changed");
        File.SetLastWriteTimeUtc(link, DateTime.UtcNow.AddMinutes(-5));
        Check(!cache.Preview([], DesktopFiles.Entries(desktop)).Contains(app), "a changed shortcut is not launched using its old identity");
        var next = target with { Arguments = "--new" };
        Check(cache.ResolveLink(link, () => next) == next && cache.LinksReused == 1, "a changed shortcut is reparsed");
        File.Move(exe, exe + ".moved");
        Check(new CatalogCache(store, [], false).ResolveLink(link, () => null) is null, "failed link resolutions are not resurrected");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
        Check(!new CatalogCache(store, [], false).CanPreview, "old snapshots periodically get a fresh scan");
        File.WriteAllText(path, "broken");
        cache = new CatalogCache(store, [], false);
        Check(!cache.CanPreview && cache.Save([package], removed.Fingerprint())
            && new CatalogCache(store, [], false).CanPreview, "a corrupt cache can be rebuilt without a settings reset");
        var blocked = new DockStore(Path.Combine(root, "blocked-cache")) { DesktopPath = desktop };
        Directory.CreateDirectory(blocked.DirectoryPath);
        File.WriteAllText(Path.Combine(blocked.DirectoryPath, "cache"), "blocked");
        Check(!new CatalogCache(blocked, [], false).Save([app], index.Fingerprint())
            && settings.SequenceEqual(File.ReadAllBytes(Path.Combine(store.DirectoryPath, "dock.json"))),
            "unwritable cache is nonfatal and cache operations preserve the profile");
    }

    private static void CatalogRefreshChecks(string root)
    {
        var desktop = Directory.CreateDirectory(Path.Combine(root, "live-desktop")).FullName;
        var store = new DockStore(Path.Combine(root, "live-cache")) { DesktopPath = desktop };
        var oldPath = Path.Combine(desktop, "旧入口.url");
        var stable = Path.Combine(desktop, "未变更.url");
        var added = Path.Combine(desktop, "新入口.url");
        void Write(string path, string id) => File.WriteAllText(path, $"[InternetShortcut]\r\nURL=https://example.org/{id}\r\n");
        Write(oldPath, "old");
        Write(stable, "stable");
        var cold = AppCatalog.ReadAsync(store, []).GetAwaiter().GetResult();
        var old = cold.Apps.Single(a => a.LaunchPath == oldPath);
        Check(cold.Cache.Written && !cold.Cache.Preview, "real Windows scan produces a complete cache");
        File.Move(oldPath, Path.Combine(root, "moved.url"));
        Write(added, "added");
        var read = AppCatalog.BeginInitialRead(store, []);
        var first = read.Preview.GetAwaiter().GetResult();
        var hot = read.Complete.GetAwaiter().GetResult();
        Check(hot.Cache.Preview && first.Length >= cold.Apps.Length - 1 && first.Any(a => a.LaunchPath == stable),
            "a second read can present the full application library early");
        Check(!hot.Apps.Contains(old) && hot.Apps.Any(a => a.LaunchPath == added) && hot.Cache.Written,
            "background reconciliation drops removed apps and picks up additions");
        Write(added, "updated");
        var changed = AppCatalog.ReadAsync(store, []).GetAwaiter().GetResult();
        Check(changed.Apps.Single(a => a.LaunchPath == added).Key != hot.Apps.Single(a => a.LaunchPath == added).Key,
            "a modified Internet shortcut at the same path gets its new identity");
        var forced = AppCatalog.BeginInitialRead(store, [], force: true).Complete.GetAwaiter().GetResult();
        Check(forced.Cache is { Preview: false, Links: 0, Packages: 0, Matches: 0, Written: true } &&
            forced.Apps.SequenceEqual(changed.Apps), "forced full refresh bypasses all caches and agrees with incremental results");
    }
}
