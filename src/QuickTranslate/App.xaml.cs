using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate;

public partial class App : Application
{
    private ConfigService? _store;
    private readonly DesktopInterop _interop = new();
    private HttpClient? _http;
    private AppConfig _config = new();
    private (string Message, bool CanRepair)? _configProblem;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private bool _rendererConfigured;
    private GlobalHotkey? _hotkey;
    private NativeShellWindow? _shell;
    private TrayHost? _tray;
    private IdleMemoryReclaimer? _idle;
    private WorkerBridge? _worker;
    private DispatcherTimer? _retirement;
    private PopupWindow? _popup;
    private SettingsWindow? _settings;
    private string? _themePreviewOverride;
    private CancellationTokenSource? _summonCts;
    private long _summonGeneration;

    public App() { }
    internal App(ConfigService store) => _store = store;

    internal static int RunWorker(int parentPid, string pipeName)
    {
        var app = new App();
        app.InitializeComponent();
        app._worker = new WorkerBridge(parentPid, pipeName,
            action => app.Dispatcher.BeginInvoke(DispatcherPriority.Normal, action), app.HandleWorkerCommand, app.Shutdown);
        return app.Run();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (_worker == null)
        {
            _mutex = new Mutex(true, Program.MutexName, out _ownsMutex);
            if (!_ownsMutex) { Shutdown(); return; }
        }
        string? warning = LoadConfig();

        _idle = new IdleMemoryReclaimer(Dispatcher, CheckIdle);
        DesktopInterop.UiaWorkerReleased += OnUiaWorkerReleased;
        // Keep receiving system theme changes while either role displays WPF windows.
        _shell = new NativeShellWindow();
        _shell.MessageReceived += OnShellMessage;
        if (_worker != null)
        {
            int seconds = int.TryParse(Environment.GetEnvironmentVariable("QUICKTRANSLATE_WORKER_IDLE_SECONDS"),
                out int value) && value > 0 && value <= int.MaxValue / 1000 ? value : 120;
            _retirement = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher)
                { Interval = TimeSpan.FromSeconds(seconds) };
            _retirement.Tick += OnRetirement;
            _idle.WindowUseEnded();
            return;
        }
        _hotkey = new GlobalHotkey(_shell);
        _hotkey.Pressed += () =>
        {
            _idle.Interrupt();
            var foreground = DesktopInterop.GetForegroundWindow();
            if (_settings?.CaptureRegisteredHotkey() != true)
                _ = HandleHotkeyAsync(foreground, DesktopInterop.Cursor(), _popup, _interop);
        };
        HotkeyParser.TryParse(_config.Hotkey, out var key);
        if (!_hotkey.TryBind(key)) warning ??= "全局快捷键已被占用，请从托盘打开设置并重新录制。";
        _tray = new TrayHost(_shell, SummonLabel, OnTrayCommand);
        _tray.MenuTrackingChanged += _idle.Recheck;
        if (warning != null) Notify(warning);
    }

    private string SummonLabel() => _hotkey?.Current is Hotkey key
        ? $"呼出翻译 ({key})" : "呼出翻译 (快捷键未注册)";

    private void HandleWorkerCommand(WorkerCommand command)
    {
        _retirement?.Stop();
        using var activity = _idle?.BeginOperation();
        switch (command.Action)
        {
            case WorkerAction.Summon:
                if (_settings?.CaptureRegisteredHotkey() != true)
                    _ = HandleHotkeyAsync(command.Foreground, new(command.X, command.Y), _popup, _interop);
                break;
            case WorkerAction.Toggle:
                CancelPendingSummon();
                var popup = EnsurePopup();
                if (popup.IsOpen) popup.Dismiss(true);
                else popup.Open(command.Foreground, new(command.X, command.Y));
                break;
            case WorkerAction.OpenSettings: OpenSettings(); break;
            case WorkerAction.Exit: Shutdown(); return;
        }
        _idle?.WindowUseEnded();
    }

    private void OnTrayCommand(TrayCommand command, nint foreground)
    {
        switch (command)
        {
            case TrayCommand.Summon: TogglePopup(foreground); break;
            case TrayCommand.Settings: OpenSettings(); break;
            case TrayCommand.OpenConfig: OpenConfigFile(); break;
            case TrayCommand.Startup: ToggleStartup(); break;
            case TrayCommand.Exit: Shutdown(); break;
        }
    }

    private void OpenConfigFile()
    {
        if (_store == null) { Notify(_configProblem?.Message ?? "无法确定配置文件位置。"); return; }
        string path = File.Exists(_store.FilePath) ? _store.FilePath : _store.PathToOpen;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (IsAccessError(ex) || ex is System.ComponentModel.Win32Exception)
        { Notify($"无法打开配置文件「{_store.DescribePath(path)}」，请检查文件关联和访问权限。"); }
    }

    private void ToggleStartup()
    {
        try { if (StartupEntry.Enabled is bool enabled) StartupEntry.Set(!enabled); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        { Notify("无法更新开机自启设置，请检查注册表权限。"); }
    }

    private bool IsQuiet() => _popup?.IsVisible != true && _settings == null && _summonCts == null
        && _tray?.IsMenuTracking != true && !DesktopInterop.IsUiaBusy;

    private bool CheckIdle()
    {
        // The reclaimer checks this predicate only after all tracked operations (including paste) finish.
        bool quiet = IsQuiet();
        if (!quiet) _retirement?.Stop();
        else if (_retirement is { IsEnabled: false }) _retirement.Start();
        return quiet;
    }

    private void OnRetirement(object? sender, EventArgs e)
    {
        _retirement!.Stop();
        if (IsQuiet() && _worker!.TryRetire()) Shutdown();
        else _idle?.WindowUseEnded();
    }

    private void OnUiaWorkerReleased() => Dispatcher.BeginInvoke(DispatcherPriority.Background,
        new Action(() => _idle?.Recheck()));

    internal void PrepareWindowResources()
    {
        if (!_rendererConfigured)
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("QUICKTRANSLATE_RENDER_MODE"),
                "Default", StringComparison.OrdinalIgnoreCase))
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            _rendererConfigured = true;
        }
        ApplyResolvedTheme(_themePreviewOverride ?? _config.Theme);
    }

    private void ApplyResolvedTheme(string themeMode)
    {
        bool isLight = ThemeManager.ResolveIsLight(themeMode);
        bool changed = isLight != ThemeManager.IsLight;
        ThemeManager.EnsureThemeResources(Resources, isLight);
        if (!changed) return;
        _popup?.ApplyTheme(isLight);
        _settings?.ApplyTheme(isLight);
    }

    private void OnShellMessage(uint message, nint wParam, nint lParam)
    {
        if (_themePreviewOverride != null || _config.Theme != AppConfig.SystemTheme ||
            !ThemeManager.IsImmersiveColorSetChange(message, lParam) || Resources.MergedDictionaries.Count == 0) return;
        // The native shell window delivers messages on the owning application dispatcher.
        ApplyResolvedTheme(_config.Theme);
    }

    private PopupWindow EnsurePopup()
    {
        PrepareWindowResources();
        if (_popup == null)
        {
            _popup = new PopupWindow(new DeepSeekClient(_http ??= CreateTranslationHttpClient(), _store?.DirectoryPath),
                GetTranslationConfig, Notify, _interop, idle: _idle);
            _popup.Closed += (_, _) => _popup = null;
        }
        return _popup;
    }

    private void CancelPendingSummon()
    {
        ++_summonGeneration;
        var pending = _summonCts;
        _summonCts = null;
        pending?.Cancel();
    }

    internal async Task HandleHotkeyAsync(nint foreground, System.Drawing.Point anchor, PopupWindow? popup, ISelectionCapture capture)
    {
        using var activity = _idle?.BeginOperation();
        popup?.CancelPendingCopy();
        bool wasCapturing = _summonCts != null;
        CancelPendingSummon();
        long generation = _summonGeneration;
        if (wasCapturing) return;
        if (popup?.IsExiting == true)
        {
            popup.Open(foreground, anchor, expectedForeground: foreground);
            return;
        }
        if (popup?.IsOpen == true) { popup.Dismiss(true); return; }
        using var cts = new CancellationTokenSource();
        _summonCts = cts;
        string? selected;
        try
        {
            selected = await capture.TryCaptureSelectionAsync(foreground, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (_summonCts == cts) _summonCts = null;
        }
        if (generation != _summonGeneration || DesktopInterop.GetForegroundWindow() != foreground) return;
        var window = EnsurePopup();
        if (generation == _summonGeneration && DesktopInterop.GetForegroundWindow() == foreground)
            window.Open(foreground, anchor, selected, expectedForeground: foreground);
    }

    private void TogglePopup(nint foreground)
    {
        using var activity = _idle?.BeginOperation();
        CancelPendingSummon();
        EnsurePopup().Toggle(foreground);
    }

    internal static HttpClient CreateTranslationHttpClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false });

    internal string? LoadConfig()
    {
        try
        {
            _store ??= new ConfigService(ConfigPathResolver.Resolve());
            _config = _store.Load();
            _configProblem = null;
        }
        catch (ConfigUpgradeRequiredException ex) { _configProblem = (ex.Message, false); }
        catch (InvalidDataException ex) when (_store == null) { _configProblem = (ex.Message, false); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            _configProblem = (_store!.PathToOpen == _store.FilePath ?
                $"配置文件「{_store.DescribePath(_store.FilePath)}」无效，请从托盘打开检查或在设置中保存修复。" :
                $"旧配置文件「{_store.PathToOpen}」无效。请从托盘打开文件检查，或在设置中保存新配置。", true);
        }
        catch (Exception ex) when (IsAccessError(ex))
        {
            _configProblem = (_store == null ? ex.Message :
                $"无法读取或创建配置文件「{_store.DescribePath(_store.PathToOpen)}」，请检查目录权限和文件占用。", false);
        }
        return _configProblem?.Message;
    }

    private static bool IsAccessError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException;

    internal AppConfig GetTranslationConfig() =>
        _configProblem is { } problem ? throw new InvalidDataException(problem.Message) : _config;

    internal void SaveConfig(AppConfig config)
    {
        if (_configProblem is { CanRepair: false } problem) throw new InvalidDataException(problem.Message);
        try { _store!.Save(config); }
        catch (ConfigUpgradeRequiredException ex)
        {
            _configProblem = (ex.Message, false);
            throw;
        }
        catch (Exception ex) when (IsAccessError(ex))
        { throw new InvalidDataException($"无法保存配置文件「{_store!.DescribePath(_store.FilePath)}」，请检查目录写入权限和文件占用。", ex); }
        _config = config;
        _configProblem = null;
    }

    private void OpenSettings()
    {
        if (_configProblem is { CanRepair: false } problem) { Notify(problem.Message); return; }
        using var activity = _idle?.BeginOperation();
        CancelPendingSummon();
        _popup?.Dismiss(false, immediate: true);
        PrepareWindowResources();
        if (_settings == null)
        {
            _settings = new SettingsWindow(_config, (IHotkeyAvailability?)_worker ?? _hotkey!, StartupEntry.Enabled, SaveSettings, mode =>
            {
                _themePreviewOverride = mode;
                ApplyResolvedTheme(mode);
            }, _store!.DirectoryPath);
            _settings.Closed += (_, _) =>
            {
                _settings = null;
                _themePreviewOverride = null;
                ApplyResolvedTheme(_config.Theme);
                _idle?.WindowUseEnded();
            };
        }
        if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
        _settings.Show();
        _settings.Activate();
    }

    internal string? SaveSettings(AppConfig config, bool? startupChange)
    {
        if (_configProblem is { CanRepair: false } problem) return problem.Message;
        if (_worker != null)
        {
            string? error = _worker.Save(config, startupChange);
            if (error != null) return error;
            _config = config;
            _configProblem = null;
        }
        else
        {
            string? error = SaveInProcess(config, startupChange);
            if (error != null) return error;
        }
        _themePreviewOverride = null;
        ApplyResolvedTheme(_config.Theme);
        return null;
    }

    private string? SaveInProcess(AppConfig config, bool? startupChange)
    {
        HotkeyParser.TryParse(config.Hotkey, out var key);
        try
        {
            if (!_hotkey!.TryBind(key, () =>
            {
                if (startupChange is bool enabled) StartupEntry.Set(enabled, () => SaveConfig(config));
                else SaveConfig(config);
            })) return "此快捷键已被占用，请选择其他组合。";
        }
        catch (Exception ex) when (ex is InvalidDataException or ConfigUpgradeRequiredException) { return ex.Message; }
        catch (Exception ex) when (IsAccessError(ex))
        { return "无法更新开机自启设置，请检查注册表写入权限。"; }
        return null;
    }

    private void Notify(string text)
    {
        if (_worker != null) _worker.Notify(text);
        else _tray?.Notify(text);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DesktopInterop.UiaWorkerReleased -= OnUiaWorkerReleased;
        _retirement?.Stop();
        _retirement = null;
        _idle?.Dispose();
        CancelPendingSummon();
        _popup?.Dismiss(false, immediate: true);
        _hotkey?.Dispose();
        _tray?.Dispose();
        if (_shell != null)
        {
            _shell.MessageReceived -= OnShellMessage;
            _shell.Dispose();
        }
        _http?.Dispose();
        _worker?.Dispose();
        if (_ownsMutex) _mutex!.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
