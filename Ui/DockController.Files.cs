using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

internal sealed partial class DockController
{
    private readonly List<ArchiveMove[]> _archives = [];
    private string? _archiveLocation;
    internal bool Archiving { get; private set; }
    internal bool CanUndoArchive => !Archiving && _archives.Count > 0;

    internal void FillDesktopMenu(ContextMenu menu)
    {
        var create = CreateMenuItem("新建", "\uE710");
        FillCreateMenu(create);
        menu.Items.Add(create);
        AddMenuItem(menu, "打开桌面目录", () => TryShellAction(() =>
            WindowsApps.Open(_store.DesktopPath, _store.DesktopPath), "桌面目录"), "\uE8B7");
        AddMenuItem(menu, "刷新", () => _ = RefreshAsync(report: true), "\uE72C");
        if (CanUndoArchive)
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "撤销上次归档…", UndoArchive, "\uE7A7");
        }
    }

    internal void FillCreateMenu(ItemsControl menu)
    {
        foreach (var type in DesktopFiles.Templates)
        {
            var label = type.IsDirectory ? type.Label : $"{type.Label}  ({type.Extension})";
            AddMenuItem(menu, label, () => CreateOnDesktop(type), type.Glyph);
            if (type.IsDirectory) menu.Items.Add(new Separator());
        }
    }

    private void CreateOnDesktop(DesktopTemplate type)
    {
        var desktop = _store.DesktopPath;
        try
        {
            var title = "新建" + type.Label;
            var initial = DesktopFiles.AvailableName(desktop, title + type.Extension, type.IsDirectory);
            var dialog = new NameDialog(title + (type.IsDirectory ? "" : $"  ({type.Extension})"),
                initial[..^type.Extension.Length], 255, name => DesktopFiles.ValidateName(desktop, type, name))
                { Owner = VisiblePanel() };
            if (WithDialog(dialog.ShowDialog) != true) return;
            var path = DesktopFiles.Create(desktop, type, dialog.Value);
            var kind = type.IsDirectory ? EntryKind.Directory : EntryKind.Document;
            var saved = _state.Manual.FirstOrDefault(m => m.Kind == kind &&
                string.Equals(m.SourcePath, path, StringComparison.OrdinalIgnoreCase));
            var item = AppCatalog.DesktopItem(path, kind, saved is null ? null : AppCatalog.Favorite(saved));
            _catalog = _catalog.Where(a => a.Key != item.Key).Append(item)
                .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            InvalidateViews();
            Panel.FileCreated(path);
            Changed?.Invoke(this, EventArgs.Empty);
            SetStatus($"已在桌面新建「{Path.GetFileName(path)}」");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowResult(ex.Message, "无法在桌面新建", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal void PreviewFile(AppCard card)
    {
        var preview = new FilePreviewWindow(card.App) { Owner = VisiblePanel() };
        if (WithDialog(preview.ShowDialog) == true) _ = LaunchAsync(card);
    }

    private void AddFileActions(ContextMenu menu, AppCard card)
    {
        if (card.App is not { IsFileItem: true, IsMissing: false } item) return;
        AddMenuItem(menu, "快速预览", () => PreviewFile(card), "\uE890");
        if (!item.IsDesktopFile) return;
        if (!item.IsManual) AddMenuItem(menu, "加入收藏", () => AddPortableApps([item.LaunchPath]), "\uE734");
        AddMenuItem(menu, "归档到…", () => Archive([item.Key]), "\uE7B8");
    }

    internal bool CanArchive(IEnumerable<string> keys) => keys.All(key =>
        VisibleCards().TryGetValue(key, out var card) && card.App.IsDesktopFile);

    internal bool CanRecycle(IEnumerable<string> keys) => !Archiving && keys.All(key =>
        VisibleCards().TryGetValue(key, out var card) && RecycleItem.Source(card.App, _store.DesktopPath) != null);

    internal async Task<bool> RecycleAsync(string[] keys)
    {
        if (_disposed || keys.Length == 0 || !CanRecycle(keys)) return false;
        var completed = 0;
        var confirmed = false;
        try
        {
            var paths = keys.Select(k => RecycleItem.Source(VisibleCards()[k].App, _store.DesktopPath)!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var items = paths.Select(path => RecycleItem.Inspect(path, DirectoryPath, _state.Manual)).ToArray();
            var summary = items.Length == 1 ? Path.GetFileName(items[0].Path) : $"已选择 {items.Length} 个桌面项目";
            var dialog = new ConfirmActionDialog(VisiblePanel(), "移入回收站", summary,
                items.Select(i => (i.Directory ? "文件夹及其内容  " : DockStore.IsAnyShortcut(i.Path) ? "仅快捷方式  " : "") + i.Path).ToArray(),
                "原件会离开桌面，可在 Windows 回收站还原。无法回收时停止，已移入的项目不会自动移回。", "移入回收站");
            if (WithDialog(dialog.ShowDialog) != true || _disposed || Archiving) return false;
            confirmed = Archiving = true;
            foreach (var item in items)
            {
                var favorites = _state.Manual;
                await AppCatalog.OnShellThread(() => { RecycleBin.Move(item, DirectoryPath, favorites); return true; });
                completed++;
            }
            SetStatus($"已将 {completed} 项移入回收站");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Runtime.InteropServices.ExternalException or InvalidOperationException or InvalidCastException)
        {
            ShowResult((completed == 0 ? "" : $"已移入 {completed} 项，其余操作已停止。\n") + ex.Message,
                "无法完成回收", MessageBoxButton.OK, MessageBoxImage.Warning);
            return completed > 0;
        }
        finally
        {
            if (confirmed)
            {
                Archiving = false;
                await RefreshAsync(silentIfUnchanged: true);
            }
        }
    }

    internal bool Archive(string[] keys)
    {
        if (Archiving || keys.Length == 0 || !CanArchive(keys)) return false;
        var items = keys.Select(k => VisibleCards()[k].App).ToArray();
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var directory = _archiveLocation ?? (documents.Length == 0 ? "" : Path.Combine(documents, "桌面收纳"));
        var dialog = new ArchiveDialog(_store.DesktopPath, items, directory)
            { Owner = VisiblePanel(), Commit = moves => ApplyArchiveAsync(moves, false) };
        if (WithDialog(dialog.ShowDialog) != true) return false;
        _archiveLocation = dialog.Location.Text;
        return true;
    }

    internal void UndoArchive()
    {
        if (!CanUndoArchive) return;
        var dialog = ArchiveDialog.ForUndo(_store.DesktopPath, _archives[^1]);
        dialog.Owner = VisiblePanel();
        dialog.Commit = moves => ApplyArchiveAsync(moves, true);
        WithDialog(dialog.ShowDialog);
    }

    private async Task ApplyArchiveAsync(ArchiveMove[] moves, bool undo)
    {
        if (Archiving) throw new IOException("上一次移动还未完成。");
        Archiving = true;
        try
        {
            if (moves.Any(move => move.DirectoryItem && (DesktopArchive.Inside(_store.DirectoryPath, move.Source)
                || DesktopArchive.Inside(AppContext.BaseDirectory, move.Source))))
                throw new IOException("收纳程序或配置所在的文件夹不能归档。");
            var original = _state;
            var next = DesktopArchive.UpdateState(original, moves, undo);
            // Rebase against the current state if a pending settings/usage write finished during the transfer.
            bool Commit() => Panel.Dispatcher.Invoke(() => !_disposed && SaveRemapped(ReferenceEquals(original, _state)
                ? next : DesktopArchive.UpdateState(_state, moves, undo)));
            var history = await Task.Run(() => DesktopArchive.Apply(moves, undo, Commit));
            if (undo) _archives.RemoveAt(_archives.Count - 1);
            else
            {
                _archives.Add(history);
                if (_archives.Count > 30) _archives.RemoveAt(0);
            }
            var replace = moves.SelectMany(m => new[] { m.Item.Key, AppCatalog.ManualKey(m.Favorite) }).ToHashSet();
            _catalog = _catalog.Where(app => !replace.Contains(app.Key))
                .Concat(moves.Select(move => undo ? move.Item : AppCatalog.ArchivedItem(move.Favorite)))
                .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            InvalidateViews();
            SetStatus(undo ? $"已将 {moves.Length} 项移回桌面" : $"已归档 {moves.Length} 项，可在「收藏」中打开");
        }
        finally
        {
            Archiving = false;
            // Let a modal dialog leave its owner before rendering a folder that might now be empty.
            _ = Panel.Dispatcher.InvokeAsync(() => Changed?.Invoke(this, EventArgs.Empty));
            _ = RefreshAsync(silentIfUnchanged: true);
        }
    }

    // A layout snapshot cannot roll back a physical move or an identity change.
    private bool SaveRemapped(DockState next)
    {
        var remapped = _state.HasLayoutChange(next);
        if (!Save(next, notify: false, trackUndo: false)) return false;
        if (remapped) _undo.Clear();
        return true;
    }

    private bool RemoveFavorite(Guid id, CatalogApp app)
    {
        var next = _state with { Manual = _state.Manual.Where(item => item.Id != id).ToArray() };
        if (app.IsDesktopFile && app.Kind != EntryKind.Application)
            next = next.RemapKeys(new Dictionary<string, string> { [app.Key] = AppCatalog.DesktopKey(app.LaunchPath) });
        return SaveRemapped(next);
    }
}
