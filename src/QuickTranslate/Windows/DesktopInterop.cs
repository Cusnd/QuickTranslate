using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace QuickTranslate.Windows;

internal enum PasteOutcome { Pasted, NoTarget, ClipboardChanged, BlockedOrFocusChanged }

internal sealed record CapturedSelection(string LeadingWhitespace, string CoreText, string TrailingWhitespace)
{
    internal static bool IsAllowed(string? raw) =>
        raw is { Length: <= DesktopInterop.MaxCapturedSelectionLength } && !string.IsNullOrWhiteSpace(raw);

    internal static CapturedSelection? FromRaw(string? raw)
    {
        if (raw == null || !IsAllowed(raw)) return null;
        int start = raw.Length - raw.AsSpan().TrimStart().Length;
        int end = raw.AsSpan().TrimEnd().Length;
        return new(raw[..start], raw[start..end], raw[end..]);
    }
}

internal enum UiaCaptureKind { Unavailable, EmptyOrDisallowed, Captured }

internal readonly record struct UiaCapture(UiaCaptureKind Kind, string? Raw = null)
{
    internal static UiaCapture FromRanges(int count, string? raw) =>
        count == 1 && CapturedSelection.IsAllowed(raw)
            ? new(UiaCaptureKind.Captured, raw) : new(UiaCaptureKind.EmptyOrDisallowed);
}

internal interface IClipboardTransfer
{
    // A null version means another owner replaced the text immediately after the write.
    Task<uint?> CopyAsync(string text, nint ownerHwnd, CancellationToken token, CapturedSelection? replacement = null);
    Task<PasteOutcome> PasteAsync(nint target, uint clipboardVersion, nint clipboardOwner, int delay, CancellationToken token);
}

internal interface ISelectionCapture
{
    Task<string?> TryCaptureSelectionAsync(nint target, CancellationToken token);
}

internal sealed class DesktopInterop : IClipboardTransfer, ISelectionCapture
{
    internal const int MaxCapturedSelectionLength = 4000;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private static readonly SemaphoreSlim UiaWorker = new(1, 1);
    internal static bool IsUiaBusy => UiaWorker.CurrentCount == 0;
    internal static event Action? UiaWorkerReleased;
    private static readonly HashSet<string> NonPasteClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland"
    };
    private static readonly HashSet<string> TerminalClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "mintty",
        "VirtualConsoleClass", "PuTTY", "Alacritty", "org.wezfurlong.wezterm", "Ghostty"
    };
    private static readonly HashSet<string> TerminalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "wt", "conhost", "cmd", "powershell", "pwsh",
        "mintty", "alacritty", "wezterm-gui", "herdr-app", "Tabby", "Hyper",
        "kitty", "putty", "ConEmu64", "ConEmu"
    };

    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder buffer, int maxCount);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(System.Drawing.Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint newOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalFree(nint handle);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] internal static extern bool DestroyIcon(nint icon);

    public static bool IsExternal(nint hwnd)
    {
        return hwnd != 0 && IsWindow(hwnd) && GetWindowThreadProcessId(hwnd, out uint pid) != 0 &&
               pid != Environment.ProcessId;
    }

    private static string? GetWindowClassName(nint hwnd)
    {
        var cls = new StringBuilder(128);
        int len = GetClassName(hwnd, cls, cls.Capacity);
        return len > 0 ? cls.ToString(0, len) : null;
    }

    private static string? GetProcessName(uint pid)
    {
        if (pid == 0) return null;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    internal static bool IsTerminalWindow(string? className, string? processName) =>
        (!string.IsNullOrEmpty(className) && TerminalClasses.Contains(className)) ||
        (!string.IsNullOrEmpty(processName) && TerminalProcesses.Contains(processName));

    internal static bool ShouldTryCopy(UiaCaptureKind kind, string? className, string? processName) =>
        kind == UiaCaptureKind.Unavailable && !string.IsNullOrEmpty(processName) &&
        !IsTerminalWindow(className, processName) &&
        !string.Equals(processName, "Code", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(processName, "Code - Insiders", StringComparison.OrdinalIgnoreCase);

    public static bool CanPasteTo(nint hwnd)
    {
        if (!IsExternal(hwnd) || IsIconic(hwnd)) return false;
        string? cls = GetWindowClassName(hwnd);
        return !string.IsNullOrEmpty(cls) && !NonPasteClasses.Contains(cls);
    }

    public static void Activate(nint target)
    {
        if (!IsWindow(target) || GetForegroundWindow() == target) return;
        if (SetForegroundWindow(target)) return;
        nint foreground = GetForegroundWindow();
        uint fgThread = foreground != 0 ? GetWindowThreadProcessId(foreground, out _) : 0;
        uint myThread = GetCurrentThreadId();
        if (fgThread == 0 || fgThread == myThread) return;
        if (!AttachThreadInput(fgThread, myThread, true)) return;
        try { SetForegroundWindow(target); }
        finally { AttachThreadInput(fgThread, myThread, false); }
    }

    public static Point Cursor() => GetCursorPos(out var p) ? p : default;
    public static Rectangle WorkAreaAt(Point point)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfoW(MonitorFromPoint(point, 2 /* MONITOR_DEFAULTTONEAREST */), ref info))
            return Rectangle.FromLTRB(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
        if (SystemParametersInfoW(0x0030 /* SPI_GETWORKAREA */, 0, out var primary, 0))
            return Rectangle.FromLTRB(primary.Left, primary.Top, primary.Right, primary.Bottom);
        return new Rectangle(0, 0, Math.Max(1, GetSystemMetrics(0)), Math.Max(1, GetSystemMetrics(1)));
    }

    // The primary monitor contains the origin in virtual screen coordinates.
    public static Rectangle PrimaryWorkArea() => WorkAreaAt(Point.Empty);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter, out NativeRect value, uint flags);
    [DllImport("user32.dll")] internal static extern int GetSystemMetrics(int index);

    public static double ScaleAt(System.Drawing.Point p) =>
        GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1.0;

    public static void Place(nint hwnd, Rectangle rect) =>
        SetWindowPos(hwnd, 0, rect.X, rect.Y, 0, 0, 0x0015); // NOSIZE | NOZORDER | NOACTIVATE

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    internal static extern int DwmFlush();

    public static bool SetCloaked(nint hwnd, bool cloaked)
    {
        int value = cloaked ? 1 : 0;
        return hwnd != 0 && DwmSetWindowAttribute(hwnd, 13, ref value, sizeof(int)) >= 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    internal static Rectangle BoundsOf(nint hwnd) => GetWindowRect(hwnd, out var r)
        ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;

    public static bool PlaceBounds(nint hwnd, Rectangle bounds) =>
        BoundsOf(hwnd) == bounds || SetWindowPos(hwnd, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0014);

    internal static string NormalizeClipboardText(string text, CapturedSelection? replacement = null)
    {
        string normalized = text.ReplaceLineEndings("\r\n");
        return replacement == null ? normalized : replacement.LeadingWhitespace + normalized + replacement.TrailingWhitespace;
    }

    internal static bool ClipboardMatches(uint expectedSequence, nint expectedOwner, uint sequence, nint owner) =>
        sequence == expectedSequence && (expectedOwner == 0 || owner == expectedOwner);

    public async Task<uint?> CopyAsync(string text, nint ownerHwnd, CancellationToken token, CapturedSelection? replacement = null)
    {
        string normalized = NormalizeClipboardText(text, replacement);
        for (int i = 0; i < 15; i++)
        {
            token.ThrowIfCancellationRequested();
            if (TrySetClipboardText(normalized, ownerHwnd, out uint? sequence)) return sequence;
            await Task.Delay(Math.Min(15 + i * 10, 60), token);
        }
        throw new ExternalException("Unable to write text to the Windows clipboard.");
    }

    private static bool TrySetClipboardText(string text, nint ownerHwnd, out uint? sequence)
    {
        sequence = null;
        int byteLength = checked(text.Length * sizeof(char));
        nint global = 0;
        bool clipboardOpen = false;
        bool closed = false;
        try
        {
            global = GlobalAlloc(GmemMoveable, (nuint)byteLength + sizeof(char));
            if (global == 0) return false;
            nint locked = GlobalLock(global);
            if (locked == 0) return false;
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, locked, text.Length);
                Marshal.WriteInt16(locked, byteLength, 0);
            }
            finally { GlobalUnlock(global); }

            clipboardOpen = OpenClipboard(ownerHwnd);
            if (!clipboardOpen) return false;
            if (!EmptyClipboard()) return false;
            if (SetClipboardData(CfUnicodeText, global) == 0) return false;
            global = 0; // Ownership transferred to Windows clipboard.
        }
        finally
        {
            if (clipboardOpen) closed = CloseClipboard();
            if (global != 0) GlobalFree(global);
        }
        if (!closed) throw new ExternalException("Unable to close the Windows clipboard.");
        // Windows can synthesize more formats on close and advance the sequence.
        uint version = GetClipboardSequenceNumber();
        if (ownerHwnd == 0 || GetClipboardOwner() == ownerHwnd) sequence = version;
        return true; // A completed write must never be retried over a newer owner's data.
    }

    private static bool ModifierHeld() =>
        Down(0x12) || Down(0x11) || Down(0x10) || Down(0x5B) || Down(0x5C);
    private static bool ChordHeld() => ModifierHeld() || Down(0x0D);
    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    public static void MaskAltMenu()
    {
        if (!Down(0x12)) return; // Only mask when Alt is currently held.
        INPUT[] mask = [Key(0xE8), Key(0xE8, up: true)]; // Unassigned VK suppresses DefWindowProc / Electron SC_KEYMENU.
        SendInput((uint)mask.Length, mask, Marshal.SizeOf<INPUT>());
    }

    public async Task<string?> TryCaptureSelectionAsync(nint target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanPasteTo(target) || GetForegroundWindow() != target) return null;
        if (GetWindowThreadProcessId(target, out uint targetPid) == 0) return null;
        string? targetClass = GetWindowClassName(target);

        UiaCapture result = await ReadUiaWithTimeoutAsync(() => TryReadSelectionViaUia(target, targetPid, targetClass), token);
        token.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != target) return null;
        if (result.Kind == UiaCaptureKind.Captured) return result.Raw;
        if (result.Kind != UiaCaptureKind.Unavailable || IsTerminalWindow(targetClass, null)) return null;
        if (!ShouldTryCopy(result.Kind, targetClass, GetProcessName(targetPid))) return null;
        return await TryReadSelectionViaCopyAsync(target, targetPid, token);
    }

    internal static async Task<UiaCapture> ReadUiaWithTimeoutAsync(Func<UiaCapture> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!UiaWorker.Wait(0)) return new(UiaCaptureKind.Unavailable);
        var uiaTask = Task.Run(() =>
        {
            // The provider can outlive WaitAsync. Only the actual worker releases its slot.
            try { return read(); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            { return new UiaCapture(UiaCaptureKind.Unavailable); }
            finally
            {
                UiaWorker.Release();
                UiaWorkerReleased?.Invoke();
            }
        });
        try { return await uiaTask.WaitAsync(TimeSpan.FromMilliseconds(90), token); }
        catch (TimeoutException) { return new(UiaCaptureKind.Unavailable); }
    }

    private static UiaCapture TryReadSelectionViaUia(nint target, uint targetPid, string? targetClass)
    {
        if (GetForegroundWindow() != target) return new(UiaCaptureKind.EmptyOrDisallowed);
        var focused = AutomationElement.FocusedElement;
        if (focused == null) return new(UiaCaptureKind.Unavailable);
        int focusedPid = focused.Current.ProcessId;
        if (focusedPid == Environment.ProcessId) return new(UiaCaptureKind.EmptyOrDisallowed);
        if ((uint)focusedPid != targetPid)
        {
            if (!string.Equals(targetClass, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                return new(UiaCaptureKind.Unavailable);
            if (!BelongsToFrame(focused, target)) return new(UiaCaptureKind.EmptyOrDisallowed);
        }
        if (!focused.TryGetCurrentPattern(TextPattern.Pattern, out object? obj) || obj is not TextPattern textPattern)
            return new(UiaCaptureKind.Unavailable);
        var ranges = textPattern.GetSelection();
        string? raw = ranges is { Length: 1 } ? ranges[0].GetText(MaxCapturedSelectionLength + 1) : null;
        return UiaCapture.FromRanges(ranges?.Length ?? 0, raw);
    }

    private static bool BelongsToFrame(AutomationElement element, nint frame)
    {
        for (AutomationElement? parent = element; parent != null; parent = TreeWalker.RawViewWalker.GetParent(parent))
        {
            nint hwnd = parent.Current.NativeWindowHandle;
            if (hwnd != 0) return hwnd == frame || IsChild(frame, hwnd);
        }
        return false;
    }

    private static async Task<string?> TryReadSelectionViaCopyAsync(nint target, uint targetPid, CancellationToken token)
    {
        long waitEnd = Environment.TickCount64 + 280;
        while (ModifierHeld() && Environment.TickCount64 < waitEnd)
        {
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != target) return null;
            await Task.Delay(10, token);
        }
        token.ThrowIfCancellationRequested();
        if (ModifierHeld() || GetForegroundWindow() != target) return null;

        uint beforeSequence = GetClipboardSequenceNumber();
        INPUT[] copy = [Key(0x11), Key(0x43), Key(0x43, up: true), Key(0x11, up: true)];
        if (SendInput((uint)copy.Length, copy, Marshal.SizeOf<INPUT>()) != copy.Length) return null;

        long copyEnd = Environment.TickCount64 + 120;
        while (GetClipboardSequenceNumber() == beforeSequence && Environment.TickCount64 < copyEnd)
        {
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != target) return null;
            await Task.Delay(10, token);
        }
        token.ThrowIfCancellationRequested();
        uint copiedSequence = GetClipboardSequenceNumber();
        if (copiedSequence == beforeSequence) return null;

        for (int i = 0; i < 6; i++)
        {
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != target || GetClipboardSequenceNumber() != copiedSequence) return null;
            if (TryGetClipboardText(targetPid, out string? text))
            {
                if (GetForegroundWindow() != target || GetClipboardSequenceNumber() != copiedSequence) return null;
                return CapturedSelection.IsAllowed(text) ? text : null;
            }
            await Task.Delay(10, token);
        }
        return null;
    }

    private static bool TryGetClipboardText(uint targetPid, out string? text)
    {
        text = null;
        if (!OpenClipboard(0)) return false; // Busy while the source app finishes writing.
        try
        {
            nint owner = GetClipboardOwner();
            if (owner != 0 && (GetWindowThreadProcessId(owner, out uint ownerPid) == 0 || ownerPid != targetPid))
                return true;
            if (!IsClipboardFormatAvailable(CfUnicodeText)) return true;
            nint handle = GetClipboardData(CfUnicodeText);
            if (handle == 0) return false;
            nuint bytes = GlobalSize(handle);
            if (bytes == 0) return false;
            nint locked = GlobalLock(handle);
            if (locked == 0) return false;
            try { text = ReadBoundedClipboardText(locked, bytes); }
            finally { GlobalUnlock(handle); }
            return true;
        }
        finally { CloseClipboard(); }
    }

    internal static string? ReadBoundedClipboardText(nint data, nuint bytes)
    {
        int limit = (int)Math.Min((ulong)bytes / sizeof(char), MaxCapturedSelectionLength + 1UL);
        for (int length = 0; length < limit; length++)
            if (Marshal.ReadInt16(data, length * sizeof(char)) == 0)
                return Marshal.PtrToStringUni(data, length);
        return null;
    }

    public async Task<PasteOutcome> PasteAsync(nint target, uint clipboardVersion, nint clipboardOwner,
        int delay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanPasteTo(target)) return PasteOutcome.NoTarget;
        Activate(target);
        await Task.Delay(delay, token);
        long end = Environment.TickCount64 + 150;
        while (ChordHeld() && Environment.TickCount64 < end) await Task.Delay(10, token);
        token.ThrowIfCancellationRequested();
        INPUT[] keys = [Key(0x11), Key(0x56), Key(0x56, up: true), Key(0x11, up: true)];
        bool targetReady = !ChordHeld() && CanPasteTo(target) && GetForegroundWindow() == target;
        if (!ClipboardMatches(clipboardVersion, clipboardOwner, GetClipboardSequenceNumber(), GetClipboardOwner()))
            return PasteOutcome.ClipboardChanged;
        if (!targetReady) return PasteOutcome.BlockedOrFocusChanged;
        return SendInput((uint)keys.Length, keys, Marshal.SizeOf<INPUT>()) == keys.Length
            ? PasteOutcome.Pasted : PasteOutcome.BlockedOrFocusChanged;
    }

    private static INPUT Key(ushort vk, bool up = false) => new()
    {
        Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Vk = vk, Flags = up ? 2u : 0u } }
    };
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse; // Defines the native union's size and alignment on x86 and x64.
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput { public ushort Vk, Scan; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nuint Extra; }
}
