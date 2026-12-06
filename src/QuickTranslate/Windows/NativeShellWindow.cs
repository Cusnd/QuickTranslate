using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace QuickTranslate.Windows;

internal sealed class NativeShellWindow : IDisposable
{
    private readonly string _className = "QuickTranslate.Shell." + Guid.NewGuid().ToString("N");
    private readonly nint _instance = GetModuleHandleW(null);
    private readonly WindowProc _windowProc;
    public nint Handle { get; private set; }
    public event Action<uint, nint, nint>? MessageReceived;

    public NativeShellWindow()
    {
        _windowProc = Dispatch;
        var windowClass = new WindowClass { Instance = _instance, ClassName = _className, Proc = _windowProc };
        if (RegisterClassW(ref windowClass) == 0) throw new Win32Exception();
        // An invisible top-level window receives Explorer's registered broadcasts.
        Handle = CreateWindowExW(0x80 /* WS_EX_TOOLWINDOW */, _className, "", 0, 0, 0, 0, 0, 0, 0, _instance, 0);
        if (Handle == 0)
        {
            var error = new Win32Exception();
            UnregisterClassW(_className, _instance);
            throw error;
        }
    }

    private nint Dispatch(nint hwnd, uint message, nint wParam, nint lParam)
    {
        MessageReceived?.Invoke(message, wParam, lParam);
        // The application owns this window's lifetime and handles registered hotkeys itself.
        if (message is 0x0010 /* WM_CLOSE */ or 0x0312 /* WM_HOTKEY */) return 0;
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        MessageReceived = null;
        if (!DestroyWindow(Handle)) throw new Win32Exception();
        Handle = 0;
        if (!UnregisterClassW(_className, _instance)) throw new Win32Exception();
        GC.KeepAlive(_windowProc);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public WindowProc Proc;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool UnregisterClassW(string className, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);
}
