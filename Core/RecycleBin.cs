using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DesktopOrganizer.Core;

internal sealed record RecycleItem(string Path, bool Directory, uint Volume, ulong FileId, long Created)
{
    internal static string? Source(CatalogApp app, string desktop)
    {
        if (app.Kind is EntryKind.SystemPlace or EntryKind.Website ||
            !System.IO.Path.IsPathFullyQualified(desktop)) return null;
        // An application card may represent a shortcut merged with a program elsewhere.
        // Never resolve a shortcut to its target for a file operation.
        var path = app is { IsDesktop: true, SourcePath: { } link } && DockStore.IsAnyShortcut(link)
            ? link : app.IsDesktopFile && !app.IsMissing ? app.LaunchPath : null;
        if (path == null || !System.IO.Path.IsPathFullyQualified(path)) return null;
        var full = System.IO.Path.GetFullPath(path);
        return string.Equals(System.IO.Path.GetDirectoryName(full), System.IO.Path.TrimEndingDirectorySeparator(desktop),
            StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    internal static RecycleItem Inspect(string path, string dataDirectory, IEnumerable<ManualApp> favorites)
    {
        if (path.Length >= 260 || path.StartsWith(@"\\", StringComparison.Ordinal) || !System.IO.Path.IsPathFullyQualified(path)
            || System.IO.Path.GetDirectoryName(path) == null || path.AsSpan(2).Contains(':')
            || new DriveInfo(path).DriveType != DriveType.Fixed)
            throw new IOException("只支持本机固定磁盘上的桌面项目，路径须短于 260 个字符。");
        using var file = CreateFileW(path, 0x80, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, 0x02200000, IntPtr.Zero); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
        if (file.IsInvalid || !GetFileInformationByHandle(file, out var info))
            throw new IOException($"无法核对「{System.IO.Path.GetFileName(path)}」，可能已移动或无权访问。");
        var directory = info.Attributes.HasFlag(FileAttributes.Directory);
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
            | FileAttributes.Offline)) != 0 || (info.IndexHigh == 0 && info.IndexLow == 0))
            throw new IOException("不能回收链接、隐藏项、系统项或脱机项目。");
        if (DesktopArchive.Inside(path, dataDirectory)
            || string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
            || (directory && (DesktopArchive.Inside(dataDirectory, path) || DesktopArchive.Inside(AppContext.BaseDirectory, path)
                || favorites.Any(m => m.Kind == EntryKind.Application && DesktopArchive.Inside(m.SourcePath, path)))))
            throw new IOException("该项目包含收纳程序、配置或收藏的应用，已停止操作。");
        return new(path, directory, info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((long)info.Creation.dwHighDateTime << 32) | (uint)info.Creation.dwLowDateTime);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal FileAttributes Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
}

internal static class RecycleBin
{
    // Query and execute on the same STA. Do not fall back to File.Delete or a shell verb.
    internal static void Move(RecycleItem original, string dataDirectory, ManualApp[] favorites)
    {
        const uint silent = 0x4, confirmed = 0x10, noErrorUi = 0x400, noConnectedFiles = 0x2000,
            recycleOnDelete = 0x80000, earlyFailure = 0x100000;
        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
            new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!)!;
        IntPtr shellItem = IntPtr.Zero;
        try
        {
            var bin = new BinInfo { Size = (uint)Marshal.SizeOf<BinInfo>() };
            var query = SHQueryRecycleBinW(Path.GetPathRoot(original.Path)!, ref bin);
            if (query != 0)
                throw new IOException($"此磁盘上的回收站不可用（0x{query:X8}）。");
            var id = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(original.Path, IntPtr.Zero, ref id, out shellItem));
            // No fallback prompt. PreDeleteItem vetoes every non-recycling operation.
            op.SetOperationFlags(recycleOnDelete | earlyFailure | noErrorUi | silent | confirmed | noConnectedFiles);
            var guard = new RecycleGuard();
            op.DeleteItem(shellItem, guard);
            if (original != RecycleItem.Inspect(original.Path, dataDirectory, favorites))
                throw new IOException("所选文件已被替换，请重新选择。");
            var hr = op.PerformOperations();
            op.GetAnyOperationsAborted(out var aborted);
            if (guard.Refused) throw new IOException("Windows 无法将此项目移入回收站，已拒绝永久删除。");
            if (hr < 0 || aborted || !guard.Recycled)
                throw new IOException($"未能确认项目已进入回收站，请检查桌面和回收站。{Path.GetFileName(original.Path)}");
        }
        finally
        {
            if (shellItem != IntPtr.Zero) Marshal.Release(shellItem);
            Marshal.ReleaseComObject(op);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BinInfo { internal uint Size; internal long Bytes, Count; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW(string root, ref BinInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bind, ref Guid id, out IntPtr item);

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(); void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage(); void SetProgressDialog(); void SetProperties(); void SetOwnerWindow();
        void ApplyPropertiesToItem(); void ApplyPropertiesToItems(); void RenameItem(); void RenameItems();
        void MoveItem(); void MoveItems(); void CopyItem(); void CopyItems();
        void DeleteItem(IntPtr item, IRecycleProgress progress);
        void DeleteItems(); void NewItem();
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}

// Shell callbacks use native pointers for unused IShellItem and string parameters.
[ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IRecycleProgress
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
    [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint created);
    [PreserveSig] int PreMoveItem(uint flags, nint item, nint dest, nint name);
    [PreserveSig] int PostMoveItem(uint flags, nint item, nint dest, nint name, int result, nint created);
    [PreserveSig] int PreCopyItem(uint flags, nint item, nint dest, nint name);
    [PreserveSig] int PostCopyItem(uint flags, nint item, nint dest, nint name, int result, nint created);
    [PreserveSig] int PreDeleteItem(uint flags, nint item);
    [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint created);
    [PreserveSig] int PreNewItem(uint flags, nint dest, nint name);
    [PreserveSig] int PostNewItem(uint flags, nint dest, nint name, nint template, uint attrs, int result, nint created);
    [PreserveSig] int UpdateProgress(uint total, uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class RecycleGuard : IRecycleProgress
{
    internal bool Refused { get; private set; }
    internal bool Recycled { get; private set; }
    public int PreDeleteItem(uint flags, nint item)
    {
        const uint recycle = 0x80; // TSF_DELETE_RECYCLE_IF_POSSIBLE
        if ((flags & recycle) == 0) Refused = true;
        return Refused ? unchecked((int)0x80004004) : 0; // E_ABORT, including any permanent-delete retry.
    }
    public int PostDeleteItem(uint flags, nint item, int result, nint created)
    {
        Recycled = !Refused && result >= 0 && created != 0;
        return 0;
    }
    public int StartOperations() => 0;
    public int FinishOperations(int result) => 0;
    public int PreRenameItem(uint flags, nint item, nint name) => 0;
    public int PostRenameItem(uint flags, nint item, nint name, int result, nint created) => 0;
    public int PreMoveItem(uint flags, nint item, nint dest, nint name) => 0;
    public int PostMoveItem(uint flags, nint item, nint dest, nint name, int result, nint created) => 0;
    public int PreCopyItem(uint flags, nint item, nint dest, nint name) => 0;
    public int PostCopyItem(uint flags, nint item, nint dest, nint name, int result, nint created) => 0;
    public int PreNewItem(uint flags, nint dest, nint name) => 0;
    public int PostNewItem(uint flags, nint dest, nint name, nint template, uint attrs, int result, nint created) => 0;
    public int UpdateProgress(uint total, uint done) => 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}
