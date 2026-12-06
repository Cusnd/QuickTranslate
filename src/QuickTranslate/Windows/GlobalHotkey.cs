using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using QuickTranslate.Core;

namespace QuickTranslate.Windows;

internal interface IHotkeyAvailability
{
    Hotkey? Current { get; }
    bool Available(Hotkey key);
}

internal sealed class GlobalHotkey : IDisposable, IHotkeyAvailability
{
    private readonly NativeShellWindow _window;
    private int _id;
    public Hotkey? Current { get; private set; }
    public event Action? Pressed;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);

    public GlobalHotkey(NativeShellWindow window)
    {
        _window = window;
        _window.MessageReceived += HandleMessage;
    }

    private bool Register(int id, Hotkey key) =>
        RegisterHotKey(_window.Handle, id, (uint)key.Modifiers | 0x4000u, (uint)KeyInterop.VirtualKeyFromKey(key.Key));

    public bool Available(Hotkey key)
    {
        if (Current == key) return true;
        if (!Register(3, key)) return false;
        UnregisterHotKey(_window.Handle, 3);
        return true;
    }

    public bool TryBind(Hotkey key, Action? persist = null)
    {
        if (Current == key) { persist?.Invoke(); return true; }
        int next = _id == 1 ? 2 : 1;
        if (!Register(next, key)) return false;
        try { persist?.Invoke(); }
        catch { UnregisterHotKey(_window.Handle, next); throw; }
        Clear();
        _id = next;
        Current = key;
        return true;
    }

    public void Clear()
    {
        if (_id != 0) UnregisterHotKey(_window.Handle, _id);
        _id = 0;
        Current = null;
    }

    private void HandleMessage(uint message, nint wParam, nint lParam)
    {
        if (message == 0x0312 && _id != 0 && wParam == _id)
        {
            if (Current is Hotkey key && key.Modifiers.HasFlag(ModifierKeys.Alt))
                DesktopInterop.MaskAltMenu();
            Pressed?.Invoke();
        }
    }

    public void Dispose()
    {
        Clear();
        _window.MessageReceived -= HandleMessage;
    }
}
