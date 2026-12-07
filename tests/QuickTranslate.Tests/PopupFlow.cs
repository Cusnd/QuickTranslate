using System.Net;
using System.Net.Http;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static Task PopupFlow(string dir) => OnStaDispatcher(() => CheckPopupFlow(dir),
        () => new TestApp(new ConfigService(Path.Combine(dir, "config.json"))));

    private sealed class TestApp(ConfigService store) : App(store)
    {
        // Exercise the real configuration gate without installing a tray icon or registering global shortcuts.
        protected override void OnStartup(StartupEventArgs e) { }
    }

    private static Task OnStaDispatcher(Func<Task> run, Func<Application>? createApp = null)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = createApp?.Invoke() ?? new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var checks = app.Dispatcher.InvokeAsync<Task>(async () =>
                {
                    try { await run(); }
                    finally { app.Shutdown(); }
                });
                app.Run();
                checks.Task.Unwrap().GetAwaiter().GetResult();
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task CheckPopupFlow(string dir)
    {
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/QuickTranslate;component/Theme.xaml", UriKind.Relative)
        });
        var config = Fixture(dir);
        string response = Hello + Done;
        int requests = 0;
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            Interlocked.Increment(ref requests);
            await releaseResponse.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        }));
        var clipboard = new FakeClipboard();
        var notifications = new List<string>();
        var app = (TestApp)Application.Current;
        app.PrepareWindowResources();
        var expectedMode = string.Equals(Environment.GetEnvironmentVariable("QUICKTRANSLATE_RENDER_MODE"), "Default",
            StringComparison.OrdinalIgnoreCase) ? System.Windows.Interop.RenderMode.Default : System.Windows.Interop.RenderMode.SoftwareOnly;
        Equal(expectedMode, RenderOptions.ProcessRenderMode);
        var popup = new PopupWindow(new DeepSeekClient(http), app.GetTranslationConfig, notifications.Add, clipboard, () => true)
        {
            Left = -32000, Top = -32000, Topmost = false, ShowActivated = false
        };
        try
        {
            await popup.ShowCardAsync();
            bool Enter(RoutedEvent keyEvent) => PressEnter(popup, keyEvent);
            Check(!PressEnter(popup, Keyboard.PreviewKeyDownEvent, Key.LeftAlt));

            Equal(TextRenderingMode.Grayscale, TextOptions.GetTextRenderingMode(popup.PreviewBox));
            Equal(TextFormattingMode.Ideal, TextOptions.GetTextFormattingMode(popup.SourceBox));
            Check(popup.CardRoot.RenderTransform is TranslateTransform && popup.PreviewPanel.RenderTransform is TranslateTransform);
            Check(popup.PreviewBox.IsReadOnly && !popup.PreviewBox.Focusable && !popup.PreviewBox.IsTabStop);
            Check(!popup.PreviewBox.IsUndoEnabled);
            Check(!popup.CopyButton.Focusable && !popup.CopyButton.IsEnabled);
            Equal(Visibility.Collapsed, popup.PreviewHost.Visibility);
            Check(!popup.IsActive && !popup.IsKeyboardFocusWithin);
            Equal("按 Enter 翻译", AccessibleName(popup.EnterCueButton));
            // Observe the normal empty-cue focus request without activating this offscreen test window.
            bool requestedEditorFocus = false;
            void ObserveFocus(object sender, KeyboardFocusChangedEventArgs e)
            {
                requestedEditorFocus = true;
                e.Handled = true;
            }
            popup.SourceBox.PreviewGotKeyboardFocus += ObserveFocus;
            try { popup.EnterCueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            finally { popup.SourceBox.PreviewGotKeyboardFocus -= ObserveFocus; }
            Check(requestedEditorFocus && requests == 0 && popup.PreviewHost.Visibility == Visibility.Collapsed);

            string configPath = Path.Combine(dir, "config.json");
            const string newer = """{"configVersion":2,"apiKeySource":{"newFormat":true}}""";
            app.SaveConfig(config);
            File.WriteAllText(configPath, newer);
            await Reject<ConfigUpgradeRequiredException>(() => Sync(() => app.SaveConfig(config)));
            Equal(AppConfig.UpgradeMessage, app.LoadConfig());
            Equal(AppConfig.UpgradeMessage, app.SaveSettings(config, true));
            await Reject<InvalidDataException>(() => Sync(() => app.SaveConfig(config)), AppConfig.UpgradeMessage);
            popup.SourceBox.Text = "私密草稿";
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            Equal(AppConfig.UpgradeMessage, popup.Status.Text);
            Check(requests == 0 && File.ReadAllText(configPath) == newer);

            string configWarning = $"配置文件「{configPath}」无效，请从托盘打开检查或在设置中保存修复。";
            foreach (string damaged in new[] { "{", """{"hotkey":"Ctrl+V"}""" })
            {
                File.WriteAllText(configPath, damaged);
                Equal(configWarning, app.LoadConfig());
                popup.SourceBox.Text = "私密草稿";
                Check(Enter(Keyboard.PreviewKeyDownEvent));
                Equal(configWarning, popup.Status.Text);
                Equal(configWarning, AccessibleName(popup.Status));
                Check(!popup.CopyButton.IsEnabled && requests == 0);
            }
            // An immediate Enter reveals the preview while the whole card is still sliding.
            Check(!popup.CardSlide.HasAnimatedProperties && !popup.CardRoot.HasAnimatedProperties);
            Equal(Visibility.Visible, popup.PreviewHost.Visibility);
            await Until(() => popup.PreviewSlide.Y == 0 && popup.PreviewPanel.Opacity == 1);
            CheckPreviewAtRest(popup);
            popup.Dismiss(false, immediate: true);
            CheckCleared(popup);
            await Reject<InvalidDataException>(() => Sync(() => app.SaveConfig(config with { Temperature = 5 })));
            await Reject<InvalidDataException>(() => Sync(() => app.GetTranslationConfig()));
            app.SaveConfig(config);
            Equal(config, app.GetTranslationConfig());

            await popup.ShowCardAsync();
            Equal(Visibility.Collapsed, popup.PreviewHost.Visibility);
            await Until(() => !popup.IsMotionRunning);
            double compactHeight = popup.ContentClip.Rect.Height, canvasHeight = popup.ActualHeight;
            CheckNativeCardHits(popup);

            // Edit the source as soon as the first streamed text reaches the preview.
            popup.SourceBox.Text = "原文零";
            await Until(() => !popup.IsMotionRunning);
            popup.SourceBox.Text = "原文一";
            Check(!popup.IsMotionRunning);
            Equal("翻译", AccessibleName(popup.EnterCueButton));
            void EditDuringStream(object sender, TextChangedEventArgs e)
            {
                popup.PreviewBox.TextChanged -= EditDuringStream;
                popup.SourceBox.Text = "原文二";
            }
            popup.PreviewBox.TextChanged += EditDuringStream;
            var firstFrame = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRender(object? sender, EventArgs e)
            {
                if (popup.PreviewHost.Visibility != Visibility.Visible) return;
                CompositionTarget.Rendering -= OnRender;
                firstFrame.TrySetResult(popup.ContentClip.Rect.Height);
            }
            CompositionTarget.Rendering += OnRender;
            popup.EnterCueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Equal(Visibility.Visible, popup.PreviewHost.Visibility);
            Equal("重试", AccessibleName(popup.RetryButton));
            Equal("复制", AccessibleName(popup.CopyButton));
            Check(!popup.PreviewSlide.HasAnimatedProperties && !popup.PreviewPanel.HasAnimatedProperties);
            Check(!popup.PreviewHost.HasAnimatedProperties && popup.PreviewPanel.Opacity == 0);
            popup.UpdateLayout();
            Equal(canvasHeight, popup.ActualHeight);
            double firstHeight = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Until(() => popup.PreviewSlide.Y == 0 && popup.PreviewPanel.Opacity == 1);
            CheckPreviewAtRest(popup);
            Check(firstHeight < popup.ContentClip.Rect.Height);
            Equal(canvasHeight, popup.ActualHeight);
            await Until(() => Volatile.Read(ref requests) == 1);
            await Until(() => ((SolidColorBrush)popup.LeadDot.Fill).Color == ((SolidColorBrush)popup.FindResource("Accent")).Color);
            Equal(popup.FindResource("AccentSoft"), popup.LeadHalo.Fill);
            Check(!Enter(Keyboard.PreviewKeyUpEvent));
            Check(Enter(Keyboard.PreviewKeyDownEvent)); // Same draft while the first request is still pending.
            releaseResponse.SetResult();
            await Until(() => popup.CopyButton.IsEnabled);
            Equal("Hello", popup.PreviewBox.Text);
            Equal("原文已改", popup.Status.Text);
            Equal("↵ 重译", popup.StatusKeycapText.Text);
            Equal("原文已改，Enter 重译", AccessibleName(popup.Status));
            Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(popup.Status));
            Equal(Visibility.Visible, popup.StatusKeycap.Visibility);
            Check(popup.PreviewBox.IsReadOnly);

            popup.SourceBox.Text = "原文一";
            Equal("就绪", popup.Status.Text);
            Equal("↵ 复制", popup.StatusKeycapText.Text);
            Equal("就绪，Enter 复制", AccessibleName(popup.Status));
            Equal(Visibility.Visible, popup.StatusKeycap.Visibility);
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            Equal(1, requests);
            popup.SourceBox.Text = " ";
            Equal("输入原文", popup.Status.Text);
            Equal("↵ 翻译", popup.StatusKeycapText.Text);
            Equal("输入原文，Enter 翻译", AccessibleName(popup.Status));
            Equal(Visibility.Visible, popup.StatusKeycap.Visibility);
            Check(!Enter(Keyboard.PreviewKeyUpEvent));
            Check(popup.IsVisible && popup.CopyButton.IsEnabled);

            popup.SourceBox.Text = "原文二";
            Equal("原文已改", popup.Status.Text);
            Equal("↵ 重译", popup.StatusKeycapText.Text);
            response = Hello; // The stream ends before [DONE].
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            await Until(() => popup.Status.Text != "翻译中…");
            Equal(2, requests);
            Equal("Hello", popup.PreviewBox.Text);
            Check(!popup.CopyButton.IsEnabled);
            await Until(() => !popup.IsMotionRunning);
            Equal(popup.FindResource("LeadDotIdle"), popup.LeadDot.Fill);
            Equal(popup.FindResource("TransparentBrush"), popup.LeadHalo.Fill);
            Equal(popup.FindResource("ErrorInk"), popup.StatusDot.Fill);

            response = Hello.Replace("Hello", string.Join("\\n", Enumerable.Repeat("Hello", 20))) + Done;
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            await Until(() => popup.CopyButton.IsEnabled);
            Equal(3, requests);
            Equal("就绪", popup.Status.Text);
            Equal("↵ 复制", popup.StatusKeycapText.Text);
            popup.UpdateLayout();
            Equal(136.0, popup.PreviewBox.MaxHeight);
            Check(popup.PreviewBox.ActualHeight <= 136 && popup.PreviewBox.ExtentHeight > popup.PreviewBox.ViewportHeight);
            await Until(() => !popup.IsMotionRunning);
            Equal(popup.FindResource("ReadyDot"), popup.LeadDot.Fill);
            Equal(popup.FindResource("ReadySoft"), popup.LeadHalo.Fill);

            // While a write is waiting for the clipboard, an edit invalidates automatic confirmation.
            clipboard.Pending = new();
            Task auto = popup.CopyResult(paste: true);
            popup.SourceBox.Text = "新草稿";
            Check(clipboard.CopyToken.IsCancellationRequested);
            popup.SourceBox.Text = "原文二"; // Reverting the edit must not revive the canceled paste.
            clipboard.Pending.SetResult(42);
            await auto;
            Equal(0, clipboard.Pastes);
            Check(popup.IsVisible);

            // Copy-only still copies the completed preview, even across another edit.
            popup.SourceBox.Text = "草稿三";
            clipboard.Pending = new();
            Task copyOnly = popup.CopyResult(paste: false);
            popup.SourceBox.Text = "草稿四";
            Check(!clipboard.CopyToken.IsCancellationRequested);
            Equal(DesktopInterop.NormalizeClipboardText(popup.PreviewBox.Text), clipboard.Text);
            clipboard.Pending.SetResult(42);
            await copyOnly;
            Equal("已复制到剪贴板", popup.Status.Text);
            Check(popup.IsVisible && clipboard.Pastes == 0);
            await Until(() => !popup.IsMotionRunning);
            Equal(popup.FindResource("ReadyDot"), popup.StatusDot.Fill);
            Equal(popup.FindResource("ReadySoft"), popup.StatusHalo.Fill);
            Equal(popup.FindResource("LeadDotIdle"), popup.LeadDot.Fill);
            Equal(popup.FindResource("TransparentBrush"), popup.LeadHalo.Fill);
            Equal(popup.FindResource("Ink"), popup.SourceBox.Foreground);

            popup.SourceBox.Text = "原文二";
            clipboard.Pending = new();
            Task oldSession = popup.CopyResult(paste: true);
            popup.Dismiss(false, immediate: true);
            CheckCleared(popup);
            await popup.ShowCardAsync();
            await Until(() => !popup.IsMotionRunning);
            CheckReopenedEnterCue(popup);
            popup.SourceBox.AppendText("下一次会话");
            clipboard.Pending.SetResult(42);
            await oldSession;
            Check(popup.IsVisible && clipboard.Pastes == 0);
            Equal("下一次会话", popup.SourceBox.Text);
            clipboard.Pending = null;

            const string changed = "剪贴板内容已被其他程序修改，未自动粘贴（请重新复制）。";
            const string blocked = "已复制到剪贴板，请在目标窗口按 Ctrl+V 粘贴。";
            response = Hello + Done;
            foreach (var (outcome, notice) in new (PasteOutcome, string?)[]
            {
                (PasteOutcome.Pasted, null), (PasteOutcome.NoTarget, null),
                (PasteOutcome.ClipboardChanged, changed), (PasteOutcome.BlockedOrFocusChanged, blocked)
            })
            {
                if (!popup.IsVisible) await popup.ShowCardAsync();
                popup.SourceBox.AppendText("确认粘贴");
                Check(Enter(Keyboard.PreviewKeyDownEvent));
                await Until(() => popup.CopyButton.IsEnabled);
                clipboard.Outcome = outcome;
                int pastes = clipboard.Pastes;
                notifications.Clear();
                Check(Enter(Keyboard.PreviewKeyDownEvent));
                Check(Enter(Keyboard.PreviewKeyUpEvent));
                await Until(() => clipboard.Pastes == pastes + 1);
                Equal(notice, notifications.SingleOrDefault());
                Check(!popup.IsVisible);
                CheckCleared(popup);
            }

            await popup.ShowCardAsync();
            popup.SourceBox.AppendText("正在复制");
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            await Until(() => popup.CopyButton.IsEnabled);
            int previousPastes = clipboard.Pastes;
            notifications.Clear();
            clipboard.Version = null; // The native write succeeded but another owner won the post-close race.
            await popup.CopyResult(paste: true);
            Equal(changed, notifications.Single());
            Equal(previousPastes, clipboard.Pastes);
            Check(popup.IsVisible);
            popup.Dismiss(false); // Animated dismissal clears the same state after the fade completes.
            await Until(() => !popup.IsVisible);
            CheckCleared(popup);

            int beforeSeed = requests;
            await popup.ShowCardAsync("   \r\n ");
            await popup.ShowCardAsync(new string('文', DesktopInterop.MaxCapturedSelectionLength + 1));
            Equal(beforeSeed, requests);
            Equal("", popup.SourceBox.Text);
            Equal(Visibility.Collapsed, popup.PreviewHost.Visibility);
            popup.Dismiss(false, immediate: true);

            bool preparedAtShow = false;
            void ObserveSeededShow(object sender, DependencyPropertyChangedEventArgs e)
            {
                preparedAtShow = popup.PreviewHost.Visibility == Visibility.Visible &&
                    double.IsNaN(popup.PreviewHost.Height) && popup.Status.Text == "翻译中…" &&
                    ReferenceEquals(popup.LeadDot.Fill, popup.FindResource("Accent")) &&
                    ReferenceEquals(popup.LeadHalo.Fill, popup.FindResource("AccentSoft")) &&
                    !popup.StatusDot.HasAnimatedProperties && popup.CardRoot.Opacity == 0;
            }
            popup.IsVisibleChanged += ObserveSeededShow;
            releaseResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task seededTranslation = popup.ShowCardAsync(" \t明天开会 \n");
            popup.IsVisibleChanged -= ObserveSeededShow;
            Check(preparedAtShow);
            Check(!popup.CardSlide.HasAnimatedProperties && !popup.CardRoot.HasAnimatedProperties);
            CheckPreviewAtRest(popup);
            double expandedHeight = popup.ContentClip.Rect.Height;
            double seededCanvasHeight = popup.ActualHeight;
            Check(expandedHeight > compactHeight);
            await Until(() => popup.CardSlide.Y == 0 && popup.CardRoot.Opacity == 1);
            Equal(0.0, popup.CardSlide.Y);
            Equal(1.0, popup.CardRoot.Opacity);
            Equal(seededCanvasHeight, popup.ActualHeight);
            releaseResponse.SetResult();
            await seededTranslation;
            Equal(beforeSeed + 1, requests);
            Equal("明天开会", popup.SourceBox.Text);
            Equal(4, popup.SourceBox.CaretIndex);
            Check(!popup.SourceBox.CanUndo);
            Equal("Hello", popup.PreviewBox.Text);
            Equal("就绪", popup.Status.Text);
            Equal("↵ 复制", popup.StatusKeycapText.Text);
            popup.SourceBox.Text = "后天开会";
            Equal("原文已改", popup.Status.Text);
            Equal("↵ 重译", popup.StatusKeycapText.Text);
            Check(popup.SourceBox.CanUndo);
            popup.SourceBox.Undo();
            Equal("明天开会", popup.SourceBox.Text);
            Equal("就绪", popup.Status.Text);
            Equal("↵ 复制", popup.StatusKeycapText.Text);
            int seedPastes = clipboard.Pastes;
            clipboard.Outcome = PasteOutcome.Pasted;
            clipboard.Version = 42;
            notifications.Clear();
            await popup.CopyResult(paste: false);
            Equal("Hello", clipboard.Text);
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            Check(Enter(Keyboard.PreviewKeyUpEvent));
            await Until(() => clipboard.Pastes == seedPastes + 1);
            Equal(" \tHello \n", clipboard.Text);
            Equal(0, notifications.Count);
            Check(!popup.IsVisible);
            CheckCleared(popup);

            await popup.ShowCardAsync("\t明天开会\r\n");
            popup.SourceBox.Text = "已修改的草稿";
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            await Until(() => popup.CopyButton.IsEnabled);
            await popup.CopyResult(paste: true);
            Equal("Hello", clipboard.Text);

            await popup.ShowCardAsync();
            int beforeRetry = requests;
            releaseResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
            popup.SourceBox.Text = "原稿";
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            await Until(() => Volatile.Read(ref requests) == beforeRetry + 1);
            popup.RetryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Volatile.Read(ref requests) == beforeRetry + 2);
            popup.SourceBox.Text = "新稿";
            Check(Enter(Keyboard.PreviewKeyDownEvent));
            await Until(() => Volatile.Read(ref requests) == beforeRetry + 3);
            releaseResponse.SetResult();
            await Until(() => popup.CopyButton.IsEnabled);
            Equal("就绪", popup.Status.Text);
            Equal("↵ 复制", popup.StatusKeycapText.Text);
            popup.Dismiss(false, immediate: true);
            await CheckSilkPopup(popup);
            await CheckBufferedStreamAndReducedMotion(config, app);
            await CheckHotkeyReentry(app, config);
            await CheckColdRenderOnDispatcher(dir);
            await CheckSettings(config, dir);
            NativeWindowAndWorkArea();
            ShadowCache();
            await IdleReclamation();
        }
        finally { popup.Close(); }
    }

    private static void CheckPreviewAtRest(PopupWindow popup)
    {
        Check(!popup.PreviewHost.HasAnimatedProperties && double.IsNaN(popup.PreviewHost.Height));
        Check(!popup.PreviewSlide.HasAnimatedProperties && !popup.PreviewPanel.HasAnimatedProperties);
        Equal(0.0, popup.PreviewSlide.Y);
        Equal(1.0, popup.PreviewPanel.Opacity);
    }

    private static void CheckNativeCardHits(PopupWindow popup)
    {
        var hwnd = new WindowInteropHelper(popup).Handle;
        nint Hit(double x, double y)
        {
            var screen = popup.CardStage.PointToScreen(new Point(x, y));
            int px = checked((short)Math.Round(screen.X)), py = checked((short)Math.Round(screen.Y));
            return SendMessageW(hwnd, 0x0084 /* WM_NCHITTEST */, 0, (py << 16) | (px & 0xffff));
        }

        double left = popup.Left, top = popup.Top, slide = popup.CardSlide.Y;
        try
        {
            // Keep both negative physical coordinates inside WM_NCHITTEST's signed 16-bit range.
            var dpi = VisualTreeHelper.GetDpi(popup);
            popup.Left = -24000 / dpi.DpiScaleX;
            popup.Top = -24000 / dpi.DpiScaleY;
            popup.CardSlide.Y = 8;
            Rect card = popup.ContentClip.Rect;
            double centerX = card.Left + card.Width / 2;
            Equal((nint)1 /* HTCLIENT */, Hit(centerX, card.Bottom - 2));
            Equal((nint)(-1) /* HTTRANSPARENT */, Hit(centerX, card.Top - 2));
            Equal((nint)(-1), Hit(card.Left + 1, card.Top + 1)); // Inside the box, outside the rounded corner.
            Equal((nint)(-1), Hit(centerX, card.Bottom + 20));
        }
        finally
        {
            popup.CardSlide.Y = slide;
            popup.Left = left;
            popup.Top = top;
        }
    }

    private static string AccessibleName(UIElement element) =>
        UIElementAutomationPeer.CreatePeerForElement(element)!.GetName();

    [ThreadStatic] private static TestKeyboard? _testKeyboard;
    private sealed class TestKeyboard() : KeyboardDevice(InputManager.Current)
    {
        public Key HeldModifier { get; set; }
        protected override KeyStates GetKeyStatesFromSystem(Key key) => key == HeldModifier ? KeyStates.Down : KeyStates.None;
    }

    private static bool PressEnter(PopupWindow popup, RoutedEvent keyEvent, Key heldModifier = Key.None)
    {
        var keyboard = _testKeyboard ??= new TestKeyboard();
        keyboard.HeldModifier = heldModifier;
        try
        {
            var key = new KeyEventArgs(keyboard, PresentationSource.FromVisual(popup), 0, Key.Enter)
                { RoutedEvent = keyEvent };
            popup.SourceBox.RaiseEvent(key);
            return key.Handled;
        }
        finally { keyboard.HeldModifier = Key.None; }
    }

    private static void CheckCleared(PopupWindow popup)
    {
        Check(!popup.CardSlide.HasAnimatedProperties && !popup.CardRoot.HasAnimatedProperties);
        Check(!popup.IsMotionRunning && !popup.StreamingCursor.IsVisible);
        Check(popup.LeadDot.Fill.IsFrozen && popup.LeadHalo.Fill.IsFrozen &&
            popup.StatusDot.Fill.IsFrozen && popup.StatusHalo.Fill.IsFrozen && popup.SourceBox.Foreground.IsFrozen);
        Check(popup.RetryButton.Background.IsFrozen && popup.RetryButton.Foreground.IsFrozen &&
            popup.CopyButton.Background.IsFrozen && popup.CopyButton.Foreground.IsFrozen &&
            popup.EnterCueButton.Background.IsFrozen && popup.EnterCueButton.Foreground.IsFrozen);
        Equal(0.0, popup.CardSlide.Y);
        CheckPreviewAtRest(popup);
        Equal("", popup.SourceBox.Text);
        Equal("", popup.PreviewBox.Text);
        Check(popup.SourceBox.IsUndoEnabled && !popup.SourceBox.CanUndo && !popup.PreviewBox.CanUndo);
        popup.SourceBox.Undo();
        Equal("", popup.SourceBox.Text);
    }

    private sealed class FakeClipboard : IClipboardTransfer
    {
        public TaskCompletionSource<uint?>? Pending { get; set; }
        public TaskCompletionSource? PasteGate { get; set; }
        public CancellationToken PasteToken { get; private set; }
        public uint? Version { get; set; } = 42;
        public PasteOutcome Outcome { get; set; }
        public int Pastes { get; private set; }
        public string? Text { get; private set; }
        public CancellationToken CopyToken { get; private set; }
        private nint _owner;

        public Task<uint?> CopyAsync(string text, nint ownerHwnd, CancellationToken token, CapturedSelection? replacement = null)
        {
            Text = DesktopInterop.NormalizeClipboardText(text, replacement);
            _owner = ownerHwnd;
            CopyToken = token;
            return Pending?.Task ?? Task.FromResult(Version);
        }

        public async Task<PasteOutcome> PasteAsync(nint target, uint clipboardVersion, nint clipboardOwner,
            int delay, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Equal(Version, clipboardVersion);
            Equal(_owner, clipboardOwner);
            PasteToken = token;
            if (PasteGate != null) await PasteGate.Task.WaitAsync(token);
            Pastes++;
            return Outcome;
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
}
