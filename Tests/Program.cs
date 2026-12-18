using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopOrganizer.Core;
using DesktopOrganizer.Ui;

namespace DesktopOrganizer.Tests;

internal static partial class Program
{
    private static int _count;
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException(description);
        Console.WriteLine($"ok {++_count}  {description}");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--mock-uninstall", ..]) return args is ["--mock-uninstall", "示例 程序", "A&B"] ? 38 : 39;
        if (args is ["--window-probe"]) return WindowProbe();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Let WPF close the remaining test windows and its dispatcher before reporting success.
        app.Startup += (_, _) => app.Shutdown(RunChecks(app, args));
        var exitCode = app.Run();
        if (exitCode == 0 && _count > 0) Console.WriteLine($"Passed {_count} checks.");
        return exitCode;
    }

    private static int RunChecks(Application app, string[] args)
    {
        try
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/DesktopOrganizer;component/Ui/Controls.xaml", UriKind.Relative) });
            SystemTheme.Attach(app, new());
            var root = Path.Combine(AppContext.BaseDirectory, "profiles", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            if (args is ["--check-release", var digest])
            {
                System.Threading.Tasks.Task.Run(() => CheckPublicRelease(root, digest)).GetAwaiter().GetResult();
                return 0;
            }
            if (args.Contains("--shell-check"))
            {
                ShellChecks(args.Contains("--recycle-probe"));
                return 0;
            }
            if (args.Contains("--perf")) return Performance(root);
            if (args.Contains("--catalog-perf"))
            {
                var path = Path.Combine(AppContext.BaseDirectory, "profiles", "catalog-perf");
                return args.Contains("--windows") ? Performance(path, args.Contains("--cold")) :
                    CatalogPerformance(path, args.Contains("--cold"));
            }
            var index = Array.IndexOf(args, "--suite");
            var suite = index < 0 ? "all" : args.ElementAtOrDefault(index + 1);
            if (suite is not ("all" or "desktop" or "launcher"))
                throw new ArgumentException("Expected --suite desktop, launcher or all.");

            if (suite != "desktop")
            {
                FeatureChecks(root);
                Profiles(root);
                CacheChecks(root);
                Favorites(root);
            }
            if (suite != "launcher") DesktopChecks(root, args.Contains("--windows"));
            if (suite == "desktop") return 0;

            using var controller = CreateController(root);
            if (args.Contains("--windows")) ProcessChecks(controller);
            UninstallChecks(controller, args.Contains("--windows"));
            Search(controller);
            Places(controller);
            Organize(controller);
            Render(controller);
            GridChecks(controller);
            InitialReadChecks(root);
            if (args.Contains("--dock")) NativeDock(controller);
            if (args.Contains("--windows")) WindowEvents(controller);
            if (args.Contains("--catalog"))
            {
                Catalog(root);
                CatalogRefreshChecks(root);
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
        finally
        {
            SystemTheme.Detach();
        }
    }

    private static void Profiles(string root)
    {
        var store = new DockStore(root);
        const string legacy = """
            {"Pinned":["old"],"Usage":{"old":{"Count":3,"LastUsed":"2026-01-01T00:00:00Z"}},
             "Preferences":{"old":{"Alias":"测试","Script":{"Path":"test.ps1","Arguments":[],"Enabled":false,"Content":"# example"}}},
             "Manual":[],"Order":0,"Initialized":true,"Settings":{"Hotkey":"","MaxPinned":7,"MaxRecent":2}}
            """;
        File.WriteAllText(Path.Combine(root, "dock.json"), legacy);
        var (home, notice) = store.Load();
        Check(notice is null && home.WorkspaceId == Guid.Empty && home.Pinned.Single() == "old", "2.3 profile opens without reset");
        Check(home.Settings is { Hotkey.Length: 0, MaxPinned: 7, DockWave: true }, "old choices and new defaults");
        var other = DockState.Empty().Snapshot() with
        {
            Name = "开发", Id = Guid.NewGuid(), Hotkey = "Ctrl+Alt+9", Pinned = ["tool"],
            Folders = [new(Guid.NewGuid(), "工具", ["tool", "new"])],
            Tabs = [new(Guid.NewGuid(), "日常", ["tool"])], LayoutOrder = ["tool"], HiddenApps = ["hidden"]
        };
        var switched = home.SwitchTo(other);
        Check(switched.Pinned.Single() == "tool" && !switched.Usage.Any() && switched.OtherWorkspaces.Single().Usage["old"].Count == 3, "workspaces keep separate order and usage");
        store.Save(switched);
        store.Save(switched);
        Check(File.ReadAllText(Directory.GetFiles(root, "dock.before-2.4-*.json").Single()) == legacy, "first save preserves the original file once");
        var roundTrip = store.Load().State;
        Check(roundTrip is { WorkspaceName: "开发", WorkspaceHotkey: "Ctrl+Alt+9" } && roundTrip.Settings.MaxRecent == 2, "active workspace survives restart");
        var migrated = roundTrip.RemapKeys(new Dictionary<string, string> { ["old"] = "new", ["tool"] = "new" });
        Check(migrated.Folders.Single().AppKeys.SequenceEqual(["new"]) && migrated.Tabs.Single().AppKeys.Single() == "new", "deduplication remaps folders and tags");
        var back = migrated.SwitchTo(migrated.OtherWorkspaces.Single());
        Check(back.Usage["new"].Count == 3 && back.Pinned.SequenceEqual(["new"]), "deduplication remaps inactive spaces");
        Check(back.Preferences["new"] is { Alias: "测试", Script.Content: "# example" }, "shared alias and script preserved");
        var oldDock = new DockStore(Path.Combine(root, "legacy-glass"));
        Directory.CreateDirectory(oldDock.DirectoryPath);
        File.WriteAllText(Path.Combine(oldDock.DirectoryPath, "dock.json"), legacy.Replace("\"MaxPinned\"", "\"ClearDock\":true,\"MaxPinned\""));
        var restored = oldDock.Load().State;
        Check(restored.Settings.DockStyle == DockLook.Transparent, "2.4.0 transparent Dock preference survives");
        foreach (var style in Enum.GetValues<DockLook>())
        {
            oldDock.Save(restored with { Settings = restored.Settings with { DockStyle = style } });
            var settings = oldDock.Load().State.Settings;
            Check(settings.DockStyle == style && settings.ClearDock == (style == DockLook.Transparent), $"Dock style {style} survives restart");
        }
    }

    private static void UninstallChecks(DockController c, bool windows)
    {
        const string product = "{229D28BD-37C5-42BB-9E3A-A88905600453}";
        var quoted = UninstallCommand.Parse("\"D:\\Test Apps\\Demo\\unins000.exe\" /LANG=\"中文 测试\"", "demo");
        Check(quoted is { FileName: @"D:\Test Apps\Demo\unins000.exe", Arguments: "/LANG=\"中文 测试\"" }, "uninstall command preserves quoted arguments");
        Check(UninstallCommand.Parse(@"D:\Test Apps\Demo\uninstall.exe --remove", "demo") is { Arguments: "--remove" },
            "unquoted absolute uninstall path supports spaces");
        var msi = UninstallCommand.Parse($"MsiExec.exe /I{product}", product);
        Check(msi is { Installer: true } && msi.FileName == Path.Combine(Environment.SystemDirectory, "msiexec.exe")
            && msi.Arguments == $"/x {product.ToLowerInvariant()} /norestart", "MSI maintenance becomes interactive removal for the same product");
        Check(UninstallCommand.Parse($"msiexec /x {product}", Guid.NewGuid().ToString("B")) == null &&
            UninstallCommand.Parse($"msiexec /x {product} /quiet", product) == null, "reject mismatched product and silent MSI");
        string[] rejected = [@"uninstall.exe", @"\\server\folder\uninstall.exe", @"C:\tools\remove.ps1",
            @"C:\tools\cmd.exe /c uninstall.exe", @"C:\tools\unins000.exe /S", @"C:\tools\uninstaller.exe --quiet",
            @"C:\tools\uninstall.exe /VERYSILENT", "https://example.org/uninstall.exe", @"C:\tools\setup.exe /passive",
            @"C:\tools\setup.exe --force-uninstall"];
        Check(rejected.All(line => UninstallCommand.Parse(line, "demo") == null), "no scripts, network paths, shell wrappers or quiet flags");
        var index = new AppCatalog.UninstallIndex();
        var option = new UninstallOption("Demo version 1.2.0", "1.2.0", "示例公司", quoted);
        var target = new ExecutableTarget(@"D:\Test Apps\Demo\demo.exe", "", "");
        index.Add(option, @"D:\Test Apps\Demo", null);
        Check(index.Find("Demo", target) == option, "registration matches installation folder and versioned display name");
        Check(index.Find("Demo", null) is { Direct: false }
            && index.Find("Demo", target with { Path = @"D:\Test Apps\Demo2\demo.exe" }) is { Direct: false }
            && index.Find("Component", target) is { Direct: false }, "names and directory prefixes alone never launch an uninstaller");
        index.Add(option with { Version = "2.0" }, @"D:\Test Apps\Demo", null);
        Check(index.Find("Demo", target) is { Direct: false }, "conflicting installations require manual selection");
        var shortcuts = new AppCatalog.UninstallIndex();
        shortcuts.Add(option, null, target.Path);
        Check(shortcuts.Find("个人资料 - Demo", target with { Arguments = "--profile-directory=Profile" }) is { Direct: false },
            "browser profile does not inherit the browser's uninstaller");
        var foreign = new AppCatalog.UninstallIndex();
        foreign.Add(option with { Command = quoted! with { FileName = @"C:\Temp\uninstall.exe" } }, @"D:\Test Apps\Demo", target.Path);
        Check(foreign.Find("Demo", target) is { Direct: false }, "unrelated executable cannot be used as an application's removal program");

        var app = new CatalogApp("demo", "Demo", target.Path, null, null, target, true, null, option);
        var card = new AppCard(app, "自定义别名", false, false, 0);
        Check(AppCatalog.StillRegistered(app, option, shortcuts) && !AppCatalog.StillRegistered(app, option, index)
            && !AppCatalog.StillRegistered(app with { Kind = EntryKind.SystemPlace }, option, shortcuts),
            "recheck original product and reject changed registration or non-app");
        var menu = new ContextMenu();
        bool Has(string name) => menu.Items.OfType<MenuItem>().Any(i => i.Header is TextBlock text && text.Text == name);
        c.FillMenu(menu, card);
        Check(Has("卸载…") && !Has("在 Windows 中管理…"), "recognized product has direct uninstall");
        c.FillMenu(menu, card with { App = app with { Uninstall = new("Demo") } });
        Check(!Has("卸载…") && Has("在 Windows 中管理…"), "uncertain match exposes an explicitly labeled fallback");
        var preview = new UninstallDialog(card, option, null);
        Draw(preview.RootCard, 456, 380);
        Check(preview.Product.Text == option.Name && preview.Destination.Text.Contains(quoted!.FileName)
            && preview.CancelButton.IsDefault && !preview.ConfirmButton.IsDefault, "confirmation shows registered product, not just the local alias, and defaults to cancel");
        preview.Close();
        if (!windows) return;

        bool? Confirm(bool accept)
        {
            var dialog = new UninstallDialog(card, option, null) { Left = -28000, Top = -28000, Opacity = 0,
                WindowStartupLocation = WindowStartupLocation.Manual };
            dialog.Loaded += (_, _) =>
            {
                var button = accept ? dialog.ConfirmButton : dialog.CancelButton;
                var peer = new ButtonAutomationPeer(button);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
                dialog.Dispatcher.InvokeAsync(() => { if (dialog.IsVisible) dialog.Close(); }, DispatcherPriority.ApplicationIdle);
            };
            return dialog.ShowDialog();
        }
        Check(Confirm(false) == false && Confirm(true) == true, "cancel and continue are separate decisions in the live dialog");

        // This is the test host itself, never an installed program or a real uninstall registration.
        var host = Path.Combine(AppContext.BaseDirectory, "DesktopOrganizer.Tests.exe");
        var mock = new UninstallOption("模拟产品", Command: UninstallCommand.Parse($"\"{host}\" --mock-uninstall \"示例 程序\" \"A&B\"", "mock"));
        var fake = new AppCatalog.UninstallIndex();
        fake.Add(mock, AppContext.BaseDirectory, host);
        var mockApp = app with { Name = mock.Name, LaunchPath = host, Executable = new(host, "", ""), Uninstall = mock };
        var start = AppCatalog.PrepareUninstall(mockApp, mock, fake);
        Check(start.FileName == host && start.UseShellExecute && start.WorkingDirectory == Path.GetDirectoryName(host),
            "uninstall opens only the verified absolute executable");
        start.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
        using var child = System.Diagnostics.Process.Start(start);
        Check(child != null && child.WaitForExit(7000) && child.ExitCode == 38, "stand-in uninstaller receives the original arguments");
    }

    private static void Favorites(string root)
    {
        var directory = new ManualApp(Guid.NewGuid(), "项目", root, Kind: EntryKind.Directory);
        var document = new ManualApp(Guid.NewGuid(), "说明", Path.Combine(root,"readme.txt"), Kind: EntryKind.Document);
        var url = new ManualApp(Guid.NewGuid(), "网页", "https://example.com/Guide", Kind: EntryKind.Website);
        Check(DockStore.IsWebAddress(url.SourcePath) && !DockStore.IsWebAddress("file:///C:/example") &&
              !DockStore.IsWebAddress("https://name:pass@example.com"), "web favorites accept plain HTTP(S) links");
        Check(AppCatalog.Favorite(document).IsMissing && !AppCatalog.Favorite(directory).IsMissing, "missing file identified without removing folder");
        File.WriteAllText(document.SourcePath, "sample");
        Check(!AppCatalog.Favorite(document).IsMissing, "reappearing file recovers");
        var store = new DockStore(Path.Combine(root, "favorites"));
        store.Save(DockState.Empty() with { Manual = [directory, document, url] });
        Check(store.Load().State.Manual.SequenceEqual([directory, document, url]), "favorites round trip");
    }

    private static DockController CreateController(string root)
    {
        var profile = DockState.Empty() with
        {
            Settings = new() { Hotkey = "", PanelFullscreen = false }, Initialized = true,
            Pinned = ["wx", "code"], Folders = [new(Guid.NewGuid(), "社交通讯", ["wx", "qq"])],
            Tabs = [new(Guid.NewGuid(), "开发", ["code"])], HiddenApps = ["hidden"],
            Preferences = new() { ["code"] = new("编辑器") },
            Usage = new()
            {
                ["tool"] = new(100, DateTimeOffset.Now),
                ["qq"] = new(3, DateTimeOffset.Now),
                ["wx"] = new(3, DateTimeOffset.Now.AddDays(-1))
            }
        };
        var c = new DockController(new DockStore(Path.Combine(root, "layout")), profile, null);
        static CatalogApp Item(string id, string name, string exe, bool desktop = false) =>
            new(id, name, "", null, null, new(exe, "", ""), desktop, null, null);
        CatalogApp[] catalog = [
            .. SystemPlaces.All,
            Item("wx","微信","WeChat.exe",true), Item("qq","QQ 音乐","QQMusic.exe"),
            Item("code","Visual Studio Code","Code.exe"), Item("hidden","微信隐藏","hidden.exe"),
            Item("tool","微信工具","tool.exe",true), Item("music","网易云音乐","cloudmusic.exe"),
            Item("missing","失效文件","missing.exe") with { IsMissing = true },
            .. Enumerable.Range(0, 96).Select(i => Item("program"+i, $"应用 {i:D3}", $"program{i}.exe", true))];
        typeof(DockController).GetField("_catalog", PrivateInstance)!.SetValue(c,catalog);
        Invoke(c, "InvalidateViews");
        return c;
    }

    private static void Search(DockController c)
    {
        Check(PinyinSearch.GetInitials("网易云音乐") == "wyyyy" && PinyinSearch.GetInitials("快乐") == "kl", "music and happiness use different readings");
        Check(c.Cards(LauncherScope.Desktop, null, "vsc").Single() is AppCard { App.Key: "code" }, "non-desktop entries are searchable from desktop");
        Check(c.Search("wx").First().Item is AppCard { App.Key: "wx" }, "Enter target is the app inside a folder");
        Check(c.Search("wx").First().Detail.Contains("社交通讯"), "folder appears in subtitle");
        Check(c.Search("微信").Length == 2 && c.Search("微信")[0].Item.Name == "微信", "hidden items excluded and exact match beats popularity");
        Check(c.Search("音乐")[0].Item.Name == "QQ 音乐", "usage breaks ties");
        Check(c.Search("wyyyy").Single().Item.Name == "网易云音乐", "pinyin match");
        Check(c.Search("编辑 code").Single().Detail.Contains("开发"), "alias, file and tag");
        Check(c.Search("wechat").Single().Item.Name == "微信", "executable search");
        Check(c.Search("社交通讯").Single().Item is FolderCard, "search by folder name");
        Check(c.Cards(LauncherScope.Missing, null, "").Length == 1, "missing view");
        Check(c.Cards(LauncherScope.Pinned, null, "").Select(i => i.Name).SequenceEqual(["微信", "编辑器"]), "pin order includes grouped apps");
        Check(c.Cards(LauncherScope.Frequent, null, "")[0].Name == "微信工具", "frequent list honors launch count");
    }

    private static void Places(DockController c)
    {
        var all = c.Cards(LauncherScope.SystemPlaces, null, "").Cast<AppCard>().ToArray();
        Check(all.Length == 8 && all[0].Name == "此电脑" && all[1].Name == "回收站", "system tab contains the eight Windows locations");
        Check(c.Cards(LauncherScope.Desktop, null, "").OfType<AppCard>().Count(x => x.App.Kind == EntryKind.SystemPlace) == 2,
            "computer and bin appear on the desktop tab");
        Check(new[] { "此电脑", "我的电脑", "计算机", "cdn", "This PC" }.All(q => c.Search(q).First().Item.Name == "此电脑"), "PC aliases and initials");
        Check(new[] { "回收站", "hsz", "Recycle Bin" }.All(q => c.Search(q).First().Item.Name == "回收站"), "bin aliases and initials");
        Check(c.Search("回收站").Single().Detail == "Windows 系统", "no Shell parsing name in search results");
        var menu = new ContextMenu();
        c.FillMenu(menu, all[1]);
        var labels = menu.Items.OfType<MenuItem>().Select(item => ((TextBlock)item.Header).Text).ToArray();
        Check(labels.Contains("固定到底栏左侧") && labels.All(label => !label.Contains("路径") && !label.Contains("脚本")
            && !label.Contains("卸载") && !label.Contains("文件位置")), "system menu only offers relevant actions");
        c.FillDockMenu(menu);
        Check(menu.Items.OfType<MenuItem>().Single(i => ((TextBlock)i.Header).Text == "系统位置").Items.Count == 8, "Dock shortcut menu lists locations");
        var key = all[1].App.Key;
        Check(c.PinApp(key) && c.Pinned().Last().Name == "回收站" && new DockStore(c.DirectoryPath).Load().State.Pinned.Last() == key,
            "system pin uses stable key");
        Check(c.HideMany([key]) && !c.Search("hsz").Any() && c.Cards(LauncherScope.SystemPlaces, null, "").Length == 7 && c.Pinned().Length == 2,
            "hide applies to Dock and all Windows views");
        c.Undo();
        Check(c.Pinned().Length == 3 && c.Search("hsz").Length == 1, "undo restores a system entry and its pin");
        c.Undo();

        var shell = new CatalogApp("shellId", "控制面板", "", "control.lnk", "Microsoft.Windows.ControlPanel", null, false, null, null);
        var shortcut = shell with { Key = "shortcutId", Name = "Control Panel", ShellId = null };
        var manual = shortcut with { Key = "manual", ManualId = Guid.NewGuid() };
        var specific = shortcut with { Key = "network", Executable = new(Path.Combine(Environment.SystemDirectory, "control.exe"), "ncpa.cpl", "") };
        var apps = new[] { shell, shortcut, manual, specific }.ToDictionary(a => a.Key);
        var aliases = new Dictionary<string, string>();
        SystemPlaces.AddTo(apps, aliases);
        Check(aliases.Count == 2 && aliases["shellId"] == "system:control-panel" && aliases["shortcutId"] == aliases["shellId"]
            && apps.ContainsKey("manual") && apps.ContainsKey("network"), "merge only matching Shell entries, preserve manual and applet shortcuts");
        var updated = (DockState.Empty() with
        {
            Pinned = ["shellId", "shortcutId"], Tabs = [new(Guid.NewGuid(), "工具", ["shortcutId"])],
            Usage = new() { ["shellId"] = new(1, DateTimeOffset.Now), ["shortcutId"] = new(2, DateTimeOffset.Now) }
        }).RemapKeys(aliases);
        Check(updated.Pinned.Single() == "system:control-panel" && updated.Tabs[0].AppKeys.Single() == updated.Pinned[0]
            && updated.Usage[updated.Pinned[0]].Count == 3, "Control Panel migration carries existing pins, tags and usage");
    }

    private static void Organize(DockController c)
    {
        var before = c.Pinned().Select(a => a.Name).ToArray();
        Check(!c.PinApp("wx", "wx") && !c.PinApp("wx", "code") && !c.CanUndo, "self drop and unchanged pin placement do nothing");
        Check(c.PinApp("tool", "wx", after: true) && c.Pinned().Select(a => a.App.Key).SequenceEqual(["wx", "tool", "code"]),
            "right edge inserts after a pin");
        Check(c.PinApp("wx", "code") && c.Pinned().Select(a => a.App.Key).SequenceEqual(["tool", "wx", "code"]),
            "dragging from left respects the before marker");
        c.Undo();
        c.Undo();
        var keys = new[] { "wx", "code", "tool" };
        Check(c.PinMany(keys) && c.Pinned().Length == 3, "bulk pin deduplicates");
        Check(c.TagMany(keys,c.Tabs[0]) && c.Tabs[0].AppKeys.Length == 3, "bulk tag deduplicates");
        Check(c.FileMany(keys, null) && c.Search("新建文件夹").Single().Item is FolderCard { Apps.Length: 3 }, "bulk move to new folder");
        Check(c.Search("社交通讯").Single().Item is FolderCard { Apps.Length: 1 }, "moving an app preserves its siblings");
        Check(c.HideMany(keys) && c.Search("wechat").Length == 0, "bulk hide applies to global search");
        c.UpdateSettings(c.Settings with { Density = GridDensity.Compact }, "保存");
        for (var i=0; i<4; i++) c.Undo();
        Check(!c.CanUndo && c.Pinned().Select(a => a.Name).SequenceEqual(before) && c.Tabs[0].AppKeys.Length == 1, "undo layout stack");
        Check(c.Settings.Density == GridDensity.Compact && c.Search("wx").First().Detail.Contains("社交通讯"), "undo never reverts unrelated settings");
        Check(new DockStore(c.DirectoryPath).Load().State.Folders.Single().AppKeys.SequenceEqual(["wx", "qq"]), "undo persisted");
    }

    private static void Invoke(object obj, string name, params object?[] parameters) =>
        obj.GetType().GetMethod(name, PrivateInstance)!.Invoke(obj, parameters);

    private static void Draw(FrameworkElement root, int width, int height)
    {
        root.Measure(new(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(root);
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var inner in Find<T>(child)) yield return inner;
        }
    }

    private static void Render(DockController c)
    {
        var panel = c.Panel;
        panel.PrepareToShow(false);
        Draw(panel.RootCard, 1440, 900);
        Check(panel.AppRows.Items.Count > 0 && panel.CategoryTabs.Items.Count == 9, "grid and category bar");
        panel.SearchBox.Text = "wx";
        Invoke(panel, "RenderCards", true);
        Draw(panel.RootCard, 1440, 900);
        Check(panel.Results.SelectedIndex == 0 && panel.SelectedKey == "wx", "first result selected");
        panel.PrepareToShow(false);
        Check(panel.SearchBox.Text == "" && panel.ResultPanel.Visibility == Visibility.Collapsed, "new session clears search");
        var dialog = new SettingsDialog(c);
        Check(dialog.VersionLabel.Text.EndsWith(typeof(SettingsDialog).Assembly.GetName().Version!.ToString(3)),
            "settings display the version of the running application");
        Check(dialog.CheckForUpdatesBox.IsChecked == c.Settings.CheckForUpdates &&
            dialog.HideDesktopIconsBox.IsChecked == c.Settings.HideDesktopIcons && dialog.Pages.Items.Count == 6,
            "settings reflect saved desktop and automatic update choices");
        for (var page = 0; page < dialog.Pages.Items.Count; page++)
        {
            dialog.Pages.SelectedIndex = page;
            Draw(dialog.RootCard, 734, 534);
            Check(dialog.Sections.Children[page].Visibility == Visibility.Visible && dialog.OptionsScroll.ScrollableHeight < 1, $"settings page {page} fits");
            if (page == 1)
            {
                foreach (var combo in new[] {dialog.DockModeBox, dialog.MonitorBox, dialog.DockStyleBox})
                    Check(Find<TextBlock>(combo).Any(t => t.Text == combo.Text && !t.Text.Contains("Option {")), $"localized selection {combo.Name}");
            }
        }
        dialog.Pages.SelectedIndex = 0;
        dialog.Light.IsChecked = true;
        Check(SystemTheme.Light && c.Settings.Theme == Appearance.Dark && c.VisualSettings.Theme == Appearance.Light, "live preview does not persist");
        Draw(dialog.RootCard, 734, 534);
        var dock = new DockView(c);
        Draw(dock,916,90);
        Invoke(dock, "ApplyActivity");
        Check(dock.FixedApps.Items.Count == 2 && dock.GlassStrip.ActualWidth > 100, "Dock has a plate and pins");
        dialog.DockStylePicker.SelectedIndex = (int)DockLook.Transparent;
        Invoke(dock, "Render");
        Check(dock.GlassStrip.Visibility == Visibility.Collapsed && dialog.DockStyleBox.SelectedIndex == (int)DockLook.Transparent,
            "transparent Dock and linked controls");
        dialog.DockStyleBox.SelectedIndex = (int)DockLook.Dark;
        Check(dialog.DockStylePicker.SelectedIndex == (int)DockLook.Dark && c.VisualSettings.DockStyle == DockLook.Dark,
            "desktop settings also update appearance preview");
        dialog.Close();
        Check(c.VisualSettings == c.Settings && !SystemTheme.Light, "closing without saving rolls back preview");
        Draw(new WorkspaceDialog(DockState.Empty().Snapshot(), (_, _) => null).Content as FrameworkElement
            ?? throw new InvalidOperationException(), 398, 330);
        Draw(new ScriptDialog("示例", null, true).RootCard, 760, 640);
        Draw(new NameDialog("示例", "", 12, null).RootCard, 332, 180);
        Check(true, "additional dialogs load");
    }

    private static void InitialReadChecks(string root)
    {
        var profile = new DockStore(Path.Combine(root, "staged"));
        using var controller = new DockController(profile, DockState.Empty() with { Settings = new() { Hotkey = "" } }, null);
        var ready = new System.Threading.Tasks.TaskCompletionSource<CatalogApp[]>();
        var complete = new System.Threading.Tasks.TaskCompletionSource<CatalogSnapshot>();
        var scan = controller.RefreshAsync(initial: new(ready.Task, complete.Task));
        var desktop = SystemPlaces.All.Where(i => i.IsDesktop).ToArray();
        ready.SetResult(desktop);
        PumpUntil(() => controller.Cards(LauncherScope.Desktop, null, "").Length > 0, 1500);
        Check(controller.IsLoading && !scan.IsCompleted && controller.Cards(LauncherScope.Desktop, null, "").Length == 2,
            "first desktop can render before shell enumeration completes");
        Check(!File.Exists(Path.Combine(profile.DirectoryPath, "dock.json")), "partial scan never writes default pins or migrates a profile");
        Check(controller.PinApp(desktop[0].Key), "pinning is available while the full scan is pending");
        complete.SetResult(new(SystemPlaces.All.ToArray(), new()));
        PumpUntil(() => scan.IsCompleted, 1500);
        Check(scan.IsCompletedSuccessfully && !controller.IsLoading && controller.Cards(LauncherScope.SystemPlaces, null, "").Length == 8
            && profile.Load().State.Pinned.SequenceEqual([desktop[0].Key]), "final scan retains changes made during startup");
    }

    private static void GridChecks(DockController controller)
    {
        var panel = controller.Panel;
        var grid = panel.AppRows;
        panel.PrepareToShow(false);
        Draw(panel.RootCard, 850, 570);
        var first = Find<LauncherTile>(grid).First(t => t.Visibility == Visibility.Visible);
        var count = grid.RealizedCount;
        Check(grid.ScrollOwner == panel.AppScroll && grid.ExtentHeight > grid.ViewportHeight &&
            count > 0 && count < grid.Items.Count / 2, "the grid realizes only the visible viewport");
        Draw(panel.RootCard, 1350, 780);
        Check(Find<LauncherTile>(grid).Contains(first) && first.Visibility == Visibility.Visible
            && grid.RealizedCount > count, "increasing the column count retains visible tile instances");
        var pool = Find<LauncherTile>(grid).ToHashSet();
        var last = grid.Items.Count - 1;
        panel.AppScroll.ScrollToEnd();
        Draw(panel.RootCard, 1350, 780);
        Check(grid.IsRealized(last) && !grid.IsRealized(0) && grid.VerticalOffset > 0, "scrolling reaches the final item");
        Check(Find<LauncherTile>(grid).Count() <= pool.Count + 14, "scrolling through the list reuses controls");
        Invoke(panel, "SetSelectedIndex", 0);
        Draw(panel.RootCard, 1350, 780);
        Check(grid.IsRealized(0) && grid.VerticalOffset == 0 && panel.SelectedKey == DockController.ItemKey(grid.Items[0]),
            "keyboard selection scrolls a recycled tile back into view");
        grid.SetVerticalOffset(125);
        Draw(panel.RootCard, 850, 570);
        var keys = Find<LauncherTile>(grid).Where(t => t.Visibility == Visibility.Visible).Select(t => t.DataContext).ToArray();
        Check(keys.Length == grid.RealizedCount && keys.Distinct().Count() == keys.Length && keys.All(item => item is LauncherItem),
            "changing size at a partial offset keeps unique live cards");
        controller.Preview(controller.Settings with { Density = GridDensity.Spacious });
        panel.PrepareToShow(false);
        Draw(panel.RootCard, 850, 570);
        Check(grid.RealizedCount < count && grid.ViewportHeight <= 570, "a larger density recalculates the visible rows");
        controller.Preview(null);
        panel.PrepareToShow(false);
        panel.CategoryTabs.SelectedIndex = 1;
        Draw(panel.RootCard, 850, 570);
        Check(grid.RealizedCount == 0 && grid.VerticalOffset == 0, "empty category releases active items and resets scroll");
        panel.CategoryTabs.SelectedIndex = 0;
        Draw(panel.RootCard, 850, 570);
    }

    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void PumpUntil(Func<bool> done, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!done() && Environment.TickCount64 < deadline)
        {
            Pump();
            Thread.Sleep(8);
        }
        Pump();
    }

    private static void NativeDock(DockController c)
    {
        var dock = new DockView(c);
        var create = typeof(DesktopLayer).GetMethod("CreateWindow", BindingFlags.NonPublic | BindingFlags.Static)!;
        using var host = (HwndSource)create.Invoke(null, [new System.Drawing.Rectangle(-28000,-28000,916,90), dock])!;
        Pump();
        Draw(dock,916,90);
        Color Surface() => ((LinearGradientBrush)dock.GlassStrip.Background).GradientStops[0].Color;
        var initial = Surface();
        c.Preview(c.Settings with { Theme = Appearance.Light });
        Pump();
        Console.WriteLine($"Native Dock: {initial} -> {Surface()}, app theme light = {SystemTheme.Light}, loaded = {dock.IsLoaded}");
        Check(initial != Surface() && Surface().R > 210, "native Dock changes with the live theme");
        c.Preview(c.Settings with { Theme = Appearance.Light, DockStyle = DockLook.Dark });
        Pump();
        Check(SystemTheme.Light && Surface() == initial, "independent dark Dock on light application");
        c.Preview(c.Settings with { Theme = Appearance.Dark, DockStyle = DockLook.Light });
        Pump();
        Check(!SystemTheme.Light && Surface().R > 210, "independent light Dock on dark application");
        c.Preview(c.Settings with { MaxPinned = 1 });
        Pump();
        Check(dock.FixedApps.Items.Count == 1 && dock.MoreFixed.IsVisible, "overflow does not consume the last visible pin");
        c.Preview(null);
        Pump();
        Check(Surface() == initial, "cancel restores native Dock");
        DockMenus(dock, c);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private static void DockMenus(DockView dock, DockController c)
    {
        var anchor = dock.ManagerButton;
        var menu = anchor.ContextMenu;
        menu.Opacity = 0;
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Top;
        static object? Watcher() => typeof(MenuLifetime).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        void Open()
        {
            Invoke(dock, "ManagerMenuOpening", anchor, null);
            menu.IsOpen = true;
            Pump();
            if (!menu.IsOpen || menu.StaysOpen || !menu.IsLoaded || Watcher() is null) throw new InvalidOperationException("Dock popup did not open");
        }
        var owner = new Window { Left = -28000, Top = -28000, Width = 140, Height = 100, ShowInTaskbar = false, Opacity = 0 };
        owner.Show();
        owner.Activate();
        Pump();
        var previous = GetForegroundWindow();
        Open();
        Check(GetForegroundWindow() == previous && GetForegroundWindow() != ((HwndSource)PresentationSource.FromVisual(menu)!).Handle,
            "Dock menu leaves the foreground window untouched");
        var styles = menu.Items.OfType<MenuItem>().Single(i => ((TextBlock)i.Header).Text == "底栏外观");
        styles.IsSubmenuOpen = true;
        var light = (MenuItem)styles.Items[(int)DockLook.Light];
        PumpUntil(() => light.IsLoaded && light.ActualWidth > 24 && light.ActualHeight > 12 &&
            PresentationSource.FromVisual(light) != null, 700);
        Check(menu.IsOpen && styles.IsSubmenuOpen && light.IsLoaded,
            $"submenu is attached before hit testing (parent={menu.IsOpen}, submenu={styles.IsSubmenuOpen}, loaded={light.IsLoaded})");
        Check(styles.IsSubmenuOpen && MenuLifetime.Contains(menu, light.PointToScreen(new Point(12, 12)))
            && !MenuLifetime.Contains(menu, new Point(-100000, -100000)), "submenu clicks are inside, outside clicks are distinct");
        Invoke(Watcher()!, "InspectInput", IntPtr.Zero, false, light.PointToScreen(new Point(12, 12)));
        Check(menu.IsOpen && styles.IsSubmenuOpen, "entering a submenu keeps the parent open");
        light.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
        Check(c.Settings.DockStyle == DockLook.Light && new DockStore(c.DirectoryPath).Load().State.Settings.DockStyle == DockLook.Light,
            "Dock submenu changes persist directly");
        Check(!menu.IsOpen && Watcher() is null, "selecting an action closes the menu and releases input tracking");
        c.UpdateSettings(c.Settings with { DockStyle = DockLook.FollowTheme }, "reset");
        Open();
        var source = (HwndSource)PresentationSource.FromVisual(menu)!;
        menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Pump();
        Check(!menu.IsOpen, "Escape dismisses the popup");
        Open();
        SendMessage(((HwndSource)PresentationSource.FromVisual(menu)!).Handle, 0x001F, IntPtr.Zero, IntPtr.Zero);
        Pump();
        Check(!menu.IsOpen, "Windows cancel mode dismisses the popup");
        Open();
        SendMessage(((HwndSource)PresentationSource.FromVisual(menu)!).Handle, 0x001C, IntPtr.Zero, IntPtr.Zero);
        Pump();
        Check(!menu.IsOpen, "window switch notification dismisses the popup");
        Open();
        Invoke(Watcher()!, "InspectInput", IntPtr.Zero, false, new Point(-100000, -100000));
        Pump();
        Check(!menu.IsOpen && Watcher() is null, "outside click closes even with no foreground change");
        Open();
        Invoke(Watcher()!, "InspectInput", new IntPtr(-1), false, null);
        Pump();
        Check(!menu.IsOpen, "foreground changes close the menu even without WPF deactivation");
        Open();
        var appButton = Find<Button>(dock).First(b => b.DataContext is AppCard && b.ContextMenu is not null);
        Invoke(dock, "AppMenuOpening", appButton, null);
        var appMenu = appButton.ContextMenu;
        appMenu.Opacity = 0;
        appMenu.PlacementTarget = appButton;
        appMenu.IsOpen = true;
        Pump();
        Check(!menu.IsOpen && appMenu.IsOpen, "an app menu replaces the manager menu");
        Invoke(Watcher()!, "InspectInput", IntPtr.Zero, false, new Point(-100000, -100000));
        Pump();
        Check(!appMenu.IsOpen, "outside click closes the application menu");
        Invoke(dock, "Render");
        Pump();
        Check(ReferenceEquals(appButton, Find<Button>(dock).First(b => b.DataContext is AppCard && b.ContextMenu is not null)),
            "unchanged Dock keeps its icon visuals after dismissal");
        var host = PresentationSource.FromVisual(dock);
        var strip = dock.GlassStrip.Background;
        var margin = dock.GlassStrip.Margin;
        var hidden = 0;
        var focusKept = true;
        dock.IsVisibleChanged += (_, e) => { if (e.NewValue is false) hidden++; };
        for (var i = 0; i < 5; i++)
        {
            // Measure each dismissal separately from the synthetic activation changes above.
            var before = GetForegroundWindow();
            Open();
            focusKept &= GetForegroundWindow() == before;
            Invoke(Watcher()!, "InspectInput", IntPtr.Zero, false, new Point(-100000, -100000));
            Pump();
            focusKept &= GetForegroundWindow() == before;
        }
        Check(focusKept, "five consecutive Dock menu opens and dismissals keep the foreground");
        Check(hidden == 0 && Watcher() is null &&
            ReferenceEquals(host, PresentationSource.FromVisual(dock)) && ReferenceEquals(strip, dock.GlassStrip.Background)
            && margin == dock.GlassStrip.Margin, "repeated dismissals preserve native Dock visibility, layout and brush");
        Open();
        var outside = new Window { Left = -28000, Top = -28000, Width = 200, Height = 100, ShowInTaskbar = false, Opacity = 0 };
        try
        {
            outside.Show();
            outside.Activate();
            PumpUntil(() => !menu.IsOpen, 900);
            Check(!menu.IsOpen && Watcher() is null, "activating another real WPF window dismisses the menu");
        }
        finally { outside.Close(); }
        owner.Close();
        Open();
        anchor.Visibility = Visibility.Collapsed;
        Pump();
        Check(!menu.IsOpen, "hidden anchor dismisses the popup");
        anchor.Visibility = Visibility.Visible;
        Pump();
    }

    private static void WindowEvents(DockController c)
    {
        using (var original = new GlobalHotkey())
        using (var other = new GlobalHotkey())
        {
            const string first = "Ctrl+Alt+Shift+F22";
            const string second = "Ctrl+Alt+Shift+F23";
            Check(original.TryRegister(first, out _) && other.TryRegister(second, out _), "two independent global gestures");
            Check(!original.TryRegister(second, out var error) && error is not null
                && original.CurrentGesture == first, "conflict keeps existing hotkey");
            var store = new DockStore(Path.Combine(c.DirectoryPath, "conflict"));
            using (var blocked = new DockController(store, DockState.Empty() with { Settings = new() { Hotkey = second, MaxPinned = 3 } }, null))
            {
                var settings = new SettingsDialog(blocked) { ShowInTaskbar = false, Opacity = 0, Left = -28000, Top = -28000,
                    WindowStartupLocation = WindowStartupLocation.Manual };
                settings.Loaded += (_, _) =>
                {
                    settings.DockStyleBox.SelectedIndex = (int)DockLook.Light;
                    Invoke(settings, "Save", settings, new RoutedEventArgs());
                    if (settings.IsVisible) settings.Close();
                };
                Check(settings.ShowDialog() == true && store.Load().State.Settings is { Hotkey: second, DockStyle: DockLook.Light, MaxPinned: 3 },
                    "unavailable unchanged hotkey and old pin count survive saving a new Dock color");
            }
            other.Dispose();
            Check(!original.TryRegister(second, out _, () => false) && original.CurrentGesture == first, "failed settings write rolls hotkey back");
            Check(original.TryRegister(second, out _) && original.CurrentGesture == second, "freed gesture registers");
        }
        var panel = c.Panel;
        panel.Left = -28000;
        panel.Top = -28000;
        panel.Width = 780;
        panel.Height = 520;
        panel.ShowActivated = false;
        panel.Topmost = false;
        panel.Opacity = 0;
        panel.Show();
        Pump();
        Check(Grid.GetRow(panel.SearchHost) == 1, "narrow layout moves search down");
        panel.SearchBox.Text = "应用";
        Pump();
        Check(panel.Results.Items.Count == 96 && panel.SelectedKey == "program0", "dispatcher renders large result list");
        void KeyPress(Key key)
        {
            var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            panel.RaiseEvent(input);
            Pump();
        }
        KeyPress(Key.Down);
        Check(panel.SelectedKey == "program1", "Down moves a single result");
        KeyPress(Key.Up);
        Check(panel.SelectedKey == "program0", "Up returns to the first hit");
        Invoke(panel, "SetSelectedIndex", 63);
        Pump();
        Check(panel.Results.SelectedIndex == 63 && panel.SelectedKey == "program63", "virtual result selection tracks scrolling");
        KeyPress(Key.Escape);
        Check(panel.SearchBox.Text == "" && panel.AppRows.IsVisible, "Escape returns to the grid");
        Invoke(panel, "SelectAllBatch", panel, new RoutedEventArgs());
        Pump();
        Check(panel.IsSelecting && panel.BatchCount.Text == "已选 100 项", "select all includes only visible folder members");
        Check(Find<LauncherTile>(panel).Any(tile => tile.CheckBadge.Visibility == Visibility.Visible), "selection badges loaded");
        Invoke(panel, "ExitSelection");
        var folder = c.Cards(LauncherScope.Desktop, null, "").OfType<FolderCard>().Single();
        var filtered = new FolderWindow(panel,folder) { Left = -28000, Top = -28000, Opacity = 0, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Topmost = false };
        filtered.Show();
        Pump();
        Check(filtered.FilterBanner.IsVisible && filtered.Members.Items.Count == 1, "filtered folder banner shows matching items only");
        filtered.Close();
        var host = new Window { ShowInTaskbar = false, ShowActivated = false, Left = -28000, Top = -28000,
            Width = 916, Height = 130, Opacity = 0 };
        var dock = new DockView(c);
        host.Content = dock;
        host.Show();
        Pump();
        Invoke(dock, "Magnify", (double?)450);
        var buttons = Find<Button>(dock).Where(b => b.IsVisible && b.Template?.FindName("IconScale", b) != null).ToArray();
        Check(buttons.Length >= 3, "loaded Dock templates contain independent transforms");
        if (SystemTheme.Animate)
            Check(buttons.Count(b => ((ScaleTransform)b.Template.FindName("IconScale", b)).ScaleX > 1
                || (double)((ScaleTransform)b.Template.FindName("IconScale", b)).GetAnimationBaseValue(ScaleTransform.ScaleXProperty) > 1) >= 2,
                "neighboring icons magnify together");
        Invoke(dock, "Magnify", (object?)null);
        Check(dock.IsLoaded && dock.FixedApps.Items.Count > 0, "loaded Dock handles wave transforms");
        c.Preview(c.Settings with { Theme = Appearance.Light, Density = GridDensity.Spacious, MaxRecent = 0 });
        Pump();
        Check(dock.RightMode.Visibility == Visibility.Collapsed && SystemTheme.Light, "open windows respond to preview");
        c.Preview(null);
        host.Close();
        ModeChanges(c);
        panel.Hide();
        Pump();
    }

    private static void ModeChanges(DockController c)
    {
        var small = new System.Drawing.Rectangle(-1280, 180, 800, 500);
        var large = new System.Drawing.Rectangle(-1920, 0, 1920, 1080);
        Check(MainWindow.InterpolateBounds(small, large, 0) == small && MainWindow.InterpolateBounds(small, large, 1) == large
            && MainWindow.InterpolateBounds(small, large, 0.5) == new System.Drawing.Rectangle(-1600, 90, 1360, 790),
            "mode transition handles monitors with negative coordinates");
        var panel = c.Panel;
        var options = c.Settings;
        panel.IsHitTestVisible = false;
        PumpUntil(() => panel.Stage.Effect is null, 400);
        var widthChanges = 0;
        var last = panel.AppRows.Items.Count - 1;
        Invoke(panel, "SetSelectedIndex", last);
        Pump();
        var anchor = panel.SelectedKey;
        panel.SizeChanged += (_, _) => widthChanges++;
        void Toggle() => Invoke(panel, "ToggleWindowMode", panel, new RoutedEventArgs());
        Toggle();
        var stored = c.Settings.PanelBounds;
        Check(stored is not null && c.Settings.PanelFullscreen && panel.ChangingMode == SystemTheme.Animate, "entering fullscreen remembers normal bounds");
        PumpUntil(() => !panel.ChangingMode, 1600);
        Check(!panel.ChangingMode && panel.AppArea.Opacity == 1 && panel.ResizeMode == ResizeMode.NoResize
            && panel.DockReserve.Height.Value == 112, "fullscreen settles with the Dock reserved");
        Check(panel.AppRows.IsRealized(last) && panel.SelectedKey == anchor, "fullscreen keeps selected item in view");
        if (SystemTheme.Animate)
        {
            Check(widthChanges > 1, $"native placement moves through multiple sizes ({widthChanges})");
            Toggle();
            var reversed = false;
            var reverse = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(60) };
            reverse.Tick += (_, _) =>
            {
                reverse.Stop();
                reversed = panel.ChangingMode;
                Toggle();
            };
            reverse.Start();
            PumpUntil(() => !panel.ChangingMode, 1500);
            reverse.Stop();
            Check(reversed && c.Settings.PanelFullscreen && c.Settings.PanelBounds == stored && !panel.ChangingMode, "reversing mid-transition retains original window placement");
        }
        Toggle();
        PumpUntil(() => !panel.ChangingMode, 1500);
        Check(!c.Settings.PanelFullscreen && panel.ResizeMode == ResizeMode.CanResize && panel.DockReserve.Height.Value == 16
            && panel.AppRows.RenderTransform.Value.IsIdentity && panel.AppArea.LayoutTransform.Value.IsIdentity,
            "normal window regains resizing and full opacity");
        Check(panel.AppRows.IsRealized(last) && panel.SelectedKey == anchor, "restoring the window preserves the selected item");
        panel.SearchBox.Text = "应用";
        Pump();
        Invoke(panel, "SetSelectedIndex", 6);
        Toggle();
        PumpUntil(() => !panel.ChangingMode, 1600);
        Check(panel.SelectedKey == "program6" && panel.SearchBox.Text == "应用" && panel.AppArea.Opacity == 1,
            "window mode preserves the active search and selection");
        Toggle();
        PumpUntil(() => !panel.ChangingMode, 1600);
        panel.SearchBox.Clear();
        Pump();
        c.Preview(c.Settings with { Motion = false });
        Toggle();
        Check(!panel.ChangingMode && c.Settings.PanelFullscreen, "reduced motion bypasses transitions");
        Toggle();
        c.Preview(null);
        Toggle();
        panel.HideAnimated();
        PumpUntil(() => !panel.IsVisible, 1400);
        Check(!panel.ChangingMode && !panel.IsVisible, "closing mid-transition releases the rendering callback");
        c.UpdateSettings(options, "reset");
    }

    private static void Catalog(string root)
    {
        var dir = new ManualApp(Guid.NewGuid(), "测试目录", root, Kind: EntryKind.Directory);
        var catalog = AppCatalog.ReadAsync(new DockStore(root), [dir]).GetAwaiter().GetResult();
        Check(catalog.Apps.Count(c => c.ManualId == dir.Id) == 1, "Windows shell scan with folder favorite");
        Check(catalog.Apps.DistinctBy(c => c.Key).Count() == catalog.Apps.Length, "real catalog keys are unique");
        var direct = catalog.Apps.Where(a => a.Uninstall is { Direct: true }).ToArray();
        var registry = AppCatalog.ReadUninstallIndex();
        Check(direct.Where(a => a.Uninstall!.Command != null).All(a => AppCatalog.StillRegistered(a, a.Uninstall!, registry)
            && File.Exists(a.Uninstall!.Command!.FileName)), "real registry matches revalidate without executing anything");
        Check(direct.All(a => a.Kind == EntryKind.Application && !a.IsMissing
            && (a.Uninstall!.PackageId == null || a.Uninstall.PackageId == a.ShellId)), "real direct entries use app identity and matching package IDs");
        Console.WriteLine($"Uninstall entries: desktop {direct.Count(a => a.Uninstall!.Command != null)}, package {direct.Count(a => a.Uninstall!.PackageId != null)}, fallback {catalog.Apps.Count(a => a.Uninstall is { Direct: false })}");
        var locations = catalog.Apps.Where(a => a.Kind == EntryKind.SystemPlace).ToArray();
        Check(locations.Length == 8, "real Windows catalog exposes system places");
        using var icons = new ShellIcons();
        foreach (var place in locations)
        {
            var pidl = WindowsApps.ResolveSystemPlace(place.Key);
            Marshal.FreeCoTaskMem(pidl);
            var icon = icons.GetAsync(place.IconPath).WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult();
            Check(icon is { PixelWidth: > 0 } && place.LocationPath is null, $"Windows resolves {place.Name} with icon");
        }
        Check(!catalog.Apps.Any(a => a.ShellId == "Microsoft.Windows.ControlPanel" && !a.IsManual), "no duplicate Windows Control Panel shell entry");
        using var controller = new DockController(new DockStore(Path.Combine(root, "rescans")),
            DockState.Empty() with { Initialized = true, Settings = new() { Hotkey = "" } }, null);
        var scan = controller.RefreshAsync(silentIfUnchanged: true);
        _ = controller.RefreshAsync(report: true);
        PumpUntil(() => scan.IsCompleted, 20000);
        Check(scan.IsCompletedSuccessfully && controller.Status.StartsWith("已刷新") && !controller.IsLoading,
            "manual refresh during automatic scanning still refreshes icons and reports completion");
    }
}
