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
    private const string BrokenConfigMessage = "config.json 无效，请先打开设置修复或保存配置。";
    private readonly ConfigService _store;
    private readonly DesktopInterop _interop = new();
    private HttpClient? _http;
    private AppConfig _config = new();
    private bool _configBroken;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private bool _rendererConfigured;
    private GlobalHotkey? _hotkey;
    private NativeShellWindow? _shell;
    private TrayHost? _tray;
    private IdleMemoryReclaimer? _idle;
    private PopupWindow? _popup;
    private SettingsWindow? _settings;
    private string? _themePreviewOverride;
    private CancellationTokenSource? _summonCts;

    public App() : this(new ConfigService(Path.Combine(AppContext.BaseDirectory, "config.json"))) { }
    internal App(ConfigService store) => _store = store;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _mutex = new Mutex(true, @"Local\QuickTranslate_SingleInstance_v1", out _ownsMutex);
        if (!_ownsMutex) { Shutdown(); return; }
        string? warning = LoadConfig();

        _idle = new IdleMemoryReclaimer(Dispatcher, IsQuiet);
        DesktopInterop.UiaWorkerReleased += OnUiaWorkerReleased;
        _shell = new NativeShellWindow();
        _shell.MessageReceived += OnShellMessage;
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
        try
        {
            if (!_configBroken && !File.Exists(_store.FilePath)) _store.Save(_config);
            Process.Start(new ProcessStartInfo(_store.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { Notify("无法打开 config.json，请检查文件关联和目录权限。"); }
    }

    private void ToggleStartup()
    {
        try { if (StartupEntry.Enabled is bool enabled) StartupEntry.Set(!enabled); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        { Notify("无法更新开机自启设置，请检查注册表权限。"); }
    }

    private bool IsQuiet() => _popup?.IsVisible != true && _settings == null && _summonCts == null
        && _tray?.IsMenuTracking != true && !DesktopInterop.IsUiaBusy;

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
            _popup = new PopupWindow(new DeepSeekClient(_http ??= CreateTranslationHttpClient()),
                GetTranslationConfig, Notify, _interop, idle: _idle);
            _popup.Closed += (_, _) => _popup = null;
        }
        return _popup;
    }

    private void CancelPendingSummon()
    {
        var pending = _summonCts;
        _summonCts = null;
        pending?.Cancel();
    }

    internal async Task HandleHotkeyAsync(nint foreground, System.Drawing.Point anchor, PopupWindow? popup, ISelectionCapture capture)
    {
        using var activity = _idle?.BeginOperation();
        popup?.CancelPendingCopy();
        if (_summonCts != null) { CancelPendingSummon(); return; }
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
        if (cts.IsCancellationRequested) return;
        nint target = DesktopInterop.GetForegroundWindow();
        if (selected != null && target != foreground) return;
        EnsurePopup().Open(target, anchor, selected);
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
        try { _config = _store.Load(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            _configBroken = true;
            return BrokenConfigMessage;
        }
        _configBroken = false;
        return null;
    }

    internal AppConfig GetTranslationConfig() =>
        _configBroken ? throw new InvalidDataException(BrokenConfigMessage) : _config;

    internal void SaveConfig(AppConfig config)
    {
        _store.Save(config);
        _config = config;
        _configBroken = false;
    }

    private void OpenSettings()
    {
        using var activity = _idle?.BeginOperation();
        CancelPendingSummon();
        _popup?.Dismiss(false, immediate: true);
        PrepareWindowResources();
        if (_settings == null)
        {
            _settings = new SettingsWindow(_config, _hotkey!, StartupEntry.Enabled, SaveSettings, mode =>
            {
                _themePreviewOverride = mode;
                ApplyResolvedTheme(mode);
            });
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

    private string? SaveSettings(AppConfig config, bool? startupChange)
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
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
        { return "保存失败，请检查程序目录和注册表写入权限。"; }
        _themePreviewOverride = null;
        ApplyResolvedTheme(_config.Theme);
        return null;
    }

    private void Notify(string text) => _tray?.Notify(text);

    protected override void OnExit(ExitEventArgs e)
    {
        DesktopInterop.UiaWorkerReleased -= OnUiaWorkerReleased;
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
        if (_ownsMutex) _mutex!.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
