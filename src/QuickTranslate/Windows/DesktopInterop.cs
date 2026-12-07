using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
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
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, ref char buffer, int maxCount);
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
        Span<char> name = stackalloc char[128];
        int length = GetClassNameW(hwnd, ref MemoryMarshal.GetReference(name), name.Length);
        return length > 0 ? new string(name[..length]) : null;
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

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(nint hwnd, nint dstDc, nint dstPoint, nint size,
        nint srcDc, nint srcPoint, uint colorKey, in uint blend, uint flags);

    internal static void ClearLayeredSurface(nint hwnd)
    {
        // AC_SRC_OVER with constant alpha zero; preserve the current size, position and pixel buffer.
        uint transparent = 0;
        UpdateLayeredWindow(hwnd, 0, 0, 0, 0, 0, 0, in transparent, 2 /* ULW_ALPHA */);
    }

    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);

    internal static bool SetEmptyRegion(nint hwnd)
    {
        nint region = CreateRectRgn(0, 0, 0, 0);
        if (region == 0) return false;
        if (SetWindowRgn(hwnd, region, false) != 0) return true; // Windows now owns the region.
        DeleteObject(region);
        return false;
    }

    internal static bool ClearRegion(nint hwnd) => SetWindowRgn(hwnd, 0, true) != 0;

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
        // ReplaceLineEndings reuses the original string when every line ending already matches.
        string normalized = text.ReplaceLineEndings("\r\n");
        if (replacement == null || (replacement.LeadingWhitespace.Length == 0 && replacement.TrailingWhitespace.Length == 0))
            return normalized;
        return string.Concat(replacement.LeadingWhitespace, normalized, replacement.TrailingWhitespace);
    }

    internal static bool ClipboardMatches(uint expectedSequence, nint expectedOwner, uint sequence, nint owner) =>
        sequence == expectedSequence && (expectedOwner == 0 || owner == expectedOwner);

    private const int PollIntervalMs = 3;

    private readonly struct HighResTimerScope : IDisposable
    {
        [DllImport("winmm.dll", ExactSpelling = true)] private static extern uint timeBeginPeriod(uint period);
        [DllImport("winmm.dll", ExactSpelling = true)] private static extern uint timeEndPeriod(uint period);
        private readonly bool active;
        public HighResTimerScope() => active = timeBeginPeriod(1) == 0;
        public void Dispose() { if (active) timeEndPeriod(1); }
    }

    public async Task<uint?> CopyAsync(string text, nint ownerHwnd, CancellationToken token, CapturedSelection? replacement = null)
    {
        token.ThrowIfCancellationRequested();
        string normalized = NormalizeClipboardText(text, replacement);
        token.ThrowIfCancellationRequested();
        if (TrySetClipboardText(normalized, ownerHwnd, out uint? sequence)) return sequence;
        var retry = Stopwatch.StartNew();
        using (new HighResTimerScope())
        {
            while (retry.ElapsedMilliseconds < 120)
            {
                await Task.Delay(PollIntervalMs, token);
                token.ThrowIfCancellationRequested();
                if (TrySetClipboardText(normalized, ownerHwnd, out sequence)) return sequence;
            }
        }
        // Keep the original contention tolerance for long-lived clipboard locks.
        while (retry.ElapsedMilliseconds < 720)
        {
            await Task.Delay(60, token);
            token.ThrowIfCancellationRequested();
            if (TrySetClipboardText(normalized, ownerHwnd, out sequence)) return sequence;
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
            clipboardOpen = OpenClipboard(ownerHwnd);
            if (!clipboardOpen) return false;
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
        uint targetThread = GetWindowThreadProcessId(target, out uint targetPid);
        if (targetThread == 0) return null;
        UiaCapture result = TryReadSelectionViaEdit(target, targetThread, targetPid);
        token.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != target) return null;
        if (result.Kind != UiaCaptureKind.Unavailable) return result.Raw;

        string? targetClass = GetWindowClassName(target);
        result = await ReadUiaWithTimeoutAsync(() => TryReadSelectionViaUia(target, targetPid, targetClass), token);
        token.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != target) return null;
        if (result.Kind == UiaCaptureKind.Captured) return result.Raw;
        if (result.Kind != UiaCaptureKind.Unavailable || IsTerminalWindow(targetClass, null)) return null;
        if (!ShouldTryCopy(result.Kind, targetClass, GetProcessName(targetPid))) return null;
        return await TryReadSelectionViaCopyAsync(target, targetPid, token);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public NativeRect CaretRect;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool IsWindowUnicode(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint hwnd, uint message, nuint wParam, nint lParam,
        uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true)]
    private static extern nint SendSelectionMessage(nint hwnd, uint message, ref uint start, ref uint end,
        uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint SendTextMessage(nint hwnd, uint message, nuint capacity, ref char buffer,
        uint flags, uint timeout, out nuint result);

    private const uint AbortIfHung = 2, EditTimeoutMs = 15;

    private static nint GetThreadFocus(uint thread)
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetGUIThreadInfo(thread, ref info) ? info.Focus : 0;
    }

    private static nint GetFocusedEdit(nint target, uint thread, uint targetPid)
    {
        nint focus = GetThreadFocus(thread);
        return focus != 0 && GetWindowThreadProcessId(focus, out uint pid) != 0 && pid == targetPid &&
            (focus == target || IsChild(target, focus)) &&
            string.Equals(GetWindowClassName(focus), "Edit", StringComparison.OrdinalIgnoreCase) ? focus : 0;
    }

    private static bool IsPasswordOrUnverified(nint edit)
    {
        int style = GetWindowLongW(edit, -16 /* GWL_STYLE */);
        return (style & 0x20 /* ES_PASSWORD */) != 0 || (style == 0 && Marshal.GetLastPInvokeError() != 0) ||
            SendMessageTimeoutW(edit, 0xD2 /* EM_GETPASSWORDCHAR */, 0, 0, AbortIfHung, EditTimeoutMs, out nuint mask) == 0 ||
            mask != 0;
    }

    internal static UiaCapture TryReadSelectionViaEdit(nint target, uint targetThreadId, uint targetPid)
    {
        if (targetPid == Environment.ProcessId || GetForegroundWindow() != target)
            return new(UiaCaptureKind.EmptyOrDisallowed);
        nint edit = GetFocusedEdit(target, targetThreadId, targetPid);
        if (edit == 0) return new(UiaCaptureKind.Unavailable);
        if (IsPasswordOrUnverified(edit)) return new(UiaCaptureKind.EmptyOrDisallowed);

        // The packed result only has 16-bit offsets. User32 marshals the two full DWORDs.
        uint start = uint.MaxValue, end = uint.MaxValue;
        if (SendSelectionMessage(edit, 0xB0 /* EM_GETSEL */, ref start, ref end, AbortIfHung, EditTimeoutMs, out _) == 0 ||
            start == uint.MaxValue || end < start) return new(UiaCaptureKind.Unavailable);
        if (start == end) return new(UiaCaptureKind.EmptyOrDisallowed);
        if (end - start > MaxCapturedSelectionLength || !IsWindowUnicode(edit)) return new(UiaCaptureKind.Unavailable);

        // Bound the size of the Edit, then copy only the prefix through the selection end.
        if (SendMessageTimeoutW(edit, 0x0E /* WM_GETTEXTLENGTH */, 0, 0, AbortIfHung, EditTimeoutMs, out nuint length) == 0 ||
            length > 256 * 1024 || end > length) return new(UiaCaptureKind.Unavailable);
        int capacity = (int)end + 1;
        char[]? rented = null;
        Span<char> buffer = capacity <= 512 ? stackalloc char[capacity] : (rented = ArrayPool<char>.Shared.Rent(capacity));
        try
        {
            if (SendTextMessage(edit, 0x0D /* WM_GETTEXT */, (nuint)capacity, ref MemoryMarshal.GetReference(buffer),
                AbortIfHung, EditTimeoutMs, out nuint copied) == 0 || copied != end)
                return new(UiaCaptureKind.Unavailable);
            if (GetForegroundWindow() != target || GetThreadFocus(targetThreadId) != edit || IsPasswordOrUnverified(edit))
                return new(UiaCaptureKind.EmptyOrDisallowed);
            return UiaCapture.FromRanges(1, new string(buffer[(int)start..(int)end]));
        }
        finally
        {
            if (rented != null)
            {
                buffer[..capacity].Clear();
                ArrayPool<char>.Shared.Return(rented);
            }
        }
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
        if (focused.Current.IsPassword) return new(UiaCaptureKind.EmptyOrDisallowed);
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
        if (ModifierHeld())
        {
            var wait = Stopwatch.StartNew();
            using (new HighResTimerScope())
            {
                while (ModifierHeld() && wait.ElapsedMilliseconds < 120)
                {
                    token.ThrowIfCancellationRequested();
                    if (GetForegroundWindow() != target) return null;
                    await Task.Delay(PollIntervalMs, token);
                }
            }
            while (ModifierHeld() && wait.ElapsedMilliseconds < 280)
            {
                token.ThrowIfCancellationRequested();
                if (GetForegroundWindow() != target) return null;
                await Task.Delay(10, token);
            }
        }
        token.ThrowIfCancellationRequested();
        if (ModifierHeld() || GetForegroundWindow() != target) return null;

        using var timer = new HighResTimerScope();
        uint thread = GetWindowThreadProcessId(target, out uint pid);
        if (thread == 0 || pid != targetPid) return null;
        nint edit = GetFocusedEdit(target, thread, targetPid);
        if (edit != 0 && IsPasswordOrUnverified(edit)) return null;
        if (GetForegroundWindow() != target) return null;
        uint beforeSequence = GetClipboardSequenceNumber();
        INPUT[] copy = [Key(0x11), Key(0x43), Key(0x43, up: true), Key(0x11, up: true)];
        if (SendInput((uint)copy.Length, copy, Marshal.SizeOf<INPUT>()) != copy.Length) return null;

        var copyWait = Stopwatch.StartNew();
        while (GetClipboardSequenceNumber() == beforeSequence && copyWait.ElapsedMilliseconds < 120)
        {
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != target) return null;
            await Task.Delay(PollIntervalMs, token);
        }
        token.ThrowIfCancellationRequested();
        uint copiedSequence = GetClipboardSequenceNumber();
        if (copiedSequence == beforeSequence) return null;

        copyWait.Restart();
        do
        {
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != target || GetClipboardSequenceNumber() != copiedSequence) return null;
            if (TryGetClipboardText(targetPid, out string? text))
            {
                if (GetForegroundWindow() != target || GetClipboardSequenceNumber() != copiedSequence) return null;
                return CapturedSelection.IsAllowed(text) ? text : null;
            }
            await Task.Delay(PollIntervalMs, token);
        } while (copyWait.ElapsedMilliseconds < 60);
        token.ThrowIfCancellationRequested();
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

    internal static int GetPasteWaitMilliseconds(int delay, long elapsed, bool ready)
    {
        long remaining = delay - elapsed;
        if (ready) return (int)Math.Max(0, remaining);
        return (int)Math.Clamp(remaining + 150, 0, PollIntervalMs);
    }

    public async Task<PasteOutcome> PasteAsync(nint target, uint clipboardVersion, nint clipboardOwner,
        int delay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanPasteTo(target)) return PasteOutcome.NoTarget;
        var elapsed = Stopwatch.StartNew();
        Activate(target);
        // A configured delay may be several seconds. Only its tail needs a precise timer.
        long coarseWait = delay - elapsed.ElapsedMilliseconds - 35;
        if (coarseWait > 0) await Task.Delay((int)coarseWait, token);
        using var timer = new HighResTimerScope();
        while (true)
        {
            bool ready = GetForegroundWindow() == target && !ChordHeld();
            int wait = GetPasteWaitMilliseconds(delay, elapsed.ElapsedMilliseconds, ready);
            if (wait == 0) break;
            await Task.Delay(wait, token);
        }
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
