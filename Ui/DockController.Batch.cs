using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

internal sealed partial class DockController
{
    private readonly List<Workspace> _undo = [];
    private bool _undoing;
    public bool CanUndo => _undo.Count > 0;

    public void Undo()
    {
        if (!CanUndo) return;
        var saved = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _undoing = true;
        try
        {
            if (Save(_state.RestoreLayout(saved))) SetStatus("已撤销上一次整理");
            else _undo.Add(saved);
        }
        finally { _undoing = false; }
    }

    private bool BatchSave(DockState next, int count, string action)
    {
        if (count == 0 || !Save(next)) return false;
        SetStatus($"已{action} {count} 项，按 Ctrl+Z 撤销");
        return true;
    }

    public bool HideMany(string[] keys) =>
        BatchSave(_state with { HiddenApps = _state.HiddenApps.Union(keys).ToArray() }, keys.Length, "隐藏");

    public bool PinMany(string[] keys) =>
        BatchSave(_state with { Pinned = _state.Pinned.Union(keys).ToArray() }, keys.Length, "固定");

    public bool TagMany(string[] keys, DockTab tab, bool newlyCreated = false)
    {
        var updated = tab with { AppKeys = tab.AppKeys.Union(keys).ToArray() };
        DockTab[] tabs = newlyCreated ? [.. _state.Tabs, updated]
            : _state.Tabs.Select(t => t.Id == tab.Id ? updated : t).ToArray();
        return BatchSave(_state with { Tabs = tabs }, keys.Length, $"加入「{tab.Name}」");
    }

    public bool FileMany(string[] keys, DockFolder? destination)
    {
        var selected = keys.ToHashSet(StringComparer.Ordinal);
        var target = destination ?? new DockFolder(Guid.NewGuid(), NewFolderName(), []);
        var updated = target with { AppKeys = target.AppKeys.Union(keys).ToArray() };
        var folders = _state.Folders.Select(f => f.Id == target.Id ? updated :
            f with { AppKeys = f.AppKeys.Where(k => !selected.Contains(k)).ToArray() }).Where(f => f.AppKeys.Length > 0).ToList();
        if (destination is null) folders.Add(updated);
        var remaining = folders.Select(f => FolderKey(f.Id)).ToHashSet();
        var layout = SnapshotOrder().Where(k => !selected.Contains(k) && (!IsFolderKey(k) || remaining.Contains(k))).ToList();
        if (destination is null) layout.Insert(0, FolderKey(updated.Id));
        return BatchSave(_state with { Folders = folders.ToArray(), LayoutOrder = layout.ToArray() }, keys.Length, $"移入「{target.Name}」");
    }

    public void FillBatchMenu(ContextMenu menu, string[] keys, bool tags, Action finish)
    {
        void Done(bool saved) { if (saved) finish(); }
        if (tags)
        {
            AddMenuItem(menu, "新建标签…", () =>
            {
                var dialog = new NameDialog("新建标签", "", 32, ValidateTabName) { Owner = VisiblePanel() };
                if (WithDialog(dialog.ShowDialog) == true)
                    Done(TagMany(keys, new(Guid.NewGuid(), dialog.Value, []), true));
            }, "\uE710");
            foreach (var tab in _state.Tabs) AddMenuItem(menu, tab.Name, () => Done(TagMany(keys, tab)));
        }
        else
        {
            AddMenuItem(menu, "新建文件夹", () => Done(FileMany(keys, null)), "\uE8F4");
            foreach (var folder in _state.Folders) AddMenuItem(menu, folder.Name, () => Done(FileMany(keys, folder)), "\uE8B7");
        }
    }

    private string? ValidateTabName(string name) => CheckTabName(name, null);

    private string? CheckTabName(string name, Guid? current) =>
        name is "桌面" or "待整理" or "全部" or "固定栏" or "常用" or "收藏" or "系统" or "失效"
            || _state.Tabs.Any(t => t.Id != current && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
            ? "已有同名标签" : null;
}
