using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

namespace QuickTranslate.Windows;

internal enum TrayCommand : uint { None, Summon, Settings, OpenConfig, Startup, Exit }

internal sealed class TrayHost : IDisposable
{
    private const uint Callback = 0x8001, IconId = 1;
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetFocus = 3, NimSetVersion = 4;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifInfo = 0x10, NifShowTip = 0x80;
    private const uint WmContextMenu = 0x007B, WmLeftDoubleClick = 0x0203, WmRightDown = 0x0204,
        WmRightUp = 0x0205, NinKeySelect = 0x0401;
    private readonly NativeShellWindow _window;
    private readonly Func<string> _summonLabel;
    private readonly Action<TrayCommand, nint> _invoke;
    private readonly uint _taskbarCreated;
    private const nuint RetryTimer = 0x5154;
    private TrayIcon? _icon;
    private bool _version4, _installed, _disposed;
    private int _retries;
    private nint? _rightDownTarget;
    private string? _pendingNotice;
    public bool IsMenuTracking { get; private set; }
    public event Action? MenuTrackingChanged;

    public TrayHost(NativeShellWindow window, Func<string> summonLabel, Action<TrayCommand, nint> invoke)
    {
        _window = window;
        _summonLabel = summonLabel;
        _invoke = invoke;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        if (_taskbarCreated == 0) throw new Win32Exception();
        _window.MessageReceived += HandleMessage;
        try { RegisterIcon(); }
        catch { Dispose(); throw; }
    }

    private NotifyIconData Data(uint flags = 0) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = _window.Handle, Id = IconId, Flags = flags
    };

    private void RegisterIcon()
    {
        _icon ??= TrayIcon.Create(IconSize());
        var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
        data.CallbackMessage = Callback;
        data.Icon = _icon.DangerousGetHandle();
        data.Tip = "QuickTranslate";
        // TaskbarCreated is also broadcast on some DPI changes while our icon still exists.
        _installed = Shell_NotifyIconW(NimAdd, ref data) || Shell_NotifyIconW(NimModify, ref data);
        if (!_installed)
        {
            if (++_retries <= 5) SetTimer(_window.Handle, RetryTimer, 1000, 0);
            return;
        }
        _retries = 0;
        KillTimer(_window.Handle, RetryTimer);
        data = Data();
        data.Version = 4;
        _version4 = Shell_NotifyIconW(NimSetVersion, ref data);
        RefreshIconSize();
        if (_pendingNotice is { } notice)
        {
            _pendingNotice = null;
            Notify(notice);
        }
    }

    private bool TryIconRect(out Rectangle rectangle)
    {
        var id = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = _window.Handle, Id = IconId };
        if (Shell_NotifyIconGetRect(ref id, out var rect) >= 0)
        {
            rectangle = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            return rectangle.Width > 0 && rectangle.Height > 0;
        }
        rectangle = default;
        return false;
    }

    private int IconSize()
    {
        const int smallIconWidth = 49;
        try
        {
            uint dpi = _installed && TryIconRect(out var rect)
                ? (uint)Math.Round(96 * DesktopInterop.ScaleAt(rect.Location))
                : GetDpiForWindow(_window.Handle);
            int size = GetSystemMetricsForDpi(smallIconWidth, dpi);
            if (size > 0) return size;
        }
        catch (EntryPointNotFoundException) { }
        return Math.Max(1, DesktopInterop.GetSystemMetrics(smallIconWidth));
    }

    private void RefreshIconSize()
    {
        if (!_installed) return;
        int size = IconSize();
        if (_icon?.PixelSize == size) return;
        var next = TrayIcon.Create(size);
        var data = Data(NifIcon);
        data.Icon = next.DangerousGetHandle();
        if (Shell_NotifyIconW(NimModify, ref data))
        {
            _icon?.Dispose();
            _icon = next;
        }
        else next.Dispose();
    }

    public void Notify(string text)
    {
        if (!_installed) { _pendingNotice = text; return; }
        var data = Data(NifInfo);
        data.InfoTitle = "QuickTranslate";
        data.Info = text.Length < 256 ? text : text[..255];
        data.InfoFlags = 1; // NIIF_INFO
        Shell_NotifyIconW(NimModify, ref data);
    }

    private void HandleMessage(uint message, nint wParam, nint lParam)
    {
        if (message == 0x0113 /* WM_TIMER */ && (nuint)wParam == RetryTimer)
        {
            KillTimer(_window.Handle, RetryTimer);
            if (!_installed) RegisterIcon();
        }
        else if (message == _taskbarCreated)
        {
            _rightDownTarget = null;
            _retries = 0;
            RegisterIcon();
        }
        else if (message is 0x02E0 or 0x007E or 0x001A) // DPI, display or system settings changed
            RefreshIconSize();
        else if (message == Callback && _installed)
        {
            switch (DecodeCallback(_version4, wParam, lParam))
            {
                case WmRightDown:
                    _rightDownTarget = DesktopInterop.GetForegroundWindow();
                    break;
                case WmContextMenu when _version4:
                case WmRightUp when !_version4:
                    OpenMenu(wParam);
                    break;
                case WmLeftDoubleClick:
                case NinKeySelect:
                    _rightDownTarget = null;
                    _invoke(TrayCommand.Settings, 0);
                    break;
            }
        }
    }

    internal static uint DecodeCallback(bool version4, nint wParam, nint lParam)
    {
        uint packed = unchecked((uint)lParam);
        uint id = version4 ? packed >> 16 : unchecked((uint)wParam);
        if (id != IconId) return 0;
        return version4 ? packed & 0xffff : packed;
    }

    internal static bool PopulateMenu(nint menu, string summonLabel, bool? startup)
    {
        uint state = startup == true ? 8u /* MF_CHECKED */ : startup == null ? 1u /* MF_GRAYED */ : 0;
        return AppendMenuW(menu, 0, (nuint)TrayCommand.Summon, summonLabel) &&
            AppendMenuW(menu, 0, (nuint)TrayCommand.Settings, "设置…") &&
            AppendMenuW(menu, 0, (nuint)TrayCommand.OpenConfig, "打开 config.json") &&
            AppendMenuW(menu, state, (nuint)TrayCommand.Startup, "开机自启") &&
            AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, 0, null) &&
            AppendMenuW(menu, 0, (nuint)TrayCommand.Exit, "退出");
    }

    private void OpenMenu(nint coordinates)
    {
        if (IsMenuTracking) return;
        var pressed = _rightDownTarget;
        _rightDownTarget = null;
        int xy = unchecked((int)coordinates);
        bool keyboard = pressed == null || (_version4 && xy == -1);
        nint target = keyboard ? DesktopInterop.GetForegroundWindow() : pressed.GetValueOrDefault();
        if (!DesktopInterop.CanPasteTo(target)) target = 0;
        Point anchor = DesktopInterop.Cursor();
        if (keyboard && TryIconRect(out var rect)) anchor = new Point(rect.Left, rect.Bottom);
        else if (!keyboard && _version4) anchor = new Point(unchecked((short)xy), unchecked((short)(xy >> 16)));

        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        var selected = TrayCommand.None;
        IsMenuTracking = true;
        try
        {
            MenuTrackingChanged?.Invoke();
            if (!PopulateMenu(menu, _summonLabel(), StartupEntry.Enabled)) return;
            SetForegroundWindow(_window.Handle);
            const uint flags = 0x0002 | 0x0100 | 0x0080; // TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY
            selected = (TrayCommand)TrackPopupMenuEx(menu, flags, anchor.X, anchor.Y, _window.Handle, 0);
        }
        finally
        {
            if (!_disposed) PostMessageW(_window.Handle, 0, 0, 0);
            DestroyMenu(menu);
            IsMenuTracking = false;
            MenuTrackingChanged?.Invoke();
        }
        if (_disposed) return;
        if (selected != TrayCommand.None) _invoke(selected, target);
        else if (DesktopInterop.GetForegroundWindow() == _window.Handle)
        {
            var data = Data();
            Shell_NotifyIconW(NimSetFocus, ref data);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        KillTimer(_window.Handle, RetryTimer);
        _window.MessageReceived -= HandleMessage;
        if (_installed)
        {
            var data = Data();
            Shell_NotifyIconW(NimDelete, ref data);
            _installed = false;
        }
        _icon?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconIdentifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint operation, ref NotifyIconData data);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(ref IconIdentifier id, out NativeRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint window, nuint id, uint milliseconds, nint callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint window, nuint id);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
}
