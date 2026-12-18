using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

internal sealed partial class DockController
{
    internal async void AddRunningActions(ContextMenu menu, AppCard card, Action refresh)
    {
        if (card.App is not { Kind: EntryKind.Application, Executable.Path: { } path, IsMissing: false }) return;
        // A fresh lookup also works when running dots have been disabled.
        var anchor = menu.Items[0];
        try
        {
            var targets = await Task.Run(() => RunningProgram.Find([path]).Where(p => p.CanClose).ToArray());
            if (_disposed || targets.Length == 0 || !menu.Items.Contains(anchor)) return;
            var normal = CreateMenuItem("关闭窗口", "\uE8BB");
            var force = CreateMenuItem("结束进程…", "\uE7E8");
            force.SetResourceReference(Control.ForegroundProperty, "MenuDanger");
            foreach (var target in targets)
            {
                var label = $"{(string.IsNullOrWhiteSpace(target.Title) ? card.Name : target.Title)}  ·  PID {target.Id}";
                if (targets.Length == 1)
                {
                    normal.ToolTip = force.ToolTip = label;
                    normal.Click += (_, _) => _ = CloseProgramAsync(target, card.Name, false, refresh);
                    force.Click += (_, _) => _ = CloseProgramAsync(target, card.Name, true, refresh);
                }
                else
                {
                    AddMenuItem(normal, label, () => _ = CloseProgramAsync(target, card.Name, false, refresh));
                    AddMenuItem(force, label, () => _ = CloseProgramAsync(target, card.Name, true, refresh));
                }
            }
            menu.Items.Insert(1, normal);
            menu.Items.Insert(2, force);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            SetStatus("暂时无法读取运行中的窗口。");
        }
    }

    private async Task CloseProgramAsync(RunningProgram target, string name, bool force, Action refresh)
    {
        if (_disposed || Panel.DialogDepth != 0) return;
        if (force)
        {
            var dialog = new ConfirmActionDialog(VisiblePanel(), "结束进程", $"{name}  ·  PID {target.Id}",
                [target.Title, target.Path], "将强制结束所选进程，它的所有窗口可能同时关闭。未保存的内容会丢失，建议先尝试「关闭窗口」。", "结束进程");
            if (WithDialog(dialog.ShowDialog) != true || _disposed) return;
        }
        try
        {
            await Task.Run(() => target.Close(force));
            SetStatus(force ? $"已请求结束「{name}」" : $"已请求关闭「{name}」的窗口");
            await Task.Delay(350);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            if (!_disposed) ShowResult($"应用可能已退出或权限不足。\n{ex.Message}", "无法关闭应用", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { if (!_disposed) refresh(); }
    }
}
