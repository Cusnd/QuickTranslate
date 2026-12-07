using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    internal static Task CheckWorkerLifecycle() => WithFiles(WorkerFlow.Run);

    private static class WorkerFlow
    {
        private const string PopupTitle = "QuickTranslate", SettingsTitle = "QuickTranslate 设置";
        private const uint CtrlShift = 0x0006;
        private const int F23 = 0x86, F24 = 0x87;

        internal static async Task Run(string dir)
        {
            var output = new DirectoryInfo(Path.GetDirectoryName(typeof(Program).Assembly.Location)!);
            string exe = Path.GetFullPath(Path.Combine(output.FullName, "../../../../..",
                "src/QuickTranslate/bin", output.Parent!.Name, output.Name, "QuickTranslate.exe"));
            if (!File.Exists(exe)) throw new FileNotFoundException("Build the matching app configuration first.", exe);
            var store = new ConfigService(Path.Combine(dir, "config.json"));
            var config = new AppConfig(Hotkey: "Ctrl+Shift+F23", EnvFilePath: Path.Combine(dir, "missing.env"));
            store.Save(config);
            Require(IsFree(F23) && IsFree(F24), "The two fixture shortcuts are already in use.");
            bool trace = Environment.GetEnvironmentVariable("QUICKTRANSLATE_TRACE_IPC") == "1";
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)!, RedirectStandardError = trace
            };
            start.Environment["QUICKTRANSLATE_MUTEX_NAME"] = @"Local\QuickTranslate.Tests." + Guid.NewGuid().ToString("N");
            start.Environment[ConfigPathResolver.FileVariable] = store.FilePath;
            start.Environment["QUICKTRANSLATE_WORKER_IDLE_SECONDS"] = "2";

            Process StartHost()
            {
                var process = Process.Start(start)!;
                if (trace)
                {
                    int pid = process.Id;
                    process.ErrorDataReceived += (_, e) =>
                    {
                        if (e.Data != null) Console.WriteLine($"host[{pid}] {e.Data}");
                    };
                    process.BeginErrorReadLine();
                }
                return process;
            }

            using var host = StartHost();
            Process? first = null, second = null;
            try
            {
                Console.WriteLine($"WorkerFlow host PID={host.Id}");
                nint shell = await WindowReady(() => FindShell(host.Id), "native shell");
                CheckHostReady(shell, F23);
                await Task.Delay(600);
                using var duplicate = StartHost();
                await Exited(duplicate, "duplicate host rejection");
                Require(!host.HasExited && !IsFree(F23), "Duplicate launch displaced the first host.");

                Command(shell, TrayCommand.Summon);
                nint popup = await WindowReady(() => FindChildWindow(host.Id, PopupTitle), "first worker popup");
                first = WindowOwner(popup);
                Console.WriteLine($"WorkerFlow worker PID={first.Id}");
                Command(shell, TrayCommand.Settings);
                nint settings = await WindowReady(() => FindVisible(first.Id, SettingsTitle), "worker settings");
                await Task.Delay(2200);
                Require(!first.HasExited && IsWindowVisible(settings), "Visible settings retired prematurely.");
                CloseWindow(settings);
                await Until(() => !IsWindowVisible(settings), "settings dismissal");

                await MeasureWarmOpenings(shell, popup);
                // Opening settings immediately dismisses the popup and avoids simulated keyboard input.
                Command(shell, TrayCommand.Settings);
                settings = await WindowReady(() => FindVisible(first.Id, SettingsTitle), "second settings window");
                var quiet = Stopwatch.StartNew();
                CloseWindow(settings);
                await Exited(first, "two-second quiet retirement");
                Require(quiet.Elapsed >= TimeSpan.FromSeconds(1.9), "Worker retired before the quiet threshold.");
                Console.WriteLine($"WorkerFlow worker retired after {quiet.Elapsed.TotalMilliseconds:F0} ms; host PID={host.Id}");
                await Task.Delay(600);

                // The host still owns F23. Seed F24 in the isolated file for the new worker's Settings UI.
                // Saving it must move the live OS registration to F24 as well as publish the edited model.
                store.Save(config with { Hotkey = "Ctrl+Shift+F24" });
                var cold = Stopwatch.StartNew();
                Command(shell, TrayCommand.Summon);
                nint newPopup = await WindowReady(() => FindChildWindow(host.Id, PopupTitle), "cold worker popup");
                Console.WriteLine($"WorkerFlow post-retirement command-to-uncloaked HWND={cold.Elapsed.TotalMilliseconds:F2} ms");
                second = WindowOwner(newPopup);
                Require(first.Id != second.Id, "Expected a new worker process.");
                Command(shell, TrayCommand.Settings);
                settings = await WindowReady(() => FindVisible(second.Id, SettingsTitle), "new worker settings");
                Require(!IsFree(F23) && IsFree(F24), "Host bindings changed before Save.");
                Console.WriteLine($"WorkerFlow saving through Settings UIA, worker PID={second.Id}");
                await Task.Run(() => SaveFromSettings(settings)).WaitAsync(TimeSpan.FromSeconds(10));
                await Until(() => !IsWindowVisible(settings), "settings save");
                Require(store.Load() is { Hotkey: "Ctrl+Shift+F24", Model: "worker-flow-model" },
                    "Settings data did not persist.");
                Require(IsFree(F23) && !IsFree(F24), "Settings save did not change the host registration.");
                Console.WriteLine("WorkerFlow saved model and verified new OS shortcut ownership");

                Command(shell, TrayCommand.Settings);
                await WindowReady(() => FindVisible(second.Id, SettingsTitle), "visible worker before host exit");
                Command(shell, TrayCommand.Exit);
                await Exited(host, "graceful host exit");
                await Exited(second, "worker after graceful host exit");
                Require(IsFree(F24), "Host exit did not release the rebound shortcut.");
                Console.WriteLine("WorkerFlow graceful host and worker exit verified");
            }
            finally
            {
                EndOwned(host);
                if (first != null) { EndOwned(first); first.Dispose(); }
                if (second != null) { EndOwned(second); second.Dispose(); }
            }

            using var crashHost = StartHost();
            Process? orphanCheck = null;
            try
            {
                nint shell = await WindowReady(() => FindShell(crashHost.Id), "watchdog host");
                CheckHostReady(shell, F24);
                Command(shell, TrayCommand.Settings);
                nint settings = await WindowReady(() => FindChildWindow(crashHost.Id, SettingsTitle), "watchdog worker");
                orphanCheck = WindowOwner(settings);
                crashHost.Kill(entireProcessTree: false);
                await Exited(crashHost, "terminated watchdog host");
                await Exited(orphanCheck, "worker following abrupt parent death");
                Console.WriteLine("WorkerFlow abrupt host death and worker exit verified");
            }
            finally
            {
                EndOwned(crashHost);
                if (orphanCheck != null) { EndOwned(orphanCheck); orphanCheck.Dispose(); }
            }
        }

        private static async Task MeasureWarmOpenings(nint shell, nint popup)
        {
            const int count = 12;
            var sent = new double[count];
            var shown = new double[count];
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    if (i == 1)
                    {
                        // Route the registered shortcut while the editor itself has focus.
                        // Its close path does not read a selection or send a keyboard event.
                        await Until(() => GetForegroundWindow() == popup, "popup focus before hotkey dismissal");
                        if (SendMessageTimeoutW(shell, 0x0312, 1, (F23 << 16) | (int)CtrlShift, 2, 4000, out _) == 0)
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "Host rejected WM_HOTKEY.");
                    }
                    else Command(shell, TrayCommand.Summon);
                    await Until(() => !IsWindowVisible(popup), "warm popup dismissal");
                }

                long start = Stopwatch.GetTimestamp();
                sent[i] = Command(shell, TrayCommand.Summon);
                // An async tick can add a whole scheduler quantum to a one-frame observation.
                // Sample the existing HWND directly while the separate UI process renders.
                while (!IsShown(popup))
                {
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    if (elapsed.TotalSeconds > 5) throw new TimeoutException("same-worker warm popup");
                    if (elapsed.TotalMilliseconds > 250) Thread.Sleep(1);
                    else Thread.SpinWait(256);
                }
                shown[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                await Task.Delay(40);
            }
            Print("host dispatch including pipe flush", sent);
            Print("command to uncloaked HWND", shown);
            static void Print(string label, double[] values)
            {
                var sorted = values.Order().ToArray();
                double median = (sorted[5] + sorted[6]) / 2;
                double p95 = sorted[(int)Math.Ceiling(0.95 * sorted.Length) - 1];
                Console.WriteLine($"WorkerFlow warm {label} ms: {string.Join(", ", values.Select(v => v.ToString("F3")))}; " +
                    $"n={values.Length}, p50={median:F3}, p95={p95:F3}");
            }
        }

        private static void SaveFromSettings(nint window)
        {
            var root = AutomationElement.FromHandle(window);
            AutomationElement Control(string id) => root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, id))
                ?? throw new InvalidOperationException($"Missing settings control {id}.");
            var key = (ValuePattern)Control("Recorder").GetCurrentPattern(ValuePattern.Pattern);
            Require(key.Current.Value == "Ctrl+Shift+F24", "Worker did not load the seeded shortcut.");
            ((ValuePattern)Control("ModelField").GetCurrentPattern(ValuePattern.Pattern)).SetValue("worker-flow-model");
            ((InvokePattern)Control("SaveButton").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }

        private static void CheckHostReady(nint shell, int virtualKey)
        {
            // Creation of the hidden HWND precedes registration. Wait for its message pump
            // without competing for the same shortcut during the host's RegisterHotKey call.
            if (SendMessageTimeoutW(shell, 0 /* WM_NULL */, 0, 0, 2, 5000, out _) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Host message pump did not become ready.");
            Require(!IsFree(virtualKey), "The ready host did not register the fixture shortcut.");
        }

        private static bool IsFree(int virtualKey)
        {
            const int probeId = 0x45ad;
            if (!RegisterHotKey(0, probeId, CtrlShift, (uint)virtualKey))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 1409) return false;
                throw new Win32Exception(error);
            }
            if (!UnregisterHotKey(0, probeId)) throw new Win32Exception();
            return true;
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static async Task Until(Func<bool> ready, string phase)
        {
            var elapsed = Stopwatch.StartNew();
            while (!ready())
            {
                if (elapsed.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(phase);
                await Task.Delay(1);
            }
        }

        private static async Task<nint> WindowReady(Func<nint> find, string phase)
        {
            nint window = 0;
            await Until(() => (window = find()) != 0, phase);
            return window;
        }

        private static Task Exited(Process process, string phase) => Until(() => process.HasExited, phase);
        private static void EndOwned(Process process)
        {
            if (process.HasExited) return;
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            process.WaitForExit(5000);
        }

        private static double Command(nint shell, TrayCommand command)
        {
            var stamp = Stopwatch.GetTimestamp();
            if (SendMessageTimeoutW(shell, 0x0111, (nint)command, 0, 2, 4000, out _) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Host did not accept {command}.");
            return Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
        }

        private static void CloseWindow(nint window)
        {
            if (!PostMessageW(window, 0x0010, 0, 0)) throw new Win32Exception();
        }

        private static Process WindowOwner(nint window)
        {
            GetWindowThreadProcessId(window, out int pid);
            return Process.GetProcessById(pid);
        }

        private static nint FindShell(int pid)
        {
            nint found = 0;
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out int owner);
                if (owner != pid) return true;
                var name = new StringBuilder(128);
                GetClassNameW(window, name, name.Capacity);
                if (!name.ToString().StartsWith("QuickTranslate.Shell.", StringComparison.Ordinal)) return true;
                found = window;
                return false;
            }, 0);
            return found;
        }

        private static bool IsShown(nint hwnd) => IsWindowVisible(hwnd) &&
            DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked == 0;

        private static nint FindVisible(int pid, string title) => FindWindowByTitle(title, owner => owner == pid);

        private static nint FindChildWindow(int parent, string title) => FindWindowByTitle(title, owner =>
        {
            try
            {
                using var child = Process.GetProcessById(owner);
                return NtQueryInformationProcess(child.Handle, 0, out var info, Marshal.SizeOf<ProcessInfo>(), out _) == 0
                    && info.Parent == parent;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (Win32Exception) { return false; }
        });

        private static nint FindWindowByTitle(string title, Func<int, bool> match)
        {
            nint window = 0;
            while ((window = FindWindowExW(0, window, null, title)) != 0)
            {
                GetWindowThreadProcessId(window, out int owner);
                if (IsShown(window) && match(owner)) return window;
            }
            return 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo { public nint Reserved1, Peb, Reserved2, Reserved3, Pid, Parent; }
        private delegate bool EnumProc(nint window, nint param);
        [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint process, int kind, out ProcessInfo info, int size, out int used);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, nint param);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(nint window, StringBuilder name, int count);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint FindWindowExW(nint parent, nint after, string? className, string title);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)] private static extern nint SendMessageTimeoutW(nint window, uint msg, nint w, nint l, uint flags, uint timeout, out nint result);
        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool PostMessageW(nint window, uint msg, nint w, nint l);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(nint window, int id);
    }
}
