using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using DesktopOrganizer.Core;
using DesktopOrganizer.Ui;

namespace DesktopOrganizer.Tests;

internal static partial class Program
{
    private static void DesktopChecks(string root, bool windows)
    {
        var desktop = Directory.CreateDirectory(Path.Combine(root, "Desktop")).FullName;
        var store = new DockStore(Path.Combine(root, "desktop-profile")) { DesktopPath = desktop };
        var target = Path.Combine(root, "Archive");
        string NewFile(string ext, string name) =>
            DesktopFiles.Create(desktop, DesktopFiles.Templates.Single(t => t.Extension == ext), name);
        bool Blocked(Action run)
        {
            try { run(); return false; }
            catch (IOException) { return true; }
        }

        var doc = NewFile(".docx", "工作笔记.docx");
        var book = NewFile(".xlsx", "项目预算");
        var folder = NewFile("", "参考资料");
        var text = NewFile(".txt", "每周计划");
        File.WriteAllText(text, "中文测试\n" + new string('A', 26000));
        File.WriteAllText(Path.Combine(folder, "子目录内容.txt"), "child");
        Check(doc.EndsWith(".docx") && book.EndsWith(".xlsx") && Directory.Exists(folder) &&
            File.Exists(NewFile(".md", "会议记录")) && File.Exists(NewFile(".csv", "数据")), "desktop creates actual folder and five file types");
        Check(Blocked(() => NewFile(".txt", "每周计划")) && File.ReadAllText(text).StartsWith("中文测试")
            && Blocked(() => NewFile("", "参考资料")), "never overwrite an existing file or directory");
        Check(new[] { @"..\bad", "CON", "Nul.xlsx", "con .txt", "..", "a:b", "bad.", "COM2", "A/B", "~$temp", "name>" }
            .All(name => Blocked(() => NewFile(".txt", name))), "creation rejects reserved names, traversal and streams");
        Check(DesktopFiles.AvailableName(desktop, "项目预算.xlsx", false) == "项目预算 (2).xlsx", "new item suggests available numbered name");

        static XDocument Part(ZipArchive zip, string name)
        {
            using var stream = zip.GetEntry(name)!.Open();
            return XDocument.Load(stream);
        }
        using (var zip = ZipFile.OpenRead(doc))
            Check(Part(zip, "word/document.xml").Descendants().Any(n => n.Name.LocalName == "p")
                && Part(zip, "_rels/.rels").Root!.Elements().Single().Attribute("Target")!.Value == "word/document.xml",
                "Word package contains a document with an editable paragraph");
        using (var zip = ZipFile.OpenRead(book))
            Check(Part(zip, "xl/workbook.xml").Descendants().Any(n => n.Name.LocalName == "sheet")
                && Part(zip, "xl/_rels/workbook.xml.rels").Root!.Elements().Single().Attribute("Target")!.Value == "worksheets/sheet1.xml"
                && Part(zip, "xl/worksheets/sheet1.xml").Root!.Elements().Single().Name.LocalName == "sheetData",
                "Excel package wires up an empty worksheet");
        var start = WindowsApps.OpenInfo(doc, doc);
        Check(start.UseShellExecute && start.FileName == doc && start.Verb == "" && start.Arguments == ""
            && start.WorkingDirectory == desktop, "default-open delegates the full filename to the Windows shell");

        File.WriteAllText(Path.Combine(desktop, "~$锁定.docx"), "lock");
        File.WriteAllText(Path.Combine(desktop, "desktop.ini"), "config");
        File.WriteAllText(Path.Combine(desktop, "link.url"), "[InternetShortcut]");
        var hidden = NewFile(".txt", "不可见");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        var photo = Path.Combine(desktop, "图片.png");
        using (var stream = File.Create(photo))
        {
            var image = new PngBitmapEncoder();
            image.Frames.Add(BitmapFrame.Create(BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[64], 16)));
            image.Save(stream);
        }
        var pdf = Path.Combine(desktop, "阅读.pdf");
        ExamplePdf(pdf);
        var manual = new ManualApp(Guid.NewGuid(), "项目预算.xlsx", book, Kind: EntryKind.Document);
        var favorite = AppCatalog.Favorite(manual);
        var apps = new Dictionary<string, CatalogApp> { [favorite.Key] = favorite };
        var aliases = new Dictionary<string, string>();
        AppCatalog.IncludeDesktopFiles(DesktopFiles.Entries(desktop), apps, aliases);
        CatalogApp App(string path) => apps.Values.Single(a => a.LaunchPath == path);
        Check(apps.Count == 8 && apps.Values.All(a => a.IsDesktopFile && a.IsDesktop) && App(folder).Kind == EntryKind.Directory,
            "desktop indexes top-level files and folders, omitting shortcuts, hidden items and Office locks");
        Check(App(book).IsManual && aliases[AppCatalog.DesktopKey(book)] == favorite.Key,
            "desktop favorites are unique and take over prior references");
        FilePreview Read(string file, int page = 0) => FilePreview.ReadAsync(App(file), page, CancellationToken.None).GetAwaiter().GetResult();
        Check(Read(doc).Text == "空白文档" && Read(book).Text == "空白工作表", "Office preview reads the new packages");
        Check(Read(text).Text is { Length: < 24100 } sample && sample.StartsWith("中文测试") && sample.EndsWith("仅显示部分内容"),
            "text previews preserve Unicode and cap content");
        Check(Read(folder).Text!.Contains("子目录内容.txt") && Read(photo).Image is { IsFrozen: true, PixelWidth: 4 },
            "folder listing and image decoding work off the UI thread");
        Check(Read(pdf) is { Pages: 2, Image.IsFrozen: true } && Read(pdf, 1).Image is { PixelWidth: > 0 },
            "Windows PDF preview renders both pages");
        using (File.Open(pdf, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(true, "PDF preview releases the original");
        var state = DockState.Empty() with { Settings = new() { Hotkey = "" }, Initialized = true, Manual = [manual] };
        var opened = new List<string>();
        using var controller = new DockController(store, state, null, (item, _) =>
        {
            opened.Add(item.LaunchPath);
            return System.Threading.Tasks.Task.CompletedTask;
        });
        typeof(DockController).GetField("_catalog", PrivateInstance)!.SetValue(controller, apps.Values.ToArray());
        Invoke(controller, "InvalidateViews");
        var panel = controller.Panel;
        panel.PrepareToShow(false);
        Draw(panel.RootCard, 1000, 650);
        var menu = new ContextMenu();
        controller.FillDesktopMenu(menu);
        Check(menu.Items[0] is MenuItem submenu && submenu.Items.OfType<MenuItem>().Count() == 6 &&
            panel.IsDesktopBackground(panel.AppArea) && !panel.IsDesktopBackground(panel.SearchBox)
            && !panel.IsDesktopBackground(Find<LauncherTile>(panel.AppRows).First().OpenTile),
            "blank desktop menu lists all templates and leaves icon and search clicks alone");
        var inbox = controller.Cards(LauncherScope.Inbox, null, "").OfType<AppCard>().ToArray();
        var first = inbox.Single(c => c.App.LaunchPath == doc);
        var second = inbox.Single(c => c.App.LaunchPath == book);
        var iconMenu = new ContextMenu();
        controller.FillMenu(iconMenu, first);
        var actions = iconMenu.Items.OfType<MenuItem>().Select(i => (i.Header as TextBlock)?.Text).ToArray();
        Check(new[] { "加入收藏", "归档到…", "快速预览", "固定到底栏左侧", "移入回收站…", "在当前空间隐藏" }.All(actions.Contains) && !actions.Contains("卸载…"),
            "desktop file actions are separate from app management");
        Check(controller.CanRecycle([first.App.Key, second.App.Key]) && !controller.CanRecycle([first.App.Key, "missing"]),
            "only complete, eligible selections can be recycled");
        Check(RecycleItem.Inspect(doc, store.DirectoryPath, []) is { Directory: false, FileId: > 0 } &&
            RecycleItem.Inspect(folder, store.DirectoryPath, []).Directory &&
            Blocked(() => RecycleItem.Inspect(folder, Path.Combine(folder, "data"), [])) &&
            Blocked(() => RecycleItem.Inspect(@"\\server\share\file", store.DirectoryPath, [])),
            "identify local files and folders but refuse profile ancestors and network shares");
        var shortcut = first.App with { IsDesktopFile = false, SourcePath = Path.Combine(desktop, "demo.lnk"), Kind = EntryKind.Application };
        Check(RecycleItem.Source(shortcut, desktop) == shortcut.SourcePath &&
            RecycleItem.Source(shortcut with { IsMissing = true }, desktop) == shortcut.SourcePath &&
            RecycleItem.Source(shortcut with { SourcePath = Path.Combine(root, "demo.lnk") }, desktop) == null &&
            RecycleItem.Source(first.App with { LaunchPath = Path.Combine(folder, "child") }, desktop) == null &&
            RecycleItem.Source(first.App with { IsMissing = true }, desktop) == null,
            "only the personal desktop shortcut itself is eligible, never a target or nested file");
        var original = RecycleItem.Inspect(doc, store.DirectoryPath, []);
        var otherPath = Path.Combine(root, "original.docx");
        File.Move(doc, otherPath);
        File.Copy(otherPath, doc);
        Check(original != RecycleItem.Inspect(doc, store.DirectoryPath, []),
            "a replacement at the same path does not match the reviewed file identity");
        var confirmation = new ConfirmActionDialog(null, "移入回收站", "2 个桌面项目", [doc, book], "操作前检查路径", "移入回收站");
        Draw(confirmation.RootCard, 480, 400);
        Check(confirmation.CancelButton.IsDefault && !confirmation.ConfirmButton.IsDefault && confirmation.Details.Items.Count == 2,
            "recycle dialog shows the selection and defaults to cancel");
        confirmation.Close();
        var tile = Find<LauncherTile>(panel.AppRows).First(t => t.DataContext is AppCard a && a.App.Key == first.App.Key);
        void ClickFile(int count)
        {
            var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left);
            typeof(MouseButtonEventArgs).GetProperty("ClickCount")!.SetValue(down, count);
            Invoke(tile, "BeginDrag", tile.OpenTile, down);
            tile.OpenTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        ClickFile(1);
        Check(panel.SelectedKey == first.App.Key && opened.Count == 0, "one file click only selects");
        ClickFile(2);
        Check(opened.SequenceEqual([doc]), "second press dispatches the original document exactly once");
        panel.CategoryTabs.SelectedIndex = 1;
        Draw(panel.RootCard, 940, 625);
        Check(panel.TypeFilter.Items.Count == 7 && panel.TypeFilter.Visibility == Visibility.Visible && !panel.FlatView,
            "inbox shows type tabs and keeps virtual folder drag enabled");
        Draw(panel.RootCard, 600, 480);
        Check(panel.FilterButton.Visibility == Visibility.Visible && panel.TypeFilter.Visibility == Visibility.Collapsed,
            "small windows replace clipped categories with a drop-down");
        Invoke(panel, "ArchiveSelected", panel.ArchiveButton, new RoutedEventArgs());
        Invoke(panel, "SelectAllBatch", panel, new RoutedEventArgs());
        Draw(panel.RootCard, 600, 480);
        Check(panel.BatchArchive.Visibility == Visibility.Visible && panel.BatchRecycle.Visibility == Visibility.Visible &&
            panel.FileBar.Visibility == Visibility.Collapsed && panel.BatchBar.ActualWidth <= 504,
            "multi-select file actions include archive and recycle in a narrow window");
        Invoke(panel, "ExitSelection");
        panel.TypeFilter.SelectedIndex = 1;
        Draw(panel.RootCard, 940, 625);
        Check(Find<LauncherTile>(panel.AppRows).Count(t => t.DataContext is AppCard) == 1, "image filter narrows the grid");
        panel.TypeFilter.SelectedIndex = 0;
        Check(controller.GroupApp(first.App.Key, second) && controller.Cards(LauncherScope.Inbox, null, "")
            .OfType<FolderCard>().Single().Apps.Length == 2 && controller.Cards(LauncherScope.Desktop, null, "")
            .OfType<FolderCard>().Single().Apps.Length == 2 && File.Exists(doc) && File.Exists(book),
            "dropping a file onto another groups both views without moving originals");
        Check(controller.PinApp(first.App.Key), "desktop file pins before archiving");
        var before = store.Load().State;
        var previous = before.Snapshot() with { Id = Guid.NewGuid(), Name = "另一个空间" };
        before = before with { OtherWorkspaces = [previous] };
        var dialog = new ArchiveDialog(desktop, [first.App, second.App], target);
        Draw(dialog.RootCard, 550, 490);
        Check(dialog.Moves.Length == 2 && !Directory.Exists(target), "archive preview does not write to disk");
        dialog.Close();
        var preview = new FilePreviewWindow(App(doc));
        Draw(preview.RootCard, 754, 576);
        preview.Close();
        Check(Blocked(() => DesktopArchive.Plan(desktop, [App(folder)], Path.Combine(folder, "嵌套"), false)),
            "cannot archive a directory into itself");

        var docs = Directory.CreateDirectory(Path.Combine(target, "文档")).FullName;
        var old = Path.Combine(docs, Path.GetFileName(doc));
        File.WriteAllText(old, "原件");
        var moves = DesktopArchive.Plan(desktop, [App(doc), App(book), App(folder)], target, true);
        Check(moves[0].Renamed && moves[0].ResultName == "工作笔记 (2).docx" && !moves[1].Renamed, "archive preview numbers collisions");
        var updated = DesktopArchive.UpdateState(before, moves, false);
        Check(Blocked(() => DesktopArchive.Apply(moves, false, () => false)) && File.Exists(doc) &&
            File.Exists(book) && Directory.Exists(folder), "config save failure rolls back the whole move");
        var history = DesktopArchive.Apply(moves, false, () => { store.Save(updated); return true; });
        var saved = store.Load().State;
        var key = AppCatalog.ManualKey(moves[0].Favorite);
        Check(!File.Exists(doc) && !Directory.Exists(folder) && File.ReadAllText(old) == "原件" && File.Exists(moves[0].Destination)
            && File.Exists(Path.Combine(moves[2].Destination, "子目录内容.txt")), "archive physically moves originals without overwriting files");
        Check(saved.Manual.Length == 3 && saved.Pinned.Single() == key && saved.OtherWorkspaces.Single().Pinned.Single() == key
            && saved.Folders.Single().AppKeys.Contains(key), "archive retains pins and group membership across spaces");
        File.WriteAllText(doc, "另一个文件");
        Check(Blocked(() => DesktopArchive.Apply(history, true, () => true)) && File.ReadAllText(doc) == "另一个文件" &&
            !File.Exists(book) && File.Exists(history[1].Destination), "undo aborts the entire batch if an original path is occupied");
        File.Move(doc, Path.Combine(root, "另一个文件.docx"));
        var restored = DesktopArchive.UpdateState(saved, history, true);
        DesktopArchive.Apply(history, true, () => { store.Save(restored); return true; });
        Check(File.Exists(doc) && File.Exists(book) && Directory.Exists(folder) && restored.Pinned.SequenceEqual(before.Pinned)
            && restored.Manual.SequenceEqual(before.Manual), "undo restores original files and pre-existing favorite status");
        if (windows) DesktopWindows(controller, store);
    }

    private static void DesktopWindows(DockController controller, DockStore store)
    {
        var panel = controller.Panel;
        panel.Left = -28000;
        panel.Top = -28000;
        panel.Width = 880;
        panel.Height = 580;
        panel.ShowActivated = true;
        panel.Topmost = false;
        panel.Opacity = 0;
        panel.CategoryTabs.SelectedIndex = 0;
        panel.Show();
        panel.Activate();
        Pump();
        if (!panel.IsActive) controller.TogglePinPanelOpen();
        var previewOpened = false;
        var previewClosed = false;
        var original = Path.Combine(store.DesktopPath, "菜单新建.xlsx");
        EventManager.RegisterClassHandler(typeof(ContextMenu), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is ContextMenu popup && popup.PlacementTarget == panel.AppArea) popup.Opacity = 0;
            }));
        EventManager.RegisterClassHandler(typeof(NameDialog), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var dialog = (NameDialog)sender;
                if (dialog.Owner != panel) return;
                dialog.Opacity = 0;
                dialog.Dispatcher.InvokeAsync(() =>
                {
                    dialog.NameField.Text = "菜单新建";
                    Invoke(dialog, "Accept", dialog, new RoutedEventArgs());
                    if (dialog.IsVisible) dialog.Close();
                }, DispatcherPriority.Background);
            }));
        EventManager.RegisterClassHandler(typeof(FilePreviewWindow), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var preview = (FilePreviewWindow)sender;
                if (preview.Owner != panel) return;
                preview.Opacity = 0;
                preview.Dispatcher.InvokeAsync(() =>
                {
                    previewOpened = preview.FileName.Text == Path.GetFileName(original);
                    preview.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(preview)!, 0, Key.Space)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    previewClosed = !preview.IsVisible;
                    if (preview.IsVisible) preview.Close();
                }, DispatcherPriority.Background);
            }));
        ContextMenu? CurrentMenu() => typeof(MainWindow).GetField("_menu", PrivateInstance)!.GetValue(panel) as ContextMenu;
        void RightClick(UIElement surface)
        {
            surface.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                { RoutedEvent = Mouse.PreviewMouseUpEvent });
            Pump();
        }
        RightClick(panel.AppArea);
        var menu = CurrentMenu();
        Check(menu is { IsOpen: true } && menu.PlacementTarget == panel.AppArea, "right-clicking desktop background displays its menu");
        var create = (MenuItem)menu!.Items[0];
        var createSheet = create.Items.OfType<MenuItem>().Single(i => ((TextBlock)i.Header).Text.Contains(".xlsx"));
        createSheet.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
        Check(!controller.IsLoading, "new file appears without waiting for a full shell scan");
        Check(!menu.IsOpen && File.Exists(original) && panel.SelectedKey == AppCatalog.DesktopKey(original),
            "choosing New Excel dismisses the menu, writes to the test desktop and selects the new icon");
        panel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, 0, Key.Space)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Pump();
        Check(previewOpened && previewClosed && panel.DialogDepth == 0, "Space opens the selected file preview, then closes it");
        var archive = Path.Combine(store.DirectoryPath, "archive");
        typeof(DockController).GetField("_archiveLocation", PrivateInstance)!.SetValue(controller, archive);
        var reviewed = 0;
        var moving = false;
        EventManager.RegisterClassHandler(typeof(ArchiveDialog), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var dialog = (ArchiveDialog)sender;
                if (dialog.Owner != panel) return;
                dialog.Opacity = 0;
                dialog.Dispatcher.InvokeAsync(() =>
                {
                    if (dialog.Moves.Length != 1 || dialog.Moves[0].Source != original ||
                        !DesktopArchive.Inside(dialog.Moves[0].Destination, archive))
                    {
                        dialog.Close();
                        return;
                    }
                    reviewed++;
                    dialog.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    moving |= controller.Archiving && !dialog.RootCard.IsEnabled;
                    var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    timeout.Tick += (_, _) =>
                    {
                        if (controller.Archiving) return;
                        timeout.Stop();
                        if (dialog.IsVisible) dialog.Close();
                    };
                    timeout.Start();
                }, DispatcherPriority.Background);
            }));
        var moved = Path.Combine(archive, "文档", Path.GetFileName(original));
        var success = controller.Archive([AppCatalog.DesktopKey(original)]);
        Pump();
        Check(success && moving && controller.CanUndoArchive && !File.Exists(original) && File.Exists(moved) &&
            controller.Cards(LauncherScope.Saved, null, "").OfType<AppCard>().Any(c => c.App.LaunchPath == moved),
            "modal archive action moves in the background and immediately publishes the favorite");
        controller.UndoArchive();
        PumpUntil(() => !controller.IsLoading, 24000);
        Check(reviewed == 2 && !controller.CanUndoArchive && File.Exists(original) && !File.Exists(moved) &&
            controller.Cards(LauncherScope.Inbox, null, "").OfType<AppCard>().Any(c => c.App.LaunchPath == original),
            "reviewed undo restores the desktop while a previous catalog scan was pending");
        panel.CategoryTabs.SelectedIndex = 2;
        RightClick(panel.AppArea);
        Check(CurrentMenu() is null, "background menu does not leak into All");
        panel.Hide();
        Pump();
    }

    private static void ExamplePdf(string path)
    {
        string[] objects = [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] /Resources << >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << >> >>"
        ];
        var data = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(data.Length);
            data.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var start = data.Length;
        data.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (var offset in offsets) data.Append($"{offset:0000000000} 00000 n \n");
        data.Append($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n");
        File.WriteAllText(path, data.ToString(), Encoding.ASCII);
    }
}
