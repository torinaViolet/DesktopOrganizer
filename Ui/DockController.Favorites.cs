using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DesktopOrganizer.Core;
using Microsoft.Win32;

namespace DesktopOrganizer.Ui;

internal sealed partial class DockController
{
    public void FillAddMenu(ContextMenu menu, Action showSaved)
    {
        AddMenuItem(menu, "添加应用或文件…", () => { if (ChoosePortableApps()) showSaved(); }, "\uE8A5");
        AddMenuItem(menu, "收藏文件夹…", () =>
        {
            var picker = new OpenFolderDialog { Title = "收藏文件夹或项目目录", Multiselect = true };
            if (WithDialog(() => picker.ShowDialog(Panel)) != true) return;
            AddPortableApps(picker.FolderNames);
            showSaved();
        }, "\uE8B7");
        AddMenuItem(menu, "收藏网页…", () =>
        {
            var dialog = new NameDialog("收藏网页", "https://", 2048, value =>
                DockStore.IsWebAddress(value) ? null : "请输入有效的 HTTP 或 HTTPS 网址") { Owner = Panel };
            if (WithDialog(dialog.ShowDialog) != true) return;
            var uri = new Uri(dialog.Value);
            if (_state.Manual.Any(item => item.Kind == EntryKind.Website && item.SourcePath == uri.AbsoluteUri))
            {
                SetStatus("已收藏此网址");
                showSaved();
                return;
            }
            var favorite = new ManualApp(Guid.NewGuid(), uri.Host, uri.AbsoluteUri, Kind: EntryKind.Website);
            if (!Save(_state with { Manual = [.. _state.Manual, favorite] })) return;
            SetStatus($"已收藏「{uri.Host}」，可右键重命名");
            showSaved();
            _ = RefreshAsync();
        }, "\uE774");
    }

    public async Task BrowseDirectoryAsync(Button source, AppCard card)
    {
        var menu = new ContextMenu { PlacementTarget = source, Placement = PlacementMode.Top };
        var path = card.App.LaunchPath;
        AddMenuItem(menu, $"打开「{card.Name}」", () => _ = LaunchAsync(card), "\uE8B7");
        menu.Items.Add(new Separator());
        var hint = AddMenuItem(menu, "正在读取…", () => { });
        hint.IsEnabled = false;
        MenuLifetime.Prepare(menu);
        menu.IsOpen = true;
        try
        {
            // Bound both the work on a slow volume and the flyout size.
            var items = await Task.Run(() => new DirectoryInfo(path)
                .EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
                .Take(25).OrderByDescending(i => i is DirectoryInfo)
                .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
            if (!menu.IsOpen || _disposed) return;
            if (items.Length == 0) { hint.Header = "文件夹为空"; return; }
            menu.Items.Remove(hint);
            foreach (var info in items.Take(24))
            {
                var item = AddMenuItem(menu, info.Name.Length > 48 ? info.Name[..45] + "…" : info.Name,
                    () => TryShellAction(() => WindowsApps.Open(info.FullName, info.FullName), "打开项目"),
                    info is DirectoryInfo ? "\uE8B7" : "\uE8A5");
                item.ToolTip = info.FullName;
            }
            if (items.Length > 24)
                AddMenuItem(menu, "在资源管理器查看全部", () => _ = LaunchAsync(card), "\uE8A7");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            hint.Header = "文件夹不可用或无权访问";
        }
    }
}
