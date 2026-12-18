using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace DesktopOrganizer.Core;

internal sealed class GlobalHotkey : IDisposable
{
    private const int HotkeyId = 0x444F;
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private HwndSource? _source;
    private int? _registeredId;
    private bool _disposed;

    public event EventHandler? Pressed;
    public string CurrentGesture { get; private set; } = "";

    public bool TryRegister(string? gesture, out string? error, Func<bool>? commit = null)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(gesture))
        {
            if (commit?.Invoke() == false)
                return false;
            Unregister();
            return true;
        }

        if (!TryParse(gesture, out var modifiers, out var key, out var normalized))
        {
            error = $"快捷键格式无效：{gesture}";
            return false;
        }

        if (normalized == CurrentGesture)
            return commit?.Invoke() ?? true;

        EnsureSource();
        if (_source is null || _source.IsDisposed)
        {
            error = "无法初始化快捷键窗口。";
            return false;
        }

        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
        {
            error = $"不支持的快捷键：{gesture}";
            return false;
        }

        var nativeMods = ToNativeModifiers(modifiers) | ModNoRepeat;
        // Reserve the new combination while the current one still works. Keep both until the caller commits.
        var candidateId = _registeredId == HotkeyId ? HotkeyId + 1 : HotkeyId;
        var handle = _source.Handle;
        if (!RegisterHotKey(handle, candidateId, nativeMods, vk))
        {
            error = $"快捷键 {normalized} 已被其他程序占用，可在设置中更换。";
            return false;
        }

        try
        {
            if (commit?.Invoke() == false)
                return false;
            Unregister();
            _registeredId = candidateId;
            CurrentGesture = normalized;
            return true;
        }
        finally
        {
            if (_registeredId != candidateId)
                UnregisterHotKey(handle, candidateId);
        }
    }

    private void Unregister()
    {
        if (_registeredId is int id && _source is { IsDisposed: false })
            UnregisterHotKey(_source.Handle, id);
        _registeredId = null;
        CurrentGesture = "";
    }

    public static bool TryParse(string gesture, out ModifierKeys modifiers, out Key key, out string normalized)
    {
        modifiers = ModifierKeys.None;
        key = Key.None;
        normalized = "";

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToUpperInvariant())
            {
                case "CTRL" or "CONTROL":
                    modifiers |= ModifierKeys.Control;
                    break;
                case "ALT":
                    modifiers |= ModifierKeys.Alt;
                    break;
                case "SHIFT":
                    modifiers |= ModifierKeys.Shift;
                    break;
                case "WIN" or "WINDOWS":
                    modifiers |= ModifierKeys.Windows;
                    break;
                default:
                    return false;
            }
        }

        if (modifiers == ModifierKeys.None)
            return false;

        if (!TryParseKey(parts[^1], out key) || IsModifierKey(key))
            return false;

        normalized = Format(modifiers, key);
        return true;
    }

    public static string Format(ModifierKeys modifiers, Key key)
    {
        var parts = new List<string>(4);
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(FormatKey(key));
        return string.Join('+', parts);
    }

    public static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    private static bool TryParseKey(string token, out Key key)
    {
        if (token.Length == 1 && token[0] is >= '0' and <= '9')
        {
            key = Key.D0 + (token[0] - '0');
            return true;
        }
        return token.ToUpperInvariant() switch
        {
            "SPACE" => Assign(Key.Space, out key),
            "TAB" => Assign(Key.Tab, out key),
            "ENTER" or "RETURN" => Assign(Key.Return, out key),
            "ESC" or "ESCAPE" => Assign(Key.Escape, out key),
            "BACK" or "BACKSPACE" => Assign(Key.Back, out key),
            "`" or "OEM3" or "GRAVE" => Assign(Key.Oem3, out key),
            _ => Enum.TryParse(token, ignoreCase: true, out key) && key != Key.None
        };
    }

    private static bool Assign(Key value, out Key target)
    {
        target = value;
        return true;
    }

    private static string FormatKey(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        Key.Oem3 => "`",
        _ => key.ToString()
    };

    private static uint ToNativeModifiers(ModifierKeys modifiers)
    {
        uint native = 0;
        if (modifiers.HasFlag(ModifierKeys.Alt)) native |= ModAlt;
        if (modifiers.HasFlag(ModifierKeys.Control)) native |= ModControl;
        if (modifiers.HasFlag(ModifierKeys.Shift)) native |= ModShift;
        if (modifiers.HasFlag(ModifierKeys.Windows)) native |= ModWin;
        return native;
    }

    private void EnsureSource()
    {
        if (_disposed || _source is { IsDisposed: false })
            return;

        const int popup = unchecked((int)0x80000000);
        const int noActivate = 0x08000000;
        const int toolWindow = 0x00000080;
        var parameters = new HwndSourceParameters("DesktopOrganizer.Hotkey")
        {
            WindowStyle = popup,
            ExtendedWindowStyle = noActivate | toolWindow,
            Width = 0,
            Height = 0
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == _registeredId)
        {
            handled = true;
            Pressed?.Invoke(this, EventArgs.Empty);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Unregister();
        if (_source is { IsDisposed: false } source)
        {
            source.RemoveHook(WndProc);
            source.Dispose();
        }
        _source = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
