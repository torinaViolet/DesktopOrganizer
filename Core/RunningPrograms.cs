using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace DesktopOrganizer.Core;

internal sealed record RunningProgram(int Id, long Started, string Path, string Title)
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly int Session = GetSession();
    private static int GetSession()
    {
        using var self = Process.GetCurrentProcess();
        return self.SessionId;
    }

    internal static RunningProgram[] Find(IEnumerable<string> paths)
    {
        var targets = paths.Where(System.IO.Path.IsPathFullyQualified).ToHashSet(Paths);
        if (targets.Count == 0) return [];
        var names = targets.Select(System.IO.Path.GetFileNameWithoutExtension).ToHashSet(Paths);
        var matches = new List<RunningProgram>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || !names.Contains(process.ProcessName)
                        || process.SessionId != Session || process.MainWindowHandle == IntPtr.Zero
                        || process.MainModule?.FileName is not { } path || !targets.Contains(path)) continue;
                    matches.Add(new(process.Id, process.StartTime.ToFileTimeUtc(), path, process.MainWindowTitle));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return matches.ToArray();
    }

    // Never target the shell, shared OS hosts or this Dock, even if a shortcut points at them.
    internal bool CanClose => Id > 4 && Id != Environment.ProcessId && System.IO.Path.IsPathFullyQualified(Path)
        && System.IO.Path.GetFileNameWithoutExtension(Path).ToLowerInvariant() is not
            ("explorer" or "winlogon" or "csrss" or "wininit" or "smss" or "services" or "svchost" or "dwm"
             or "sihost" or "lsass" or "startmenuexperiencehost" or "shellexperiencehost" or "applicationframehost"
             or "rundll32" or "dllhost" or "taskhostw" or "conhost");

    internal void Close(bool force)
    {
        if (!CanClose) throw new InvalidOperationException("不能关闭此系统进程。");
        using var process = Process.GetProcessById(Id);
        // Hold a handle while checking the identity so a reused PID cannot select a new process.
        var handle = process.SafeHandle;
        if (process.HasExited || process.SessionId != Session || process.StartTime.ToFileTimeUtc() != Started
            || !Paths.Equals(process.MainModule?.FileName, Path) || process.MainWindowHandle == IntPtr.Zero
            || GetWindowThreadProcessId(process.MainWindowHandle, out var owner) == 0 || owner != Id)
            throw new InvalidOperationException("进程或窗口已变化，请重新打开菜单。");
        if (!IsProcessCritical(handle, out var critical) || critical)
            throw new InvalidOperationException("无法安全结束该进程。");
        if (force)
            process.Kill(entireProcessTree: false);
        else if (!process.CloseMainWindow())
            throw new InvalidOperationException("窗口暂时无法关闭，请先处理应用中的对话框。");
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern bool IsProcessCritical(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out bool critical);
}
