using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DesktopOrganizer.Core;

internal sealed record StartMenuShortcut(string Name, string Folder, string Path);

internal static class WindowsApps
{
    private const string AppsFolder = "shell:AppsFolder\\";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DesktopOrganizer";

    public static string AppsFolderPath(string id) => AppsFolder + id;

    public static StartMenuShortcut[] ReadStartMenu()
    {
        string[] roots = [
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
        ];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };

        return roots.Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(root => ReadLinks(root, options).Select(path =>
            {
                var folder = Path.GetRelativePath(root, Path.GetDirectoryName(path)!);
                return new StartMenuShortcut(Path.GetFileNameWithoutExtension(path), folder == "." ? "开始菜单" : folder, path);
            }))
            .OrderBy(shortcut => shortcut.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static string[] ReadLinks(string root, EnumerationOptions options)
    {
        try { return Directory.GetFiles(root, "*.lnk", options); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public static void Open(string target, string source)
    {
        using var process = Process.Start(OpenInfo(target, source));
    }

    internal static ProcessStartInfo OpenInfo(string target, string source)
    {
        var folder = Path.GetDirectoryName(source);
        return new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true,
            WorkingDirectory = Directory.Exists(folder) ? folder : Path.GetDirectoryName(target)
        };
    }

    public static void OpenShellApp(string id)
    {
        const uint invokeShellVerb = 0x0000000c;
        const uint suppressShellErrorDialog = 0x00000400;
        const uint executeSynchronously = 0x00000100;
        var info = new ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = invokeShellVerb | suppressShellErrorDialog | executeSynchronously,
            File = AppsFolderPath(id),
            Show = 1
        };
        if (!ShellExecuteEx(ref info))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static IntPtr ResolveSystemPlace(string key)
    {
        var name = SystemPlaces.ParsingName(key);
        Marshal.ThrowExceptionForHR(SHParseDisplayName(name, IntPtr.Zero, out var item, 0, out _));
        return item != IntPtr.Zero ? item : throw new InvalidOperationException("找不到此系统位置。");
    }

    public static void OpenSystemPlace(string key)
    {
        var item = ResolveSystemPlace(key);
        try
        {
            const uint idList = 0x00000004, synchronous = 0x00000100, noErrorDialog = 0x00000400;
            var info = new ShellExecuteInfo
            {
                Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(),
                Mask = idList | synchronous | noErrorDialog,
                ItemIdList = item,
                Verb = "open",
                Show = 1
            };
            if (!ShellExecuteEx(ref info))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    public static void OpenUninstallSettings()
    {
        using var process = Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true });
    }

    public static void ShowFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || (!File.Exists(path) && !Directory.Exists(path)))
            throw new FileNotFoundException("文件已移动或删除，请刷新应用列表。", path);
        Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _));
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr binding, out IntPtr item, uint flags, out uint attributes);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr children, uint flags);

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static bool CanConfigureAutoStart() => AutoStartCommand() is not null;

    public static void SetAutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath)
            ?? throw new UnauthorizedAccessException("无法打开开机启动注册表项。");
        if (enabled)
        {
            var command = AutoStartCommand() ?? throw new InvalidOperationException("当前运行环境无法注册开机自启。");
            key.SetValue(RunValueName, command, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
    }

    private static string? AutoStartCommand()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path) || Path.GetFileName(path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return null;
        return $"\"{path}\" --silent";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public uint Size, Mask;
        public IntPtr Window;
        public string? Verb, File, Parameters, Directory;
        public int Show;
        public IntPtr Instance, ItemIdList;
        public string? Class;
        public IntPtr ClassKey;
        public uint HotKey;
        public IntPtr Monitor, Process;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo data);
}

internal sealed class ShellIcons : IDisposable
{
    private static readonly Guid ImageFactoryIid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    private const uint SiigbfBiggerSizeOk = 0x00000001;
    private const uint SiigbfIconOnly = 0x00000004;
    private const uint CoInitApartmentThreaded = 0x2;
    private const int IconSize = 96;

    private readonly ConcurrentDictionary<string, Task<BitmapSource?>> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly BlockingCollection<(string Path, TaskCompletionSource<BitmapSource?> Result)> _queue = new();
    private bool _disposed;

    public ShellIcons()
    {
        for (var i = 0; i < 2; i++)
        {
            var worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"DesktopOrganizer.IconLoader.{i + 1}"
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
    }

    public bool TryGetCached(string path, out BitmapSource? bitmap)
    {
        if (_icons.TryGetValue(path, out var task) && task.IsCompletedSuccessfully && task.Result is { } cached)
        {
            bitmap = cached;
            return true;
        }
        bitmap = null;
        return false;
    }

    public Task<BitmapSource?> GetAsync(string path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path))
            return Task.FromResult<BitmapSource?>(null);

        return _icons.GetOrAdd(path, EnqueueLoad);
    }

    public void Remove(string path) => _icons.TryRemove(path, out _);

    public void Clear() => _icons.Clear();

    private Task<BitmapSource?> EnqueueLoad(string path)
    {
        var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add((path, tcs));
        }
        catch (InvalidOperationException)
        {
            tcs.TrySetResult(null);
            return tcs.Task;
        }

        // Do not keep failed/null lookups stuck in the cache forever.
        _ = tcs.Task.ContinueWith(completed =>
        {
            if (completed.IsFaulted || completed.IsCanceled || completed.Result is null)
                _icons.TryRemove(new System.Collections.Generic.KeyValuePair<string, Task<BitmapSource?>>(path, tcs.Task));
        }, TaskScheduler.Default);

        return tcs.Task;
    }

    private void WorkerLoop()
    {
        var initialized = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded) >= 0;
        try
        {
            foreach (var (path, tcs) in _queue.GetConsumingEnumerable())
            {
                try
                {
                    tcs.TrySetResult(ReadIcon(path));
                }
                catch (Exception exception) when (exception is ExternalException or ArgumentException or InvalidOperationException)
                {
                    tcs.TrySetResult(null);
                }
            }
        }
        finally
        {
            if (initialized)
                CoUninitialize();
        }
    }

    private static BitmapSource? ReadIcon(string path)
    {
        var highRes = ReadShellImageFactoryIcon(path);
        if (highRes is not null)
            return highRes;

        return ReadLegacyShellIcon(path);
    }

    private static BitmapSource? ReadShellImageFactoryIcon(string path)
    {
        IShellItemImageFactory? factory = null;
        try
        {
            var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, in ImageFactoryIid, out factory);
            if (hr != 0 || factory is null)
                return null;

            var size = new NativeSize(IconSize, IconSize);
            hr = factory.GetImage(size, SiigbfIconOnly | SiigbfBiggerSizeOk, out var hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
                hr = factory.GetImage(size, SiigbfBiggerSizeOk, out hBitmap);

            if (hr != 0 || hBitmap == IntPtr.Zero)
                return null;

            try
            {
                return BitmapFromHBitmap(hBitmap);
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (factory is not null && Marshal.IsComObject(factory))
                Marshal.ReleaseComObject(factory);
        }
    }

    private static BitmapSource? BitmapFromHBitmap(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<NativeBitmap>(), out var bmp) == 0 || bmp.Width <= 0 || bmp.Height <= 0)
            return null;

        var width = bmp.Width;
        var height = bmp.Height;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
                Compression = 0
            }
        };

        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
            return null;
        try
        {
            if (GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref info, 0) == 0)
                return null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }

        var hasAlpha = false;
        var exceedsAlpha = false;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var b = pixels[i];
            var g = pixels[i + 1];
            var r = pixels[i + 2];
            var a = pixels[i + 3];
            if (a != 0)
                hasAlpha = true;
            if (b > a || g > a || r > a)
                exceedsAlpha = true;
        }

        var format = !hasAlpha ? PixelFormats.Bgr32 : exceedsAlpha ? PixelFormats.Bgra32 : PixelFormats.Pbgra32;
        var source = BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);
        source.Freeze();
        return source;
    }

    private static BitmapSource? ReadLegacyShellIcon(string path)
    {
        const uint shellIcon = 0x00000100;
        var size = (uint)Marshal.SizeOf<ShellFileInfo>();
        IntPtr result;
        ShellFileInfo info;
        if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            if (SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _) != 0 || item == IntPtr.Zero)
                return null;
            try { result = SHGetItemIcon(item, 0, out info, size, shellIcon | 0x00000008); }
            finally { Marshal.FreeCoTaskMem(item); }
        }
        else
        {
            result = SHGetFileInfo(path, 0, out info, size, shellIcon);
        }
        if (result == IntPtr.Zero || info.Icon == IntPtr.Zero)
            return null;

        try
        {
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bitmap.Freeze();
            return bitmap;
        }
        finally
        {
            DestroyIcon(info.Icon);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _queue.CompleteAdding();
        _icons.Clear();
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, uint flags, out IntPtr hBitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize(int cx, int cy)
    {
        public int Cx = cx;
        public int Cy = cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW")]
    private static extern IntPtr SHGetItemIcon(IntPtr item, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr item, uint query, out uint attributes);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hObject, int nCount, out NativeBitmap lpObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] lpvBits, ref BitmapInfo lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint model);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
