using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate;

internal partial class SettingsWindow : Window
{
    private readonly IHotkeyAvailability _global;
    private readonly Func<AppConfig, bool?, string?> _save;
    private readonly Action<string>? _previewTheme;
    private readonly string? _configDirectory;
    private readonly string _initialTheme;
    private bool _initializing = true;
    private bool _saved;
    private readonly bool? _initialStartup;
    private CancellationTokenSource? _badgeRead;
    private bool _unreadableDirectKey;
    private Hotkey _selected;
    private bool _shortcutValid = true;
    private bool _recording;

    public SettingsWindow(AppConfig config, IHotkeyAvailability global, bool? startup,
        Func<AppConfig, bool?, string?> save, Action<string>? previewTheme = null, string? configDirectory = null)
    {
        InitializeComponent();
        _global = global;
        _save = save;
        _previewTheme = previewTheme;
        _configDirectory = configDirectory;
        ThemeField.SelectedValue = config.Theme;
        if (ThemeField.SelectedIndex < 0) ThemeField.SelectedValue = AppConfig.DefaultTheme;
        _initialTheme = (string)ThemeField.SelectedValue;
        HotkeyParser.TryParse(config.Hotkey, out _selected);
        EndRecording();
        Prompt.Text = config.SystemPrompt;
        ModelField.Text = config.Model;
        ReasoningField.SelectedValue = config.ReasoningEffort;
        if (ReasoningField.SelectedIndex < 0) ReasoningField.SelectedValue = AppConfig.DefaultReasoningEffort;
        TempField.Text = config.Temperature.ToString(CultureInfo.InvariantCulture);
        UrlField.Text = config.ApiBaseUrl;
        DelayField.Text = config.PasteDelayMs.ToString(CultureInfo.InvariantCulture);
        PathField.Text = config.EnvFilePath;
        if (config.ApiKeySource == AppConfig.DirectApiKeySource && !string.IsNullOrWhiteSpace(config.ApiKeyProtected))
        {
            if (SecretProtector.TryUnprotect(config.ApiKeyProtected, out string? key)) ApiKeyPasswordBox.Password = key;
            else _unreadableDirectKey = true;
        }
        KeySourceField.SelectedValue = config.ApiKeySource;
        _initialStartup = startup;
        AutoStart.IsChecked = _initialStartup;
        AutoStart.IsEnabled = _initialStartup.HasValue;
        Activated += (_, _) => UpdateBadge();
        _initializing = false;
        if (_previewTheme == null) PreviewTheme(_initialTheme);
    }

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initializing && ThemeField.SelectedValue is string mode) PreviewTheme(mode);
    }

    private void PreviewTheme(string mode)
    {
        if (_previewTheme != null) _previewTheme(mode);
        else if (Application.Current is { } app)
        {
            bool isLight = ThemeManager.ResolveIsLight(mode);
            ThemeManager.ApplyTheme(app.Resources, isLight);
            ApplyTheme(isLight);
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyTheme(ThemeManager.IsLight);
    }

    internal void ApplyTheme(bool isLight)
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        int dark = isLight ? 0 : 1;
        var background = ((SolidColorBrush)FindResource("WindowBackground")).Color;
        int caption = background.R | (background.G << 8) | (background.B << 16); // COLORREF
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));       // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));    // DWMWA_CAPTION_COLOR
    }

    private bool DirectKeySelected => Equals(KeySourceField.SelectedValue, AppConfig.DirectApiKeySource);

    private void OnKeySourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeyStatus == null) return;
        bool direct = DirectKeySelected;
        if (!direct && ApiKeyVisibleBox.Visibility == Visibility.Visible) SetKeyRevealed(false);
        DirectKeyPanel.Visibility = direct ? Visibility.Visible : Visibility.Collapsed;
        EnvPathPanel.Visibility = direct ? Visibility.Collapsed : Visibility.Visible;
        UpdateBadge();
    }

    private string CurrentDirectKey() => ApiKeyVisibleBox.Visibility == Visibility.Visible
        ? ApiKeyVisibleBox.Text : ApiKeyPasswordBox.Password;

    private void ToggleRevealKey(object sender, RoutedEventArgs e) =>
        SetKeyRevealed(ApiKeyVisibleBox.Visibility != Visibility.Visible);

    private void SetKeyRevealed(bool reveal)
    {
        if (reveal) ApiKeyVisibleBox.Text = ApiKeyPasswordBox.Password;
        else ApiKeyPasswordBox.Password = ApiKeyVisibleBox.Text;
        ApiKeyVisibleBox.Visibility = reveal ? Visibility.Visible : Visibility.Collapsed;
        ApiKeyPasswordBox.Visibility = reveal ? Visibility.Collapsed : Visibility.Visible;
        ApiKeyLabel.Target = reveal ? ApiKeyVisibleBox : ApiKeyPasswordBox;
        RevealKeyButton.Content = reveal ? "隐藏" : "显示";
        if (!reveal) ApiKeyVisibleBox.Clear();
    }

    private void OnDirectKeyChanged(object sender, RoutedEventArgs e)
    {
        if (DirectKeySelected) UpdateBadge();
    }

    private async void UpdateBadge()
    {
        _badgeRead?.Cancel();
        if (DirectKeySelected)
        {
            _badgeRead = null;
            if (string.IsNullOrWhiteSpace(CurrentDirectKey()))
                KeyStatus.Text = _unreadableDirectKey ? "已保存的 API Key 无法在当前设备解密，请重新输入" : "未填写 API Key";
            else
            {
                _unreadableDirectKey = false;
                KeyStatus.Text = "已配置 API Key（本地加密保存）";
            }
            return;
        }
        using var read = new CancellationTokenSource();
        _badgeRead = read;
        string path = PathField.Text.Trim();
        KeyStatus.Text = "检测中…";
        try
        {
            await Task.Delay(200, read.Token);
            bool found = await Task.Run(() => EnvFileReader.ReadKey(path, _configDirectory) != null, read.Token).WaitAsync(read.Token);
            if (_badgeRead == read && !read.IsCancellationRequested)
                KeyStatus.Text = found ? "已检测到 DEEPSEEK_API_KEY" : "未找到 DEEPSEEK_API_KEY";
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        finally { if (_badgeRead == read) _badgeRead = null; }
    }

    protected override void OnClosed(EventArgs e)
    {
        _badgeRead?.Cancel();
        if (!_saved) PreviewTheme(_initialTheme);
        base.OnClosed(e);
    }

    private void RefreshKey(object sender, TextChangedEventArgs e)
    {
        if (Equals(KeySourceField.SelectedValue, AppConfig.EnvApiKeySource)) UpdateBadge();
    }
    private void BeginRecord(object sender, KeyboardFocusChangedEventArgs e) => StartRecording();
    private void RecordClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Recorder.Focus();
        StartRecording();
    }
    private void StartRecording()
    {
        _recording = true;
        Recorder.Text = "请按组合键…";
    }

    private void EndRecord(object sender, KeyboardFocusChangedEventArgs e) => EndRecording();

    public bool CaptureRegisteredHotkey()
    {
        if (!_recording || !IsActive || !Recorder.IsKeyboardFocused || _global.Current is not Hotkey active) return false;
        SelectKey(active);
        return true;
    }

    private void RecordKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { EndRecording(); return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or
            Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
        if (!_recording) StartRecording();
        if (HotkeyParser.TryCreate(Keyboard.Modifiers, key, out var shortcut)) SelectKey(shortcut);
        else
        {
            _shortcutValid = false;
            ErrorText.Text = shortcut.IsReserved ? HotkeyParser.ReservedMessage :
                "请按 Ctrl、Alt、Shift 或 Win 加一个字母、数字或功能键。";
        }
    }

    private void EndRecording() => SelectKey(_selected);

    private void SelectKey(Hotkey key)
    {
        _recording = false;
        _shortcutValid = _global.Available(key);
        if (_shortcutValid) _selected = key;
        Recorder.Text = key.ToString();
        ErrorText.Text = _shortcutValid ? "" : "此快捷键已被占用，请重新录制。";
    }

    private void ResetPrompt(object sender, RoutedEventArgs e) => Prompt.Text = AppConfig.DefaultPrompt;
    private void Cancel(object sender, RoutedEventArgs e) => Close();

    private void Save(object sender, RoutedEventArgs e)
    {
        if (!_shortcutValid) { ErrorText.Text = "请重新录制有效且可用的快捷键。"; return; }
        if (!double.TryParse(TempField.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var temp) ||
            !int.TryParse(DelayField.Text, out var delay))
        { ErrorText.Text = "请检查 Temperature 和粘贴延迟的数值。"; return; }
        string source = (string)KeySourceField.SelectedValue;
        string apiKeyProtected = "";
        if (source == AppConfig.DirectApiKeySource)
        {
            try { apiKeyProtected = SecretProtector.Protect(CurrentDirectKey().Trim()); }
            catch (CryptographicException)
            {
                ErrorText.Text = "无法在当前设备加密 API Key，请重试或切换为 .env 文件读取。";
                return;
            }
        }
        var config = new AppConfig
        {
            Hotkey = _selected.ToString(), Model = ModelField.Text.Trim(), SystemPrompt = Prompt.Text,
            Temperature = temp, ApiBaseUrl = UrlField.Text.Trim().TrimEnd('/'), PasteDelayMs = delay,
            EnvFilePath = PathField.Text.Trim(), ReasoningEffort = (string)ReasoningField.SelectedValue,
            ApiKeySource = source, ApiKeyProtected = apiKeyProtected, Theme = (string)ThemeField.SelectedValue
        };
        bool? startupChange = AutoStart.IsEnabled && AutoStart.IsChecked != _initialStartup ? AutoStart.IsChecked : null;
        string? error = config.Validate() ?? _save(config, startupChange);
        if (error != null) ErrorText.Text = error;
        else
        {
            _saved = true;
            Close();
        }
    }
}
