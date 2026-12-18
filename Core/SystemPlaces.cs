using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DesktopOrganizer.Core;

// Keys go into workspaces. Only the built-in list supplies the actual Shell parsing names.
internal static class SystemPlaces
{
    public static IReadOnlyList<CatalogApp> All { get; } =
    [
        Place("computer", "此电脑", "MyComputerFolder", "我的电脑 计算机 This PC ThisPC My Computer", desktop: true),
        Place("recycle-bin", "回收站", "RecycleBinFolder", "垃圾桶 Recycle Bin RecycleBin Trash", desktop: true),
        Place("control-panel", "控制面板", "ControlPanelFolder", "Control Panel ControlPanel"),
        Place("network", "网络", "NetworkPlacesFolder", "网上邻居 Network"),
        Place("profile", "用户文件夹", "Profile", "个人目录 User Profile Home"),
        Place("downloads", "下载", "Downloads", "Downloads"),
        Place("documents", "文档", "Personal", "我的文档 Documents"),
        Place("pictures", "图片", "My Pictures", "我的图片 Pictures")
    ];

    private static CatalogApp Place(string id, string name, string folder, string keywords, bool desktop = false) =>
        new($"system:{id}", name, "shell:" + folder, null, null, null, desktop, null, null)
        { Kind = EntryKind.SystemPlace, Keywords = keywords };

    public static string ParsingName(string key) => All.FirstOrDefault(item => item.Key == key)?.LaunchPath
        ?? throw new InvalidOperationException("未知的 Windows 系统位置。");

    internal static void AddTo(Dictionary<string, CatalogApp> apps, Dictionary<string, string> aliases)
    {
        foreach (var place in All) apps.Add(place.Key, place);

        // Windows can publish both a localized AppsFolder entry and its English .lnk.
        // Match identities, never the displayed name or a command opening a particular applet.
        const string controlPanel = "system:control-panel";
        var control = Path.Combine(Environment.SystemDirectory, "control.exe");
        var shortcuts = apps.Values.Where(app => app.ShellId == "Microsoft.Windows.ControlPanel" && app.SourcePath != null)
            .Select(app => app.SourcePath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps.Values.Where(app => !app.IsManual && app.Kind == EntryKind.Application).ToArray())
        {
            if (app.ShellId != "Microsoft.Windows.ControlPanel"
                && !(app.Executable is null && app.SourcePath is { } path && shortcuts.Contains(path))
                && !(app.Executable is { Arguments.Length: 0 } exe && string.Equals(exe.Path, control, StringComparison.OrdinalIgnoreCase)))
                continue;
            apps.Remove(app.Key);
            aliases[app.Key] = controlPanel;
            if (app.IsDesktop) apps[controlPanel] = apps[controlPanel] with { IsDesktop = true };
        }
    }
}
