using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

internal enum LauncherScope { Desktop, All, Pinned, Frequent, Saved, Missing, SystemPlaces, Inbox }

internal sealed partial class DockController
{
    private readonly Dictionary<(LauncherScope Scope, Guid? Tab), LauncherItem[]> _views = new();
    private Dictionary<string, AppCard>? _visibleCards;

    private void InvalidateViews()
    {
        _visibleCards = null;
        _views.Clear();
    }

    public bool HasHiddenApps => _state.HiddenApps.Length > 0;

    public static bool IsFolderKey(string key) => key.StartsWith("folder:", StringComparison.Ordinal);
    public static string ItemKey(LauncherItem item) => item is AppCard app ? app.App.Key : FolderKey(((FolderCard)item).Id);

    public LauncherItem[] Cards(LauncherScope scope, Guid? tabId, string search)
    {
        if (!_views.TryGetValue((scope, tabId), out var items))
            _views[(scope, tabId)] = items = BuildView(scope, tabId);
        return string.IsNullOrWhiteSpace(search) ? items : Search(search).Select(hit => hit.Item).ToArray();
    }

    private LauncherItem[] BuildView(LauncherScope scope, Guid? tabId)
    {
        var byKey = VisibleCards();
        if (scope == LauncherScope.SystemPlaces)
            return SystemPlaces.All.Where(place => byKey.ContainsKey(place.Key)).Select(place => byKey[place.Key]).ToArray();
        if (scope == LauncherScope.Saved)
            return byKey.Values.Where(c => c.App.IsManual).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (scope == LauncherScope.Missing)
            return byKey.Values.Where(c => c.App.IsMissing).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (scope == LauncherScope.Pinned)
            return _state.Pinned.Where(byKey.ContainsKey).Select(key => byKey[key]).ToArray();
        if (scope == LauncherScope.Frequent)
            return _state.Usage.Where(pair => pair.Value.Count > 0 && byKey.ContainsKey(pair.Key))
                .OrderByDescending(pair => pair.Value.Count).ThenByDescending(pair => pair.Value.LastUsed)
                .ThenBy(pair => byKey[pair.Key].Name, StringComparer.CurrentCultureIgnoreCase).Select(pair => byKey[pair.Key]).ToArray();
        var tabKeys = _state.Tabs.FirstOrDefault(tab => tab.Id == tabId)?.AppKeys.ToHashSet(StringComparer.Ordinal);
        bool InView(AppCard card) => (scope != LauncherScope.Desktop || card.App.IsDesktop)
            && (scope != LauncherScope.Inbox || card.App.IsDesktopFile)
            && (tabKeys is null || tabKeys.Contains(card.App.Key));
        var grouped = _state.Folders.SelectMany(folder => folder.AppKeys).ToHashSet(StringComparer.Ordinal);

        IEnumerable<LauncherItem> apps = byKey.Values.Where(card => !grouped.Contains(card.App.Key) && InView(card));

        var folders = new List<FolderCard>();
        foreach (var folder in _state.Folders)
        {
            var allVisible = folder.AppKeys.Where(byKey.ContainsKey).Select(key => byKey[key]).ToArray();
            if (allVisible.Length == 0)
                continue;

            var inView = allVisible.Where(InView).ToArray();
            if (inView.Length == 0)
                continue;

            folders.Add(new FolderCard(folder.Id, folder.Name, inView, allVisible.Length));
        }

        var order = _state.LayoutOrder.Distinct(StringComparer.Ordinal).Select((key, index) => (key, index))
            .ToDictionary(pair => pair.key, pair => pair.index, StringComparer.Ordinal);

        return apps.Concat(folders)
            .OrderBy(item => order.GetValueOrDefault(ItemKey(item), int.MaxValue))
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public FolderCard? GetFolder(Guid id, LauncherScope scope, Guid? tabId, string search, bool includeAll = false) =>
        (includeAll || !string.IsNullOrWhiteSpace(search) ? Cards(LauncherScope.All, null, "") : Cards(scope, tabId, "")).OfType<FolderCard>().FirstOrDefault(folder => folder.Id == id);

    public bool CanDrop(string source, LauncherItem target)
    {
        if (string.IsNullOrWhiteSpace(source))
            return false;

        if (IsFolderKey(source))
        {
            if (source == ItemKey(target))
                return false;
            return FolderExists(source) && target switch
            {
                AppCard app => !IsHidden(app.App.Key),
                FolderCard folder => _state.Folders.Any(existing => existing.Id == folder.Id),
                _ => false
            };
        }

        return !IsHidden(source) && (target switch
        {
            AppCard app => source != app.App.Key && !IsHidden(app.App.Key),
            FolderCard folder => _state.Folders.Any(existing => existing.Id == folder.Id),
            _ => false
        });
    }

    public bool CanGroup(string source, LauncherItem target) =>
        !IsFolderKey(source) && CanDrop(source, target)
        && (target is not FolderCard folder || FolderOf(source)?.Id != folder.Id);

    public bool GroupApp(string source, LauncherItem target)
    {
        if (!CanGroup(source, target) || !_catalog.Any(app => app.Key == source))
            return false;

        var targetApp = (target as AppCard)?.App.Key;
        var folder = target is FolderCard card
            ? _state.Folders.FirstOrDefault(current => current.Id == card.Id)
            : FolderOf(targetApp!);
        if (folder is null)
        {
            if (targetApp is null || !_catalog.Any(app => app.Key == targetApp))
                return false;

            var created = new DockFolder(Guid.NewGuid(), NewFolderName(), [targetApp, source]);
            var layout = SnapshotOrder().Where(key => key != source)
                .Select(key => key == targetApp ? FolderKey(created.Id) : key).ToArray();
            return SaveFolders([.. WithoutMember(source), created], layout, $"已创建「{created.Name}」");
        }

        var keys = folder.AppKeys.ToList();
        if (keys.Contains(source, StringComparer.Ordinal))
        {
            if (targetApp is null)
                return false;

            return ReorderInFolder(folder.Id, source, targetApp, after: false);
        }
        else
        {
            keys.Add(source);
        }

        var updated = folder with { AppKeys = keys.ToArray() };
        var folders = WithoutMember(source).Select(current => current.Id == updated.Id ? updated : current).ToArray();
        return SaveFolders(folders, _state.LayoutOrder, $"已整理「{updated.Name}」");
    }

    public bool ReorderInFolder(Guid folderId, string sourceAppKey, string targetAppKey, bool after)
    {
        if (sourceAppKey == targetAppKey)
            return false;

        if (_state.Folders.FirstOrDefault(folder => folder.Id == folderId) is not { } folder)
            return false;

        var keys = folder.AppKeys.ToList();
        if (!keys.Contains(sourceAppKey, StringComparer.Ordinal) || !keys.Contains(targetAppKey, StringComparer.Ordinal))
            return false;

        keys.Remove(sourceAppKey);
        var targetIndex = keys.IndexOf(targetAppKey);
        if (targetIndex < 0)
            return false;

        keys.Insert(targetIndex + (after ? 1 : 0), sourceAppKey);
        var updated = folder with { AppKeys = keys.ToArray() };
        var folders = _state.Folders.Select(current => current.Id == updated.Id ? updated : current).ToArray();
        return SaveFolders(folders, _state.LayoutOrder, $"已调整「{updated.Name}」内排序");
    }

    public bool MoveToGrid(string source, LauncherItem? target = null, bool after = true)
    {
        if (IsFolderKey(source))
        {
            if (!FolderExists(source) || (target is not null && !CanDrop(source, target)))
                return false;

            var folderOrder = SnapshotOrder().Where(key => key != source).ToList();
            var targetIdx = target is null ? -1 : folderOrder.IndexOf(ItemKey(target));
            if (target is not null && targetIdx < 0)
                return false;

            folderOrder.Insert(targetIdx < 0 ? folderOrder.Count : targetIdx + (after ? 1 : 0), source);
            return SaveFolders(_state.Folders, folderOrder.ToArray(), "已调整文件夹位置");
        }

        if (IsHidden(source) || !_catalog.Any(app => app.Key == source) || (target is not null && !CanDrop(source, target)))
            return false;

        var previousFolder = FolderOf(source);
        var order = SnapshotOrder().Where(key => key != source).ToList();
        int insertIndex;
        if (target is not null)
        {
            var idx = order.IndexOf(ItemKey(target));
            if (idx < 0)
                return false;
            insertIndex = idx + (after ? 1 : 0);
        }
        else if (previousFolder is not null)
        {
            // Place app moved out of a folder right next to its former folder instead of the very end.
            var folderIdx = order.IndexOf(FolderKey(previousFolder.Id));
            insertIndex = folderIdx >= 0 ? folderIdx + 1 : order.Count;
        }
        else
        {
            insertIndex = order.Count;
        }

        order.Insert(insertIndex, source);
        return SaveFolders(WithoutMember(source), order.ToArray(), previousFolder is not null ? "已移出文件夹" : "已调整应用位置");
    }

    public bool FillFolderMenu(ContextMenu menu, FolderCard card)
    {
        if (!_state.Folders.Any(folder => folder.Id == card.Id))
            return false;

        AddMenuItem(menu, "打开文件夹", () => Panel.OpenFolder(card.Id), "\uE8B7");
        AddMenuItem(menu, "重命名…", () => RenameFolder(card.Id), "\uE8AC");
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "解散文件夹", () => DissolveFolder(card.Id), "\uE8D9");
        return true;
    }

    public void RenameFolder(Guid id)
    {
        if (_state.Folders.FirstOrDefault(folder => folder.Id == id) is not { } folder)
            return;

        var owner = VisiblePanel();
        var dialog = new NameDialog("重命名文件夹", folder.Name, 36, null) { Owner = owner };
        if (WithDialog(dialog.ShowDialog) == true && dialog.Value != folder.Name)
        {
            var folders = _state.Folders.Select(current => current.Id == id ? current with { Name = dialog.Value } : current).ToArray();
            SaveFolders(folders, _state.LayoutOrder, $"已重命名文件夹「{dialog.Value}」");
        }
    }

    public void FillRestoreMenu(ItemsControl menu)
    {
        var hidden = _catalog.Where(app => IsHidden(app.Key)).Select(Card)
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        foreach (var card in hidden)
            AddMenuItem(menu, card.Name, () => RestoreApp(card), "\uE8A7");

        if (hidden.Length != 0)
            menu.Items.Add(new Separator());
        AddMenuItem(menu, "恢复全部应用", () =>
        {
            if (Save(_state with { HiddenApps = [] }))
                SetStatus("已恢复全部应用");
        }, "\uE7A7");
    }

    private void DissolveFolder(Guid id)
    {
        if (_state.Folders.FirstOrDefault(folder => folder.Id == id) is not { } folder)
            return;

        var order = SnapshotOrder();
        var position = Array.IndexOf(order, FolderKey(id));
        var layout = position < 0 ? order : [.. order[..position], .. folder.AppKeys, .. order[(position + 1)..]];
        SaveFolders(_state.Folders.Where(current => current.Id != id).ToArray(),
            layout.Distinct(StringComparer.Ordinal).ToArray(), $"已解散「{folder.Name}」");
    }

    private void HideApp(AppCard card)
    {
        if (!IsHidden(card.App.Key) && Save(_state with { HiddenApps = [.. _state.HiddenApps, card.App.Key] }))
            SetStatus($"已隐藏「{card.Name}」，可按 Ctrl+Z 撤销");
    }

    private void RestoreApp(AppCard card)
    {
        if (Save(_state with { HiddenApps = _state.HiddenApps.Where(key => key != card.App.Key).ToArray() }))
            SetStatus($"已恢复「{card.Name}」");
    }

    private bool SaveFolders(DockFolder[] folders, string[] layout, string status)
    {
        var folderKeys = folders.Select(folder => FolderKey(folder.Id)).ToHashSet(StringComparer.Ordinal);
        layout = layout.Where(key => !key.StartsWith("folder:", StringComparison.Ordinal) || folderKeys.Contains(key)).ToArray();
        if (!Save(_state with { Folders = folders, LayoutOrder = layout }))
            return false;

        SetStatus(status);
        return true;
    }

    private DockFolder[] WithoutMember(string key) =>
        _state.Folders.Select(folder => folder.AppKeys.Contains(key, StringComparer.Ordinal)
            ? folder with { AppKeys = folder.AppKeys.Where(member => member != key).ToArray() } : folder)
            .Where(folder => folder.AppKeys.Length > 0).ToArray();

    private DockFolder? FolderOf(string key) =>
        _state.Folders.FirstOrDefault(folder => folder.AppKeys.Contains(key, StringComparer.Ordinal));

    public string? FolderKeyContaining(string appKey) => FolderOf(appKey) is { } folder ? FolderKey(folder.Id) : null;

    private bool FolderExists(string folderKey) =>
        _state.Folders.Any(folder => FolderKey(folder.Id) == folderKey);

    private string[] SnapshotOrder() => Cards(LauncherScope.All, null, "").Select(ItemKey)
        .Concat(_state.LayoutOrder).Distinct(StringComparer.Ordinal).ToArray();

    private string NewFolderName()
    {
        const string original = "新建文件夹";
        var names = _state.Folders.Select(folder => folder.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = original;
        for (var index = 2; names.Contains(name); index++)
            name = $"{original} {index}";
        return name;
    }

    private Dictionary<string, AppCard> VisibleCards()
    {
        if (_visibleCards is null)
        {
            var hidden = _state.HiddenApps.ToHashSet(StringComparer.Ordinal);
            var pinned = _state.Pinned.ToHashSet(StringComparer.Ordinal);
            _visibleCards = _catalog.Where(app => !hidden.Contains(app.Key))
                .ToDictionary(app => app.Key, app => Card(app, pinned.Contains(app.Key)), StringComparer.Ordinal);
        }
        return _visibleCards;
    }

    private bool IsHidden(string key) => _state.HiddenApps.Contains(key, StringComparer.Ordinal);

    private static string FolderKey(Guid id) => $"folder:{id:N}";
}
