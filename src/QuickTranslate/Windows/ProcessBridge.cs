using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using QuickTranslate.Core;

namespace QuickTranslate.Windows;

internal enum WorkerAction { Summon, Toggle, OpenSettings, Exit }
internal readonly record struct WorkerCommand(WorkerAction Action, nint Foreground = 0, int X = 0, int Y = 0);

internal static class BridgeWire
{
    internal static readonly bool Trace = Environment.GetEnvironmentVariable("QUICKTRANSLATE_TRACE_IPC") == "1";
    internal static double Microseconds(long ticks) => ticks * (1_000_000d / Stopwatch.Frequency);

    internal static StreamWriter Writer(Stream stream) =>
        new(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

    internal static string Pack(string? text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));
    internal static string Unpack(string text) => Encoding.UTF8.GetString(Convert.FromBase64String(text));
    internal static bool IsPipeError(Exception ex) => ex is IOException or ObjectDisposedException or
        InvalidOperationException or OperationCanceledException or UnauthorizedAccessException or TimeoutException;

    [DllImport("kernel32.dll")] internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")] internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("user32.dll")] internal static extern bool AllowSetForegroundWindow(int pid);
}

// Session ownership, RPC handlers and all server writes run on the shell window's thread.
internal sealed class HostBridge(Action<Action> postToHost, Func<string?> currentHotkey,
    Func<string, bool> available, Func<AppConfig, bool?, string?> save, Action<string> notify) : IDisposable
{
    private sealed record Pending(WorkerCommand Command, bool Retried);
    private sealed class Session(NamedPipeServerStream pipe, Process child) : IDisposable
    {
        internal readonly NamedPipeServerStream Pipe = pipe;
        internal readonly Process Child = child;
        internal readonly Queue<(long Id, Pending Item)> Pending = new();
        internal StreamWriter? Writer;
        internal long LastId;
        public void Dispose() { Pipe.Dispose(); Child.Dispose(); }
    }

    private Session? _active;
    private bool _closed;

    public void Send(WorkerCommand command) => Send(new Pending(command, false));

    private void Send(Pending item)
    {
        long start = BridgeWire.Trace && _active?.Writer != null ? Stopwatch.GetTimestamp() : 0;
        if (_closed) return;
        try
        {
            // A connected pipe reports worker death on read or write. Probe the process
            // only during startup, when the server could still be waiting for a connection.
            if (_active is { Writer: null } connecting && connecting.Child.HasExited) Lost(connecting);
            var s = _active ??= Start();
            long foregroundStart = start == 0 ? 0 : Stopwatch.GetTimestamp();
            BridgeWire.AllowSetForegroundWindow(s.Child.Id);
            long foregroundEnd = start == 0 ? 0 : Stopwatch.GetTimestamp();
            long id = ++s.LastId;
            s.Pending.Enqueue((id, item));
            if (s.Writer != null)
            {
                long writeStart = start == 0 ? 0 : Stopwatch.GetTimestamp();
                WriteCommand(s, id, item.Command, writeStart);
                if (start != 0)
                {
                    long end = Stopwatch.GetTimestamp();
                    Console.Error.WriteLine(FormattableString.Invariant($"QT_IPC action={item.Command.Action} id={id} send_us={BridgeWire.Microseconds(end-start):F2} foreground_us={BridgeWire.Microseconds(foregroundEnd-foregroundStart):F2} write_us={BridgeWire.Microseconds(end-writeStart):F2}"));
                }
            }
        }
        catch (Exception ex) when (BridgeWire.IsPipeError(ex) || ex is Win32Exception)
        {
            if (_active != null) Lost(_active);
            else notify("无法启动翻译窗口：" + ex.Message);
        }
    }

    private Session Start()
    {
        string name = "QuickTranslate-" + Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            start.ArgumentList.Add("--ui-worker");
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(name);
            var session = new Session(pipe, Process.Start(start)!);
            _ = ReadAsync(session, session.Child.Id);
            return session;
        }
        catch { pipe.Dispose(); throw; }
    }

    private async Task ReadAsync(Session s, int childPid)
    {
        try
        {
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
                await s.Pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!BridgeWire.GetNamedPipeClientProcessId(s.Pipe.SafePipeHandle, out uint peer) || peer != childPid) return;
            postToHost(() =>
            {
                if (_active != s) return;
                try
                {
                    s.Writer = BridgeWire.Writer(s.Pipe);
                    foreach (var (id, item) in s.Pending) WriteCommand(s, id, item.Command);
                }
                catch (Exception ex) when (BridgeWire.IsPipeError(ex)) { Lost(s); }
            });
            using var reader = new StreamReader(s.Pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
                postToHost(() => Handle(s, line));
        }
        catch (Exception ex) when (BridgeWire.IsPipeError(ex)) { }
        finally { postToHost(() => Lost(s)); }
    }

    private static void WriteCommand(Session s, long id, WorkerCommand c, long stamp = 0)
    {
        var line = FormattableString.Invariant($"cmd\t{id}\t{(int)c.Action}\t{(long)c.Foreground}\t{c.X}\t{c.Y}");
        if (stamp != 0) line += "\t" + stamp.ToString(CultureInfo.InvariantCulture);
        s.Writer!.WriteLine(line);
    }

    private void Handle(Session s, string line)
    {
        if (_active != s || s.Writer == null) return;
        try
        {
            string[] fields = line.Split('\t');
            if (fields[0] == "ack")
            {
                long id = long.Parse(fields[1], CultureInfo.InvariantCulture);
                while (s.Pending.TryPeek(out var cmd) && cmd.Id <= id)
                {
                    s.Pending.Dequeue();
                    if (cmd.Id == id && fields.Length == 3 && BridgeWire.Trace)
                    {
                        long ticks = long.Parse(fields[2], CultureInfo.InvariantCulture);
                        Console.Error.WriteLine(FormattableString.Invariant($"QT_IPC_RECEIVE action={cmd.Item.Command.Action} id={id} receive_us={BridgeWire.Microseconds(ticks):F2}"));
                    }
                }
                return;
            }
            string value = BridgeWire.Unpack(fields[2]);
            if (fields[0] == "notify") { notify(value); return; }
            // The UI has processed all commands through this sequence number. A concurrent
            // summon either vetoes retirement here or starts a fresh session after this reply.
            bool retire = fields[0] == "retire" && value == s.LastId.ToString(CultureInfo.InvariantCulture);
            string? result = fields[0] switch
            {
                "current" => currentHotkey(),
                "available" => available(value) ? "1" : "0",
                "save" => Save(value),
                "retire" => retire ? "1" : "0",
                _ => throw new InvalidDataException("Unknown worker request.")
            };
            s.Writer.WriteLine($"reply\t{fields[1]}\t{BridgeWire.Pack(result)}");
            if (retire) { _active = null; s.Dispose(); }
        }
        catch (Exception ex) when (BridgeWire.IsPipeError(ex) || ex is FormatException or IndexOutOfRangeException or JsonException)
        { Lost(s); }
    }

    private string? Save(string value)
    {
        bool? startup = value[0] switch { '1' => true, '0' => false, _ => null };
        var config = JsonSerializer.Deserialize(value.AsSpan(1), AppJsonContext.Default.AppConfig)
            ?? throw new InvalidDataException("Missing settings.");
        return save(config, startup);
    }

    private void Lost(Session s)
    {
        if (_active != s) return;
        _active = null;
        s.Dispose();
        foreach (var (_, item) in s.Pending)
        {
            if (!item.Retried) Send(item with { Retried = true });
            else notify("翻译窗口连接已断开，请重新呼出。");
        }
    }

    public void Dispose()
    {
        _closed = true;
        if (_active is not { } s) return;
        _active = null;
        try { if (s.Writer != null) WriteCommand(s, ++s.LastId, new(WorkerAction.Exit)); }
        catch (Exception ex) when (BridgeWire.IsPipeError(ex)) { }
        finally { s.Dispose(); }
    }
}

internal sealed class WorkerBridge : IHotkeyAvailability, IDisposable
{
    private const string Disconnected = "托盘主进程连接已断开。";
    private readonly NamedPipeClientStream _pipe;
    private readonly Process? _parent;
    private readonly Action<Action> _post;
    private readonly Action<WorkerCommand> _onCommand;
    private readonly Action _shutdown;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private TaskCompletionSource<string>? _reply;
    private int _requestId;
    private long _delivered;
    private int _ending;
    private Timer? _exitDeadline;

    internal WorkerBridge(int parentPid, string pipeName, Action<Action> postToUi,
        Action<WorkerCommand> onCommand, Action shutdown)
    {
        _post = postToUi;
        _onCommand = onCommand;
        _shutdown = shutdown;
        _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try
        {
            _parent = Process.GetProcessById(parentPid);
            _parent.Exited += ParentExited;
            _parent.EnableRaisingEvents = true;
            if (_parent.HasExited) { Disconnect(); return; }
            _ = ReadAsync(parentPid);
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
        { Disconnect(); }
    }

    private async Task ReadAsync(int parentPid)
    {
        try
        {
            await _pipe.ConnectAsync(10000).ConfigureAwait(false);
            if (!BridgeWire.GetNamedPipeServerProcessId(_pipe.SafePipeHandle, out uint peer) || peer != parentPid) return;
            lock (_gate) _writer = BridgeWire.Writer(_pipe);
            using var reader = new StreamReader(_pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
            {
                long received = BridgeWire.Trace ? Stopwatch.GetTimestamp() : 0;
                var f = line.Split('\t');
                if (f[0] == "reply")
                {
                    int reqId = int.Parse(f[1], CultureInfo.InvariantCulture);
                    lock (_gate) { if (reqId == _requestId) _reply?.TrySetResult(BridgeWire.Unpack(f[2])); }
                }
                else if (f[0] == "cmd")
                {
                    long id = long.Parse(f[1], CultureInfo.InvariantCulture);
                    string ack = "ack\t" + id.ToString(CultureInfo.InvariantCulture);
                    if (received != 0 && f.Length == 7)
                    {
                        // Stopwatch uses the shared Windows QPC clock in both processes.
                        long sent = long.Parse(f[6], CultureInfo.InvariantCulture);
                        ack += "\t" + (received - sent).ToString(CultureInfo.InvariantCulture);
                    }
                    var cmd = new WorkerCommand((WorkerAction)int.Parse(f[2], CultureInfo.InvariantCulture),
                        (nint)long.Parse(f[3], CultureInfo.InvariantCulture), int.Parse(f[4], CultureInfo.InvariantCulture),
                        int.Parse(f[5], CultureInfo.InvariantCulture));
                    _post(() =>
                    {
                        _delivered = id;
                        _onCommand(cmd);
                        if (cmd.Action != WorkerAction.Exit) TryWrite(ack);
                    });
                }
            }
        }
        catch (Exception ex) when (BridgeWire.IsPipeError(ex) || ex is FormatException or IndexOutOfRangeException) { }
        finally { Disconnect(); }
    }

    public Hotkey? Current => HotkeyParser.TryParse(Request("current", ""), out var key) ? key : null;
    public bool Available(Hotkey key) => Request("available", key.ToString()) == "1";
    internal string? Save(AppConfig config, bool? startupChange)
    {
        string data = (startupChange switch { true => "1", false => "0", null => "-" }) +
            JsonSerializer.Serialize(config, AppJsonContext.Default.AppConfig);
        string? response = Request("save", data);
        return response == "" ? null : response ?? Disconnected;
    }

    internal void Notify(string message) => TryWrite("notify\t0\t" + BridgeWire.Pack(message));
    internal bool TryRetire() => Request("retire", _delivered.ToString(CultureInfo.InvariantCulture)) == "1";

    // Only the dispatcher issues synchronous requests. The independent pipe reader always
    // remains free to deliver replies while the dispatcher is checking or saving settings.
    private string? Request(string operation, string value)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id;
        lock (_gate)
        {
            if (_ending != 0 || _writer == null) return null;
            id = ++_requestId;
            _reply = completion;
        }
        if (!TryWrite($"{operation}\t{id}\t{BridgeWire.Pack(value)}")) return null;
        try { return completion.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult(); }
        catch (Exception ex) when (BridgeWire.IsPipeError(ex)) { return null; }
        finally { lock (_gate) { if (_reply == completion) _reply = null; } }
    }

    private bool TryWrite(string line)
    {
        try
        {
            lock (_gate)
            {
                if (_ending != 0 || _writer == null) return false;
                _writer.WriteLine(line);
            }
            return true;
        }
        catch (Exception ex) when (BridgeWire.IsPipeError(ex)) { Disconnect(); return false; }
    }

    private void ParentExited(object? sender, EventArgs args) => Disconnect();

    private void Disconnect()
    {
        if (Interlocked.Exchange(ref _ending, 1) != 0) return;
        // The parent may have died while the UI thread is blocked in a native call.
        _exitDeadline = new Timer(_ => Environment.Exit(0), null, 3000, Timeout.Infinite);
        _pipe.Dispose();
        lock (_gate) _reply?.TrySetException(new EndOfStreamException());
        _post(_shutdown);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _ending, 1);
        _pipe.Dispose();
        _exitDeadline?.Dispose();
        if (_parent != null) { _parent.Exited -= ParentExited; _parent.Dispose(); }
    }
}
