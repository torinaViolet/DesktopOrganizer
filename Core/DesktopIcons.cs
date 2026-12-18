using System;
using System.Runtime.InteropServices;

namespace DesktopOrganizer.Core;

// Only restore a setting that this instance actually changed. Windows may already hide the icons.
internal sealed class DesktopIcons(Func<bool> read, Action<bool> write)
{
    private bool _restore;
    internal DesktopIcons() : this(() => Access(null), value => Access(value)) { }

    internal void Apply(bool hide)
    {
        if (!hide && !_restore) return;
        if (read() != hide)
        {
            write(hide);
            _restore = hide;
        }
        if (!hide) _restore = false;
    }

    // The shell exposes the live desktop through IShellWindows, even when it is hosted by WorkerW.
    internal static bool Access(bool? hide)
    {
        const uint noIcons = 0x1000; // FWF_NOICONS
        var shell = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!)!;
        object? desktop = null;
        IShellBrowser? browser = null;
        object? view = null;
        try
        {
            object location = 0, root = 0;
            desktop = ((dynamic)shell).FindWindowSW(ref location, ref root, 8, out int _, 1);
            if (desktop is null) throw new InvalidOperationException("Windows 桌面尚未就绪。");
            var service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
            var iid = typeof(IShellBrowser).GUID;
            ((IShellServiceProvider)desktop).QueryService(ref service, ref iid, out browser);
            browser.QueryActiveShellView(out view);
            var folder = (IFolderView2)view;
            if (hide.HasValue) folder.SetCurrentFolderFlags(noIcons, hide.Value ? noIcons : 0);
            folder.GetCurrentFolderFlags(out var flags);
            var actual = (flags & noIcons) != 0;
            if (hide.HasValue && actual != hide)
                throw new InvalidOperationException("资源管理器未接受桌面图标设置。");
            return actual;
        }
        finally
        {
            if (view is not null) Marshal.ReleaseComObject(view);
            if (browser is not null) Marshal.ReleaseComObject(browser);
            if (desktop is not null) Marshal.ReleaseComObject(desktop);
            Marshal.ReleaseComObject(shell);
        }
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellServiceProvider
    {
        void QueryService(ref Guid service, ref Guid iid, out IShellBrowser browser);
    }

    // Unused entries preserve the Windows SDK vtable order. Never call them.
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(); void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB();
        void RemoveMenusSB(); void SetStatusTextSB(); void EnableModelessSB(); void TranslateAcceleratorSB();
        void BrowseObject(); void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
        void QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object view);
    }

    [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView2
    {
        void GetCurrentViewMode(); void SetCurrentViewMode(); void GetFolder(); void Item(); void ItemCount();
        void Items(); void GetSelectionMarkedItem(); void GetFocusedItem(); void GetItemPosition();
        void GetSpacing(); void GetDefaultSpacing(); void GetAutoArrange(); void SelectItem(); void SelectAndPositionItems();
        void SetGroupBy(); void GetGroupBy(); void SetViewProperty(); void GetViewProperty();
        void SetTileViewProperties(); void SetExtendedTileViewProperties(); void SetText();
        void SetCurrentFolderFlags(uint mask, uint flags);
        void GetCurrentFolderFlags(out uint flags);
    }
}
