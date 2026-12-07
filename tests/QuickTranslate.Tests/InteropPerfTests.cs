using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    internal static async Task CheckSseAndPasteWaitUnits()
    {
        // Exercise the same JSON in both framing paths, including duplicate properties and trailing junk.
        const string choice = """[{"delta":{"content":"first","content":"✓"},"finish_reason":"stop"}]}""";
        foreach (string split in new[] { "", "\r\ndata: " })
        {
            string frame = "data: {\"choices\":" + split + choice;
            Equal("✓", await Parse(frame + "\r\n\r\n" + Done));
            await Reject<InvalidDataException>(() => Parse(frame + " broken\r\n\r\n" + Done));
        }
        await SseEnd();

        const string windowsText = "first\r\nsecond";
        Check(ReferenceEquals(windowsText, DesktopInterop.NormalizeClipboardText(windowsText)));
        Check(ReferenceEquals(windowsText, DesktopInterop.NormalizeClipboardText(windowsText, CapturedSelection.FromRaw("source"))));
        const int delayMs = 45;
        Check(DesktopInterop.GetPasteWaitMilliseconds(delayMs, 0, ready: false) is >= 2 and <= 4);
        Equal(15, DesktopInterop.GetPasteWaitMilliseconds(delayMs, 30, ready: true));
        Equal(0, DesktopInterop.GetPasteWaitMilliseconds(delayMs, 45, ready: true));
        Equal(0, DesktopInterop.GetPasteWaitMilliseconds(delayMs, 65, ready: true));
        Check(DesktopInterop.GetPasteWaitMilliseconds(delayMs, 65, ready: false) is >= 2 and <= 4);
        Equal(0, DesktopInterop.GetPasteWaitMilliseconds(delayMs, 195, ready: false));
    }

    internal static async Task CheckInteropAndSsePerf()
    {
        await CheckSseAndPasteWaitUnits();
        const int delayMs = 45;

        nint previousWindow = DesktopInterop.GetForegroundWindow();
        using var fixture = StartEditFixture();
        nint target = 0;
        try
        {
            string? handle = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (!long.TryParse(handle, out long value) || value == 0)
                throw new InvalidOperationException("External Edit fixture failed to start: " +
                    await fixture.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            target = (nint)value;
            uint thread = EditFixtureThread(target, out uint pid);
            Equal((uint)fixture.Id, pid);
            nint edit = FixtureMessage(target, 0x8001, 0, 0);
            Check(edit != 0);
            DesktopInterop.Activate(target);
            Equal(target, DesktopInterop.GetForegroundWindow());
            var interop = new DesktopInterop();
            const int offset = 70000;
            const string selected = " 选中✓ ";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            nint sample = Marshal.StringToHGlobalUni(new string('x', offset) + selected);
            try { Check(FixtureMessage(edit, 0x000C /* WM_SETTEXT */, 0, sample) != 0); }
            finally { Marshal.FreeHGlobal(sample); }
            FixtureMessage(edit, 0x00B1 /* EM_SETSEL */, offset, offset + selected.Length);
            Equal(new UiaCapture(UiaCaptureKind.Captured, selected), DesktopInterop.TryReadSelectionViaEdit(target, thread, pid));
            Equal(selected, await interop.TryCaptureSelectionAsync(target, timeout.Token));

            FixtureMessage(edit, 0x00B1, offset, offset);
            uint before = DesktopInterop.GetClipboardSequenceNumber();
            int workers = 0;
            void UiaReleased() => Interlocked.Increment(ref workers);
            DesktopInterop.UiaWorkerReleased += UiaReleased;
            try
            {
                // Completed synchronously proves no provider or clipboard poll had to run.
                var empty = interop.TryCaptureSelectionAsync(target, timeout.Token);
                Check(empty.IsCompletedSuccessfully);
                Equal(null, await empty);
                foreach (int mode in new[] { 1, 2 })
                {
                    nint password = FixtureMessage(target, 0x8001, mode, 0);
                    Check(password != 0);
                    FixtureMessage(password, 0x00B1, 0, 6);
                    Equal(mode == 1, (EditFixtureStyle(password, -16) & 0x20) != 0);
                    Check(FixtureMessage(password, 0x00D2 /* EM_GETPASSWORDCHAR */, 0, 0) != 0);
                    Equal(UiaCaptureKind.EmptyOrDisallowed, DesktopInterop.TryReadSelectionViaEdit(target, thread, pid).Kind);
                    var blocked = interop.TryCaptureSelectionAsync(target, timeout.Token);
                    Check(blocked.IsCompletedSuccessfully);
                    Equal(null, await blocked);
                }
                Equal(0, workers);
                Equal(before, DesktopInterop.GetClipboardSequenceNumber());
            }
            finally { DesktopInterop.UiaWorkerReleased -= UiaReleased; }

            // An impossible owner exercises the entire readiness/delay wait while protecting the real clipboard.
            var elapsed = Stopwatch.StartNew();
            var outcome = await interop.PasteAsync(target, before, -1, delayMs, timeout.Token);
            Equal(PasteOutcome.ClipboardChanged, outcome);
            Check(elapsed.Elapsed.TotalMilliseconds >= delayMs);
            Console.WriteLine($"External Edit paste readiness + {delayMs} ms configured delay: {elapsed.Elapsed.TotalMilliseconds:F2} ms (owner guard).");
        }
        finally
        {
            try
            {
                if (target != 0 && DesktopInterop.GetForegroundWindow() == target && DesktopInterop.IsWindow(previousWindow))
                    FixtureMessage(target, 0x8002, previousWindow, 0);
            }
            finally
            {
                if (!fixture.HasExited) fixture.Kill();
                await fixture.WaitForExitAsync();
            }
        }
    }

    [DllImport("user32", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint EditFixtureThread(nint window, out uint processId);
    [DllImport("user32", EntryPoint = "GetWindowLongW")]
    private static extern int EditFixtureStyle(nint window, int index);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern nint EditFixtureSend(nint window, uint message, nint w, nint l, uint flags, uint timeout, out nint result);

    private static nint FixtureMessage(nint window, uint message, nint w, nint l)
    {
        if (EditFixtureSend(window, message, w, l, 2, 1000, out nint result) == 0)
            throw new InvalidOperationException($"External Edit fixture message 0x{message:X} failed ({Marshal.GetLastWin32Error()}).");
        return result;
    }

    private static Process StartEditFixture()
    {
        // Stock Windows PowerShell hosts a real Edit in another process without another test executable.
        const string script = """
            $ErrorActionPreference = 'Stop'
            Add-Type -ReferencedAssemblies System.Windows.Forms,System.Drawing -TypeDefinition @'
            using System;
            using System.Drawing;
            using System.Runtime.InteropServices;
            using System.Windows.Forms;
            public class TestForm : Form {
                [DllImport("user32", CharSet = CharSet.Unicode)]
                static extern IntPtr CreateWindowEx(int ex, string cls, string text, int style, int x, int y, int w, int h, IntPtr parent, IntPtr id, IntPtr instance, IntPtr data);
                [DllImport("user32")] static extern IntPtr SetFocus(IntPtr window);
                [DllImport("user32")] static extern IntPtr GetForegroundWindow();
                [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr pid);
                [DllImport("kernel32")] static extern uint GetCurrentThreadId();
                [DllImport("user32")] static extern bool AttachThreadInput(uint caller, uint foreground, bool attach);
                [DllImport("user32")] static extern bool BringWindowToTop(IntPtr window);
                [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr window);
                [DllImport("user32")] static extern bool DestroyWindow(IntPtr window);
                [DllImport("user32")] static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr w, IntPtr l);
                [DllImport("user32")] static extern int SetWindowLongW(IntPtr window, int index, int value);
                IntPtr edit;
                public TestForm() {
                    ShowInTaskbar = false;
                    StartPosition = FormStartPosition.Manual;
                    Location = new Point(-32000, -32000);
                }
                protected override void OnShown(EventArgs e) {
                    base.OnShown(e);
                    Console.WriteLine(Handle.ToInt64()); Console.Out.Flush();
                }
                protected override void WndProc(ref Message m) {
                    if (m.Msg == 0x8002) {
                        if (GetForegroundWindow() == Handle) SetForegroundWindow(m.WParam);
                        return;
                    }
                    if (m.Msg != 0x8001) { base.WndProc(ref m); return; }
                    if (m.WParam != IntPtr.Zero && GetForegroundWindow() != Handle) { m.Result = IntPtr.Zero; return; }
                    if (edit != IntPtr.Zero) DestroyWindow(edit);
                    int mode = m.WParam.ToInt32();
                    const int style = 0x50000080; // WS_CHILD | WS_VISIBLE | ES_AUTOHSCROLL
                    edit = CreateWindowEx(0, "Edit", "sample", style | (mode == 1 ? 32 : 0), 0, 0, 120, 24,
                        Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (mode == 2) {
                        SendMessageW(edit, 0xCC, (IntPtr)'*', IntPtr.Zero);
                        SetWindowLongW(edit, -16, style);
                    }
                    uint caller = GetCurrentThreadId();
                    uint fg = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
                    bool attached = caller != fg && fg != 0 && AttachThreadInput(caller, fg, true);
                    try { BringWindowToTop(Handle); SetForegroundWindow(Handle); SetFocus(edit); }
                    finally { if (attached) AttachThreadInput(caller, fg, false); }
                    m.Result = edit;
                }
            }
            '@
            [System.Windows.Forms.Application]::Run([TestForm]::new())
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Sta", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("Unable to start external Edit fixture.");
    }
}
