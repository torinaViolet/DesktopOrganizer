using System;
using System.Collections.Generic;
using System.Linq;

namespace DesktopOrganizer.Core;

// The active profile retains the original top-level layout. Catalog entries, aliases,
// scripts and device preferences are shared. Each space has its own activity history.
internal sealed record Workspace(Guid Id, string Name, string Hotkey, string[] Pinned, DockTab[] Tabs,
    DockFolder[] Folders, string[] HiddenApps, string[] LayoutOrder, DockOrder Order, Dictionary<string, AppUsage> Usage);

internal sealed partial record DockState
{
    public Workspace Snapshot() => new(WorkspaceId, WorkspaceName, WorkspaceHotkey, Pinned, Tabs,
        Folders, HiddenApps, LayoutOrder, Order, Usage);

    public DockState Apply(Workspace space) => this with
    {
        WorkspaceId = space.Id, WorkspaceName = space.Name, WorkspaceHotkey = space.Hotkey,
        Pinned = space.Pinned, Tabs = space.Tabs, Folders = space.Folders, HiddenApps = space.HiddenApps,
        LayoutOrder = space.LayoutOrder, Order = space.Order, Usage = space.Usage
    };

    public DockState SwitchTo(Workspace space) => space.Id == WorkspaceId ? Apply(space) :
        Apply(space) with { OtherWorkspaces = [.. OtherWorkspaces.Where(w => w.Id != space.Id), Snapshot()] };

    public DockState RestoreLayout(Workspace saved) => this with
    {
        Pinned = saved.Pinned, Tabs = saved.Tabs, Folders = saved.Folders,
        HiddenApps = saved.HiddenApps, LayoutOrder = saved.LayoutOrder
    };

    public bool HasLayoutChange(DockState next) => Pinned != next.Pinned || Tabs != next.Tabs
        || Folders != next.Folders || HiddenApps != next.HiddenApps || LayoutOrder != next.LayoutOrder;
}
