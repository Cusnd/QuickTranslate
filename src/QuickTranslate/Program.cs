using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using System.Threading;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate;

internal static class Program
{
    internal static string MutexName => Environment.GetEnvironmentVariable("QUICKTRANSLATE_MUTEX_NAME")
        is { Length: > 0 } name ? name : @"Local\QuickTranslate_SingleInstance_v1";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--ui-worker", var parent, var pipe] && int.TryParse(parent, out int pid) && pid > 0)
            return RunWorker(pid, pipe);
        if (args is ["--in-process"]) return RunInProcess();
        if (args.Length != 0) return 2;

        using var mutex = new Mutex(true, MutexName, out bool ownsMutex);
        if (!ownsMutex) return 0;
        try { return RunHost(); }
        finally { mutex.ReleaseMutex(); }
    }

    // Keep WPF type resolution outside the JIT-compiled host startup path.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWorker(int pid, string pipe) => App.RunWorker(pid, pipe);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunInProcess()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static int RunHost()
    {
        // The hidden shell window never accepts text. Do not attach an IME to its thread.
        ImmDisableIME(0);
        using var shell = new NativeShellWindow();
        using var hotkey = new GlobalHotkey(shell);
        ConfigService? store = null;
        string? warning = null;
        AppConfig config = new();
        try
        {
            store = new ConfigService(ConfigPathResolver.Resolve());
            config = store.Load();
        }
        catch (ConfigUpgradeRequiredException ex) { warning = ex.Message; }
        catch (InvalidDataException ex) when (store == null) { warning = ex.Message; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        { warning = $"配置文件「{store!.DescribePath(store.PathToOpen)}」无效，请从托盘打开检查或在设置中保存修复。"; }
        catch (Exception ex) when (IsAccessError(ex))
        { warning = store == null ? ex.Message : $"无法读取或创建配置文件「{store.DescribePath(store.PathToOpen)}」，请检查目录权限和文件占用。"; }

        if (!HotkeyParser.TryParse(config.Hotkey, out var key) || !hotkey.TryBind(key))
            warning ??= "全局快捷键已被占用，请从托盘打开设置并重新录制。";

        const uint dispatchWork = 0x8002;
        var callbacks = new ConcurrentQueue<Action>();
        void Post(Action callback)
        {
            callbacks.Enqueue(callback);
            if (!PostMessageW(shell.Handle, dispatchWork, 0, 0)) throw new Win32Exception();
        }

        string? Save(AppConfig next, bool? runOnStartup)
        {
            if (store == null) return warning ?? "无法确定配置文件位置。";
            if (!HotkeyParser.TryParse(next.Hotkey, out var newKey)) return "请选择有效的全局快捷键。";
            try
            {
                void Persist()
                {
                    if (runOnStartup is bool enabled) StartupEntry.Set(enabled, () => store.Save(next));
                    else store.Save(next);
                }
                return hotkey.TryBind(newKey, Persist) ? null : "此快捷键已被占用，请选择其他组合。";
            }
            catch (Exception ex) when (ex is InvalidDataException or ConfigUpgradeRequiredException) { return ex.Message; }
            catch (Exception ex) when (IsAccessError(ex))
            { return $"无法保存设置，请检查「{store.DescribePath(store.FilePath)}」的写入权限和开机自启注册表权限。"; }
        }

        HostBridge? worker = null;
        TrayHost? tray = null;
        void Send(WorkerAction action, nint target)
        {
            var point = DesktopInterop.Cursor();
            worker!.Send(new WorkerCommand(action, target, point.X, point.Y));
        }
        void Command(TrayCommand command, nint foreground)
        {
            switch (command)
            {
                case TrayCommand.Summon: Send(WorkerAction.Toggle, foreground); break;
                case TrayCommand.Settings:
                    Send(WorkerAction.OpenSettings, foreground != 0 ? foreground : DesktopInterop.GetForegroundWindow());
                    break;
                case TrayCommand.Exit: PostQuitMessage(0); break;
                case TrayCommand.OpenConfig:
                    if (store == null) { tray!.Notify(warning ?? "无法确定配置文件位置。"); break; }
                    string path = File.Exists(store.FilePath) ? store.FilePath : store.PathToOpen;
                    try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
                    catch (Exception ex) when (IsAccessError(ex) || ex is Win32Exception)
                    { tray!.Notify($"无法打开配置文件「{store.DescribePath(path)}」，请检查文件关联和访问权限。"); }
                    break;
                case TrayCommand.Startup:
                    try { if (StartupEntry.Enabled is bool enabled) StartupEntry.Set(!enabled); }
                    catch (Exception ex) when (IsAccessError(ex))
                    { tray!.Notify("无法更新开机自启设置，请检查注册表权限。"); }
                    break;
            }
        }

        using var trayLifetime = tray = new TrayHost(shell, () => hotkey.Current is Hotkey bound
            ? $"呼出翻译 ({bound})" : "呼出翻译 (快捷键未注册)", Command);
        using var workerLifetime = worker = new HostBridge(Post, () => hotkey.Current?.ToString(),
            candidate => HotkeyParser.TryParse(candidate, out var shortcut) && hotkey.Available(shortcut),
            Save, tray.Notify);
        hotkey.Pressed += () => Send(WorkerAction.Summon, DesktopInterop.GetForegroundWindow());
        shell.MessageReceived += (message, wParam, lParam) =>
        {
            if (message == dispatchWork)
            {
                while (callbacks.TryDequeue(out var callback)) callback();
            }
            else if (message == 0x0010) PostQuitMessage(0);
            else if (message == 0x0111 && lParam == 0 && (nuint)wParam <= (uint)TrayCommand.Exit)
                Command((TrayCommand)wParam, DesktopInterop.GetForegroundWindow());
        };
        if (warning != null) tray.Notify(warning);

        int status;
        while ((status = GetMessageW(out var message, 0, 0, 0)) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
        return status < 0 ? 1 : 0;
    }

    private static bool IsAccessError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException;

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("imm32.dll")] private static extern bool ImmDisableIME(uint threadId);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetMessageW(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
}
