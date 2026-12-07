using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static async Task CheckSettings(AppConfig config, string dir)
    {
        Check(HotkeyParser.TryParse(config.Hotkey, out var selected));
        var shortcuts = new AvailableShortcut(selected);
        var saves = new List<(AppConfig Config, bool? StartupChange)>();
        SettingsWindow Open(bool? startup, string effort) =>
            ShowOffscreenSettings(config with { ReasoningEffort = effort }, shortcuts, startup, (updated, change) =>
            {
                saves.Add((updated, change));
                return null;
            });

        var settings = Open(null, "high");
        try
        {
            settings.Width = settings.MinWidth;
            settings.Height = settings.MinHeight;
            settings.Prompt.Text = string.Join("\n", Enumerable.Repeat("prompt line", 30));
            settings.UpdateLayout();
            var reasoning = settings.ReasoningField;
            Equal("high", reasoning.SelectedValue);
            Check(reasoning.Items.Cast<ComboBoxItem>().Select(item => ((string)item.Content, (string)item.Tag)).SequenceEqual(
                [("关闭（最快，默认）", "none"), ("低", "low"), ("高", "high"), ("最高", "max"), ("跟随服务端默认", "")]));
            reasoning.SelectedIndex = 0;
            settings.UpdateLayout();
            CheckCaptionFits(reasoning, "关闭（最快，默认）");
            var theme = settings.ThemeField;
            Equal("system", theme.SelectedValue);
            Check(theme.Items.Cast<ComboBoxItem>().Select(item => ((string)item.Content, (string)item.Tag)).SequenceEqual(
                [("跟随系统（默认）", "system"), ("浅色", "light"), ("深色", "dark")]));
            CheckCaptionFits(theme, "跟随系统（默认）");
            var dropdown = (IExpandCollapseProvider)new ComboBoxAutomationPeer(reasoning).GetPattern(PatternInterface.ExpandCollapse)!;
            dropdown.Expand();
            settings.UpdateLayout();
            Check(reasoning.Items.Cast<ComboBoxItem>().All(item => item.IsVisible && item.ActualHeight > 0));
            reasoning.SelectedIndex = 4;
            dropdown.Collapse();
            Equal("", reasoning.SelectedValue);
            CheckOverlay(ContentHost(settings.Prompt));
            CheckOverlay(settings.SettingsScroll);
            settings.Prompt.TextWrapping = TextWrapping.NoWrap;
            settings.Prompt.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            settings.Prompt.AppendText(new string('w', 2000));
            settings.UpdateLayout();
            CheckOverlay(ContentHost(settings.Prompt), Orientation.Horizontal);
            Check(!settings.AutoStart.IsEnabled && settings.SaveButton.IsEnabled);
            theme.SelectedValue = "dark";
            CheckSettingsColors(settings, false);
            theme.SelectedValue = "light";
            CheckSettingsColors(settings, true);

            settings.PathField.Text = Path.Combine(dir, "missing.env");
            settings.PathField.Text = config.EnvFilePath;
            await Until(() => settings.KeyStatus.Text == "已检测到 DEEPSEEK_API_KEY");
            settings.PathField.Text = Path.Combine(dir, "missing.env");
            await Until(() => settings.KeyStatus.Text == "未找到 DEEPSEEK_API_KEY");

            void KeyDown(Key key) => settings.Recorder.RaiseEvent(new KeyEventArgs(
                Keyboard.PrimaryDevice, PresentationSource.FromVisual(settings), 0, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            KeyDown(Key.Pause);
            Check(settings.ErrorText.Text.Length > 0);
            KeyDown(Key.Escape);
            Equal(selected.ToString(), settings.Recorder.Text);
            Equal("", settings.ErrorText.Text);
            KeyDown(Key.Pause);
            settings.Recorder.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0,
                settings.Recorder, settings.SaveButton) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            Equal(selected.ToString(), settings.Recorder.Text);
            Equal("", settings.ErrorText.Text);
            settings.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var saved = saves.Single();
            Equal(null, saved.StartupChange);
            Equal("", saved.Config.ReasoningEffort);
            Equal("light", saved.Config.Theme);
            Check(ThemeManager.IsLight);
        }
        finally { if (settings.IsVisible) settings.Close(); }

        foreach (var (initial, expected, change) in new[] { ("", "", false), ("unknown", "none", true) })
        {
            settings = Open(true, initial);
            try
            {
                Equal(expected, settings.ReasoningField.SelectedValue);
                settings.ReasoningField.SelectedIndex = 3;
                if (change) settings.AutoStart.IsChecked = false;
                settings.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Equal(change ? false : (bool?)null, saves.Last().StartupChange);
                Equal("max", saves.Last().Config.ReasoningEffort);
            }
            finally { if (settings.IsVisible) settings.Close(); }
        }

        CheckThemeSaveAndCancel(config, dir, shortcuts);
        await CheckCredentialSettings(Path.GetFileName(config.EnvFilePath), dir, shortcuts);
    }

    private static void CheckCaptionFits(ComboBox combo, string text)
    {
        var caption = Descendants<TextBlock>(combo).Single(item => item.Text == text);
        var full = new TextBlock { Text = text, FontFamily = caption.FontFamily, FontSize = caption.FontSize };
        full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Check(caption.ActualWidth >= full.DesiredSize.Width);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    private static void CheckSettingsColors(SettingsWindow settings, bool light)
    {
        settings.UpdateLayout();
        CheckBrush(settings.Background, light ? "#F5F7FB" : "#18191D");
        if (DwmGetWindowAttribute(new WindowInteropHelper(settings).Handle, 35, out int caption, sizeof(int)) == 0)
            Equal(light ? 0x00FBF7F5 : 0x001D1918, caption);
        var password = settings.ApiKeyPasswordBox;
        CheckBrush(password.SelectionBrush, light ? "#293B82F6" : "#477CB3FF");
        Equal(1.0, password.SelectionOpacity);
        Equal(1.0, settings.PathField.SelectionOpacity);
        CheckBrush(password.CaretBrush, light ? "#3B82F6" : "#7CB3FF");
        Check(ReferenceEquals(password.CaretBrush, settings.PathField.CaretBrush));
        Check(ReferenceEquals(password.SelectionBrush, settings.PathField.SelectionBrush));
        var button = settings.SaveButton;
        var frame = (Border)button.Template.FindName("Frame", button);
        CheckBrush(((TextBlock)button.Content).Foreground, light ? "#FFFFFF" : "#121826");
        CheckBrush(frame.Background, light ? "#2563EB" : "#7CB3FF");
        // Drive the actual offscreen WPF triggers without moving the user's mouse.
        static DependencyPropertyKey StateKey(Type owner, string name) => (DependencyPropertyKey)
            owner.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var hover = StateKey(typeof(UIElement), "IsMouseOverPropertyKey");
        var pressed = StateKey(typeof(ButtonBase), "IsPressedPropertyKey");
        try
        {
            button.SetValue(hover, true);
            CheckBrush(frame.Background, light ? "#1D4ED8" : "#93C1FF");
            CheckBrush(frame.BorderBrush, light ? "#1E40AF" : "#81B4FC");
            button.SetValue(pressed, true);
            CheckBrush(frame.Background, light ? "#1E40AF" : "#65A1F5");
        }
        finally { button.ClearValue(pressed); button.ClearValue(hover); }
    }

    private static void CheckThemeSaveAndCancel(AppConfig config, string dir, IHotkeyAvailability shortcuts)
    {
        var store = new ConfigService(Path.Combine(dir, "theme-settings.json"));
        store.Save(config with { Theme = "dark" });
        ThemeManager.ApplyTheme(Application.Current.Resources, false);
        var previews = new List<string>();
        SettingsWindow Open() => ShowOffscreenSettings(store.Load(), shortcuts, null,
            (updated, _) => { store.Save(updated); return null; },
            mode =>
            {
                previews.Add(mode);
                ThemeManager.ApplyTheme(Application.Current.Resources, ThemeManager.ResolveIsLight(mode));
            });
        foreach (bool useCancelButton in new[] { true, false })
        {
            previews.Clear();
            var settings = Open();
            try
            {
                Equal(0, previews.Count);
                CheckBrush(settings.Background, "#18191D");
                settings.ThemeField.SelectedValue = "light";
                Equal("light", previews.Single());
                CheckBrush(settings.Background, "#F5F7FB");
                Equal("dark", store.Load().Theme);
                if (useCancelButton)
                    Descendants<Button>(settings).Single(button => button.IsCancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else settings.Close();
                Check(!settings.IsVisible && !ThemeManager.IsLight);
                Check(previews.SequenceEqual(["light", "dark"]));
                Equal("dark", store.Load().Theme);
            }
            finally { if (settings.IsVisible) settings.Close(); }
        }
        previews.Clear();
        var saved = Open();
        try
        {
            saved.ThemeField.SelectedValue = "light";
            saved.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!saved.IsVisible && ThemeManager.IsLight);
            Equal("light", previews.Single());
            Equal("light", store.Load().Theme);
        }
        finally { if (saved.IsVisible) saved.Close(); }
    }

    private static SettingsWindow ShowOffscreenSettings(AppConfig config, IHotkeyAvailability shortcuts, bool? startup,
        Func<AppConfig, bool?, string?> save, Action<string>? previewTheme = null, string? configDirectory = null)
    {
        var window = new SettingsWindow(config, shortcuts, startup, save, previewTheme, configDirectory)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
            ShowActivated = false, ShowInTaskbar = false
        };
        window.Show();
        return window;
    }

    private static async Task CheckCredentialSettings(string envPath, string dir, IHotkeyAvailability shortcuts)
    {
        var store = new ConfigService(Path.Combine(dir, "credential-settings.json"));
        File.WriteAllText(store.FilePath, new JsonObject { ["envFilePath"] = envPath, ["extraSetting"] = 42 }.ToJsonString());
        SettingsWindow Open() => ShowOffscreenSettings(store.Load(), shortcuts, null, (updated, _) =>
        {
            store.Save(updated);
            return null;
        }, configDirectory: store.DirectoryPath);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AppConfig SaveAndReload(SettingsWindow window)
        {
            Click(window.SaveButton);
            Check(!window.IsVisible);
            return store.Load();
        }
        void CheckSavedKey(AppConfig saved, string key)
        {
            Equal("direct", saved.ApiKeySource);
            Check(saved.ApiKeyProtected != key && !File.ReadAllText(store.FilePath).Contains(key, StringComparison.Ordinal));
            Check(SecretProtector.TryUnprotect(saved.ApiKeyProtected, out string? plaintext));
            Equal(key, plaintext);
        }

        const string configured = "已配置 API Key（本地加密保存）";
        const string empty = "未填写 API Key";
        const string damaged = "已保存的 API Key 无法在当前设备解密，请重新输入";
        const string key = "fixture-settings-visible-edit";
        var settings = Open();
        try
        {
            Equal("env", settings.KeySourceField.SelectedValue);
            Check(settings.EnvPathPanel.IsVisible && !settings.DirectKeyPanel.IsVisible);
            Equal(envPath, settings.PathField.Text);
            await Until(() => settings.KeyStatus.Text == "已检测到 DEEPSEEK_API_KEY");
            using var http = new HttpClient(new Handler((request, _) =>
            {
                Equal("fixture-one", request.Headers.Authorization?.Parameter);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Hello + Done) });
            }));
            var client = new DeepSeekClient(http, store.DirectoryPath);
            Equal("Hello", await Gather(client.TranslateAsync(store.Load(), "你好", default)));

            settings.PathField.Text = "  " + envPath + "  ";
            Equal("检测中…", settings.KeyStatus.Text);
            settings.KeySourceField.SelectedValue = "direct";
            Check(settings.DirectKeyPanel.IsVisible && !settings.EnvPathPanel.IsVisible);
            Check(settings.ApiKeyPasswordBox.IsVisible && !settings.ApiKeyVisibleBox.IsVisible);
            Equal("显示", settings.RevealKeyButton.Content);
            Equal(empty, settings.KeyStatus.Text);
            await Task.Delay(300); // Let the pending file check pass its debounce deadline.
            Equal(empty, settings.KeyStatus.Text);
            settings.UpdateLayout();
            var password = settings.ApiKeyPasswordBox;
            Check(password.Template.FindName("PART_ContentHost", password) is ScrollViewer);
            Check(password.SelectionBrush.IsFrozen && ReferenceEquals(password.CaretBrush, settings.PathField.CaretBrush));
            Equal(settings.PathField.Padding, password.Padding);

            password.Password = "fixture-masked-edit";
            Equal(configured, settings.KeyStatus.Text);
            Click(settings.RevealKeyButton);
            Check(!password.IsVisible && settings.ApiKeyVisibleBox.IsVisible);
            Equal("隐藏", settings.RevealKeyButton.Content);
            Equal("fixture-masked-edit", settings.ApiKeyVisibleBox.Text);
            settings.ApiKeyVisibleBox.Clear();
            Equal(empty, settings.KeyStatus.Text);
            settings.ApiKeyVisibleBox.Text = key;
            Equal(configured, settings.KeyStatus.Text);
            Click(settings.RevealKeyButton);
            Equal("显示", settings.RevealKeyButton.Content);
            Check(password.IsVisible && !settings.ApiKeyVisibleBox.IsVisible);
            Equal(key, password.Password);
            Click(settings.RevealKeyButton);
            Equal(key, settings.ApiKeyVisibleBox.Text);
            settings.ApiKeyVisibleBox.Text = "  " + key + "  ";
            var saved = SaveAndReload(settings);
            CheckSavedKey(saved, key);
            Equal(envPath, saved.EnvFilePath);
            Equal(42, (int?)JsonNode.Parse(File.ReadAllText(store.FilePath))!["extraSetting"]);

            settings = Open();
            Equal("direct", settings.KeySourceField.SelectedValue);
            Check(settings.ApiKeyPasswordBox.IsVisible && !settings.ApiKeyVisibleBox.IsVisible);
            Equal(key, settings.ApiKeyPasswordBox.Password);
            Equal(configured, settings.KeyStatus.Text);
            CheckSavedKey(SaveAndReload(settings), key);

            settings = Open();
            Click(settings.RevealKeyButton);
            settings.KeySourceField.SelectedValue = "env";
            Check(settings.EnvPathPanel.IsVisible && !settings.DirectKeyPanel.IsVisible);
            await Until(() => settings.KeyStatus.Text == "已检测到 DEEPSEEK_API_KEY");
            var fileMode = SaveAndReload(settings);
            Equal("env", fileMode.ApiKeySource);
            Equal("", fileMode.ApiKeyProtected);
            Equal(envPath, fileMode.EnvFilePath);

            var unreadable = saved with { ApiKeyProtected = "AQIDBA==" };
            store.Save(unreadable);
            settings = Open();
            Equal(damaged, settings.KeyStatus.Text);
            Equal("", settings.ApiKeyPasswordBox.Password);
            Click(settings.RevealKeyButton);
            Click(settings.RevealKeyButton);
            Equal(damaged, settings.KeyStatus.Text);
            settings.ApiKeyPasswordBox.Password = "fixture-replacement";
            Equal(configured, settings.KeyStatus.Text);
            CheckSavedKey(SaveAndReload(settings), "fixture-replacement");

            store.Save(unreadable);
            settings = Open();
            settings.ModelField.Text = "updated-model";
            var cleared = SaveAndReload(settings);
            Equal("direct", cleared.ApiKeySource);
            Equal("", cleared.ApiKeyProtected);
            Equal("updated-model", cleared.Model);
            settings = Open();
            Equal(empty, settings.KeyStatus.Text);
        }
        finally { if (settings.IsVisible) settings.Close(); }
    }

    private sealed class AvailableShortcut(Hotkey key) : IHotkeyAvailability
    {
        public Hotkey? Current => key;
        public bool Available(Hotkey candidate) => candidate == key;
    }
}
