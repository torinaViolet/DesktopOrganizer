using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

internal sealed partial class DockController
{
    private readonly Dictionary<Guid, GlobalHotkey> _workspaceHotkeys = [];
    private bool _launchGroup;
    public string WorkspaceName => _state.WorkspaceName;
    public Guid WorkspaceId => _state.WorkspaceId;
    private IEnumerable<Workspace> Workspaces => _state.OtherWorkspaces.Append(_state.Snapshot())
        .OrderBy(w => w.Id != Guid.Empty).ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase);

    private GlobalHotkey Shortcut(Guid id)
    {
        if (_workspaceHotkeys.TryGetValue(id, out var existing)) return existing;
        var hook = new GlobalHotkey();
        hook.Pressed += (_, _) => SwitchWorkspace(id);
        _workspaceHotkeys.Add(id, hook);
        return hook;
    }

    private void RegisterWorkspaces()
    {
        foreach (var space in Workspaces.Where(w => w.Hotkey.Length > 0))
            if (!Shortcut(space.Id).TryRegister(space.Hotkey, out var error))
                SetStatus($"「{space.Name}」{error}");
    }

    public void FillWorkspaceMenu(ItemsControl menu)
    {
        foreach (var space in Workspaces)
        {
            var suffix = space.Hotkey.Length == 0 ? "" : "    " + space.Hotkey;
            var item = AddMenuItem(menu, space.Name + suffix, () => SwitchWorkspace(space.Id));
            item.IsCheckable = true;
            item.IsChecked = WorkspaceId == space.Id;
        }
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "新建工作空间…", () => EditWorkspace(true), "\uE710");
        AddMenuItem(menu, "名称与切换快捷键…", () => EditWorkspace(false), "\uE8AC");
        AddMenuItem(menu, "启动本空间的固定项目…", () => _ = LaunchGroupAsync(), "\uE768")
            .IsEnabled = !_launchGroup && Pinned().Length > 0;
        if (WorkspaceId != Guid.Empty)
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "删除当前工作空间…", RemoveWorkspace, "\uE74D")
                .SetResourceReference(Control.ForegroundProperty, "MenuDanger");
        }
    }

    private bool Busy()
    {
        if (_launching.Count == 0 && !_launchGroup && Panel.DialogDepth == 0) return false;
        SetStatus("请先完成当前操作");
        return true;
    }

    internal void SwitchWorkspace(Guid id)
    {
        if (_disposed || Busy() || Workspaces.FirstOrDefault(w => w.Id == id) is not { } space) return;
        if (id != WorkspaceId && !Save(_state.SwitchTo(space))) return;
        SetStatus($"已切换到「{space.Name}」");
        ShowPanel(pinnedFirst: Pinned().Length > 0);
    }

    private void EditWorkspace(bool create)
    {
        if (Busy()) return;
        var space = create ? DockState.Empty().Snapshot() with { Id = Guid.NewGuid(), Name = "" } : _state.Snapshot();
        var dialog = new WorkspaceDialog(space, (name, gesture) =>
        {
            if (Workspaces.Any(w => w.Id != space.Id && string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase)))
                return "已有同名工作空间";
            var updated = (create ? space : _state.Snapshot()) with { Name = name, Hotkey = gesture };
            bool Commit() => Save(_state.SwitchTo(updated) with { Initialized = true });
            return Shortcut(space.Id).TryRegister(gesture, out var warning, Commit) ? null : warning ?? Status;
        }) { Owner = VisiblePanel() };
        if (WithDialog(dialog.ShowDialog) == true)
        {
            if (create) ShowPanel();
            SetStatus(create ? $"已创建「{WorkspaceName}」，可从全部中固定项目" : "已更新工作空间");
        }
        else if (create && _workspaceHotkeys.Remove(space.Id, out var abandoned)) abandoned.Dispose();
    }

    private void RemoveWorkspace()
    {
        var id = WorkspaceId;
        if (Busy() || id == Guid.Empty || _state.OtherWorkspaces.FirstOrDefault(w => w.Id == Guid.Empty) is not { } home) return;
        if (ShowResult($"删除「{WorkspaceName}」的布局、标签与使用记录？共享的应用、收藏和磁盘文件会保留。",
            "删除工作空间", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var next = _state.SwitchTo(home);
        if (Save(next with { OtherWorkspaces = next.OtherWorkspaces.Where(w => w.Id != id).ToArray() }))
        {
            if (_workspaceHotkeys.Remove(id, out var hook)) hook.Dispose();
            ShowPanel();
            SetStatus("已返回默认空间");
        }
    }

    private async Task LaunchGroupAsync()
    {
        if (Busy()) return;
        var group = Pinned().Where(a => !a.App.IsMissing).ToArray();
        if (group.Length == 0) { SetStatus("没有可启动的固定项目"); return; }
        var list = string.Join("、", group.Take(12).Select(c => c.Name)) + (group.Length > 12 ? "…" : "");
        var scripts = group.Count(c => c.HasScript);
        var note = scripts > 0 ? $"\n其中 {scripts} 项将运行已启用的启动前脚本。" : "";
        if (ShowResult($"打开「{WorkspaceName}」中的 {group.Length} 个固定项目？\n\n{list}{note}",
            "启动固定项目", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _launchGroup = true;
        try
        {
            foreach (var card in group)
            {
                if (_disposed) return;
                await LaunchAsync(card);
            }
            if (!_disposed && Panel.IsVisible && !PinPanelOpen) Panel.HideAnimated();
        }
        finally { _launchGroup = false; }
    }
}
