using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate;

internal partial class PopupWindow : Window
{
    private enum StatusTone { Working, Ready, Error, Neutral }

    private readonly DeepSeekClient _client;
    private readonly Func<AppConfig> _config;
    private readonly Action<string> _notify;
    private readonly IClipboardTransfer _clipboard;
    private readonly Func<bool> _animationsEnabled;
    private readonly IdleMemoryReclaimer? _idle;
    private CancellationTokenSource? _translation;
    private CancellationTokenSource? _copy;
    private System.Drawing.Point? _anchor;
    private nint _previousTarget;
    private nint _handle;
    private HwndSource? _windowSource;
    private string? _translatedSource;
    private string? _inFlightSource;
    private CapturedSelection? _capturedSelection;
    private int _session;
    private bool _opening;
    private Task? _editorInputReady;
    private bool _hasEmptyRegion;
    private bool _hiding;
    private bool _closingAnim;
    private bool _pendingConfirm;
    private bool _copyForPaste;

    public PopupWindow(DeepSeekClient client, Func<AppConfig> config, Action<string> notify, IClipboardTransfer clipboard,
        Func<bool>? animationsEnabled = null, IdleMemoryReclaimer? idle = null)
    {
        InitializeComponent();
        Width = PopupCanvasWidth;
        // WPF calculates its implicit MaxLines cap from font metrics, even with an explicit line height.
        SourceBox.MaxHeight = SourceBox.MaxLines * TextBlock.GetLineHeight(SourceBox)
            + SourceBox.Padding.Top + SourceBox.Padding.Bottom;
        _client = client;
        _config = config;
        _notify = notify;
        _clipboard = clipboard;
        _idle = idle;
        ActivateForInput = FocusEditor;
        _animationsEnabled = animationsEnabled ?? (() => SystemParameters.ClientAreaAnimation);
        _dotColor = new BrushFade(StatusBrush(_tone), .18, brush => StatusDot.Fill = brush);
        _dotHalo = new BrushFade(StatusHaloBrush(_tone), .18, brush => StatusHalo.Fill = brush);
        _leadColor = new BrushFade(LeadBrush(_tone), .18, brush => LeadDot.Fill = brush);
        _leadHalo = new BrushFade(StatusHaloBrush(_tone), .18, brush => LeadHalo.Fill = brush);
        _sourceInk = new BrushFade((System.Windows.Media.SolidColorBrush)FindResource("Ink"), .18, brush => SourceBox.Foreground = brush);
        InitializeMotion();
        SystemParameters.StaticPropertyChanged += OnAnimationPreferenceChanged;
    }

    private string? _appendingPreview;
    internal int PreviewLength { get; private set; }
    internal bool PreviewHasContent { get; private set; }

    private bool HasReadyTranslation =>
        PreviewHost.Visibility == Visibility.Visible &&
        _translation == null &&
        _translatedSource != null &&
        PreviewHasContent;

    private bool SourceMatchesTranslation => string.Equals(SourceBox.Text, _translatedSource, StringComparison.Ordinal);

    internal bool IsOpen => IsVisible && !_closingAnim;
    internal bool IsExiting => IsVisible && _closingAnim;
    internal void CancelPendingCopy() => _copy?.Cancel();

    public void Toggle(nint foreground)
    {
        if (IsOpen) { Dismiss(true); return; }
        Open(foreground, DesktopInterop.Cursor());
    }

    public void Open(nint foreground, System.Drawing.Point anchor, string? initialText = null, nint? expectedForeground = null)
    {
        if (!IsExiting || foreground != _handle)
            _previousTarget = DesktopInterop.IsExternal(foreground) ? foreground : 0;
        _ = ShowCardAsync(initialText, anchor, activate: true, expectedForeground: expectedForeground);
    }

    internal Func<nint, bool, bool> SetCloaked { private get; init; } = DesktopInterop.SetCloaked;
    internal Func<bool> ActivateForInput { private get; init; }
    internal Func<nint> ReadForeground { private get; init; } = DesktopInterop.GetForegroundWindow;

    private bool FocusEditor()
    {
        Activate();
        DesktopInterop.Activate(_handle);
        return DesktopInterop.GetForegroundWindow() == _handle && SourceBox.Focus();
    }

    internal async Task ShowCardAsync(string? initialText = null, System.Drawing.Point? anchor = null,
        bool activate = false, nint? expectedForeground = null)
    {
        _idle?.Interrupt();
        int session = ++_session;
        nint foreground = expectedForeground ?? (activate ? ReadForeground() : 0);
        bool reverseExit = _closingAnim && IsVisible && _anchor == anchor;
        _opening = true;
        _closingAnim = false;
        _pendingConfirm = false;
        _translation?.Cancel();
        _translation = null;
        _copy?.Cancel();
        _handle = new WindowInteropHelper(this).EnsureHandle();
        bool cloaked = !reverseExit && SetCloaked(_handle, true);
        try
        {
            if (!reverseExit && !cloaked && !_hasEmptyRegion)
            {
                _hasEmptyRegion = DesktopInterop.SetEmptyRegion(_handle);
                if (!_hasEmptyRegion) { HideCardImmediate(); return; }
            }
            if (!reverseExit && IsVisible) HideSurface();
            BeginSessionMotion(reverseExit);
            ClearSessionText();
            _capturedSelection = CapturedSelection.FromRaw(initialText);
            if (_capturedSelection != null)
            {
                SeedSourceText(_capturedSelection.CoreText);
                PreviewHost.Visibility = Visibility.Visible;
                SetEnterCueVisible(false, snap: true);
                SetWorkingStatus();
            }
            _anchor = anchor;
            ConfigureCanvas(anchor);
            Show();
            if (session != _session || !IsVisible) return;
            if (_canvasBounds is { } bounds)
                DesktopInterop.PlaceBounds(_handle, bounds);
            UpdateOpeningLayout(reverseExit);
            PrepareEntrance(reverseExit);
            // WPF queues the editor's TSF TextStore at Background after its first layout.
            // Focusing before attachment lets an active composition switch stores mid-keystroke.
            _editorInputReady ??= Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background).Task;
            if (activate && !_editorInputReady.IsCompletedSuccessfully)
            {
                await _editorInputReady;
                if (session != _session || !IsVisible) return;
            }
            nint active = activate ? ReadForeground() : 0;
            if (activate && active != foreground && active != _handle)
            {
                HideCardImmediate();
                return;
            }
            if (!RestoreWindowRegion()) { HideCardImmediate(); return; }
            if (cloaked)
            {
                if (!SetCloaked(_handle, false)) { HideCardImmediate(); return; }
                cloaked = false;
            }
            if (activate && !ActivateForInput()) { HideCardImmediate(); return; }
            if (_animationsEnabled()) StartClock();
        }
        finally
        {
            if (session == _session)
            {
                _opening = false;
                if (cloaked) SetCloaked(_handle, false);
            }
        }
        if (session == _session && _capturedSelection != null) await Translate();
    }

    private void UpdateOpeningLayout(bool reverseExit)
    {
        UpdateLayout();
        if (reverseExit) RetargetCardHeight();
        else SnapCardHeight();
    }

    private void SeedSourceText(string text)
    {
        SourceBox.IsUndoEnabled = false;
        SourceBox.Text = text;
        SourceBox.IsUndoEnabled = true;
        SourceBox.CaretIndex = SourceBox.Text.Length;
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_opening && !_hiding && !_closingAnim && IsVisible) Dismiss(false);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _windowSource?.AddHook(HitTestCard);
    }

    private nint HitTestCard(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0084 /* WM_NCHITTEST */ || !IsVisible) return 0;
        int position = unchecked((int)lParam);
        var screen = new Point(unchecked((short)position), position >> 16);
        if (ContentClip.FillContains(CardStage.PointFromScreen(screen))) return 0;
        handled = true;
        return -1; // HTTRANSPARENT
    }

    public void Dismiss(bool restore, bool immediate = false)
    {
        _pendingConfirm = false;
        _copy?.Cancel();
        if (immediate || _opening || !IsVisible || !_animationsEnabled())
        {
            HideCardImmediate();
            if (restore && DesktopInterop.IsExternal(_previousTarget))
                DesktopInterop.Activate(_previousTarget);
            return;
        }
        PlayExitAndHide(restore);
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowSource?.RemoveHook(HitTestCard);
        _windowSource = null;
        SystemParameters.StaticPropertyChanged -= OnAnimationPreferenceChanged;
        _session++;
        _pendingConfirm = false;
        ResetMotion();
        DetachMotion();
        _translation?.Cancel();
        _translation = null;
        _copy?.Cancel();
        ClearSessionText();
        base.OnClosed(e);
    }

    private void OnAnimationPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) ApplyAnimationPreference();
    }

    internal void ApplyAnimationPreference()
    {
        if (!IsVisible) return;
        if (_animationsEnabled()) ResumeWorkingMotion();
        else ApplyReducedMotion();
    }

    internal void ApplyReducedMotion()
    {
        if (_closingAnim) HideCardImmediate();
        else SnapMotion();
    }

    private void ClearSessionText()
    {
        _capturedSelection = null;
        _inFlightSource = null;
        _translatedSource = null;
        CopyButton.IsEnabled = false;
        SourceBox.IsUndoEnabled = false;
        SourceBox.Clear();
        SourceBox.IsUndoEnabled = true;
        PreviewBox.Clear();
        SetPreviewTextVisible(false);
        PreviewHost.Visibility = Visibility.Collapsed;
        SetStatus("", null, StatusTone.Neutral);
        SetSourceDimmed(false, snap: true);
        SetEnterCueVisible(true, snap: true);
        UpdateEnterCueContent(hasText: false, snap: true);
        _followPreviewTail = true;
    }

    private void SetPreviewTextVisible(bool visible)
    {
        var state = visible ? Visibility.Visible : Visibility.Collapsed;
        ResultWrap.Visibility = state;
        PreviewBox.Visibility = state;
    }

    private void HideCardImmediate()
    {
        bool wasVisible = IsVisible;
        _session++;
        _opening = _closingAnim = _pendingConfirm = false;
        _translation?.Cancel();
        _translation = null;
        _hiding = true;
        try
        {
            if (IsVisible) HideSurface();
            ResetMotion();
            ClearSessionText();
        }
        finally
        {
            RestoreWindowRegion();
            SetCloaked(_handle, false);
            _hiding = false;
        }
        if (wasVisible) _idle?.WindowUseEnded();
    }

    private void HideSurface()
    {
        Hide();
        // A layered HWND can retain its last bitmap across SW_HIDE, even after the WPF tree is cleared.
        DesktopInterop.ClearLayeredSurface(_handle);
    }

    private bool RestoreWindowRegion()
    {
        if (!_hasEmptyRegion) return true;
        if (!DesktopInterop.ClearRegion(_handle)) return false;
        _hasEmptyRegion = false;
        return true;
    }

    private void PlayExitAndHide(bool restore)
    {
        if (_closingAnim) return;
        _session++;
        _opening = false;
        _closingAnim = true;
        _pendingConfirm = false;
        _translation?.Cancel();
        _translation = null;
        UpdateLeadState();
        if (restore && DesktopInterop.IsExternal(_previousTarget)) DesktopInterop.Activate(_previousTarget);
        StartExit();
    }

    private void RevealPreview()
    {
        if (PreviewHost.Visibility == Visibility.Visible) return;
        PreviewHost.Visibility = Visibility.Visible;
        SetEnterCueVisible(false, snap: false);
        StartPreviewReveal();
    }

    private void OnSourceChanged(object sender, TextChangedEventArgs e)
    {
        _pendingConfirm = false;
        if (_copyForPaste) _copy?.Cancel();
        ReleaseCueWidthOnEdit();
        bool hasText = !string.IsNullOrWhiteSpace(SourceBox.Text);
        if (Hint != null) Hint.Visibility = SourceBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateEnterCueContent(hasText, snap: _preparing || !IsVisible);
        if (_translatedSource == null || _translation != null || PreviewHost.Visibility != Visibility.Visible) return;
        SetCompletedStatus();
    }

    private void SetCompletedStatus()
    {
        if (SourceMatchesTranslation)
        {
            SetSourceDimmed(true, snap: false);
            SetStatus("就绪", DesktopInterop.CanPasteTo(_previousTarget) ? "↵ 粘贴" : "↵ 复制", StatusTone.Ready);
        }
        else
        {
            SetSourceDimmed(false, snap: false);
            if (string.IsNullOrWhiteSpace(SourceBox.Text))
                SetStatus("输入原文", "↵ 翻译", StatusTone.Neutral);
            else
                SetStatus("原文已改", "↵ 重译", StatusTone.Neutral);
        }
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (_closingAnim) { e.Handled = true; return; }
        var mods = e.KeyboardDevice.Modifiers;
        if (e.Key == Key.System && e.SystemKey == Key.F4 && mods == ModifierKeys.Alt)
        { e.Handled = true; Dismiss(true); return; }
        if (e.Key == Key.Escape) { e.Handled = true; Dismiss(true); return; }
        if (mods == ModifierKeys.Control && e.Key == Key.R)
        {
            e.Handled = true;
            if (!e.IsRepeat) await Translate();
            return;
        }
        if (e.Key != Key.Enter || mods != ModifierKeys.None || Keyboard.FocusedElement is Button) return;
        e.Handled = true;
        if (e.IsRepeat || (_translation != null && SourceBox.Text == _inFlightSource)) return;
        if (HasReadyTranslation && SourceMatchesTranslation)
            _pendingConfirm = true; // Swallow repeats and confirm on KeyUp so held Enter never leaks into destination app.
        else
            await Translate();
    }

    private async void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (!_pendingConfirm || e.Key != Key.Enter) return;
        _pendingConfirm = false;
        e.Handled = true;
        if (!_closingAnim && e.KeyboardDevice.Modifiers == ModifierKeys.None && Keyboard.FocusedElement is not Button &&
            HasReadyTranslation && SourceMatchesTranslation) await CopyResult(paste: true);
    }

    private async void OnEnterCueClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SourceBox.Text))
        {
            SourceBox.Focus();
            return;
        }
        await Translate();
    }

    private async void Retry(object sender, RoutedEventArgs e) => await Translate();
    private async void CopyOnly(object sender, RoutedEventArgs e) => await CopyResult(paste: false);

    private async Task Translate()
    {
        if (_closingAnim || !IsVisible || string.IsNullOrWhiteSpace(SourceBox.Text)) return;
        using var activity = _idle?.BeginOperation();
        _pendingConfirm = false;
        _translation?.Cancel();
        _copy?.Cancel();
        int session = _session;
        using var request = new CancellationTokenSource();
        _translation = request;
        string sourceText = SourceBox.Text;
        _inFlightSource = sourceText;
        _translatedSource = null;
        _followPreviewTail = true;
        PreviewBox.Clear();
        SetPreviewTextVisible(false);
        CopyButton.IsEnabled = false;
        SetSourceDimmed(false, snap: false);
        SetWorkingStatus();
        RevealPreview();
        try
        {
            await StreamPreviewAsync(_config(), sourceText, request);
            if (session != _session || _closingAnim || _translation != request || request.IsCancellationRequested) return;
            _translatedSource = sourceText;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (OperationCanceledException) { if (session == _session && !_closingAnim && _translation == request) SetStatus("请求超时，请重试。", null, StatusTone.Error); }
        catch (InvalidDataException e) { if (session == _session && !_closingAnim && _translation == request) SetStatus(e.Message, null, StatusTone.Error); }
        catch (Exception e) when (e is HttpRequestException or IOException or FormatException or ArgumentException)
        {
            if (session == _session && !_closingAnim && _translation == request) SetStatus("连接失败，请检查网络和 API 设置。", null, StatusTone.Error);
        }
        finally
        {
            if (_translation == request)
            {
                _translation = null;
                _inFlightSource = null;
                bool ready = HasReadyTranslation;
                if (ready) SetCompletedStatus();
                else UpdateLeadState();
                CopyButton.IsEnabled = ready;
            }
        }
    }

    private async Task StreamPreviewAsync(AppConfig config, string source, CancellationTokenSource request)
    {
        int session = _session;
        var pending = new StringBuilder();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(18) };
        DispatcherOperation? first = null;
        void Flush(object? sender, EventArgs e)
        {
            timer.Stop();
            if (session != _session || _translation != request || request.IsCancellationRequested) return;
            string batch;
            lock (pending)
            {
                if (pending.Length == 0) return;
                batch = pending.ToString();
                pending.Clear();
            }
            if (PreviewBox.Visibility != Visibility.Visible) SetPreviewTextVisible(true);
            _appendingPreview = batch;
            try { PreviewBox.AppendText(batch); }
            finally { _appendingPreview = null; }
        }

        timer.Tick += Flush;
        try
        {
            await Task.Run(async () =>
            {
                await foreach (string chunk in _client.TranslateAsync(config, source, request.Token).ConfigureAwait(false))
                {
                    if (chunk.Length == 0) continue;
                    lock (pending)
                    {
                        bool schedule = pending.Length == 0;
                        pending.Append(chunk);
                        if (!schedule) continue;
                        if (first == null)
                            first = Dispatcher.InvokeAsync(() => Flush(null, EventArgs.Empty), DispatcherPriority.Render);
                        else timer.Start();
                    }
                }
            }, request.Token);
        }
        finally
        {
            first?.Abort();
            timer.Tick -= Flush;
            Flush(null, EventArgs.Empty);
        }
    }

    private void OnPreviewChanged(object sender, TextChangedEventArgs e)
    {
        string? appended = _appendingPreview;
        _appendingPreview = null;
        bool removed = false;
        foreach (var change in e.Changes)
        {
            PreviewLength += change.AddedLength - change.RemovedLength;
            removed |= change.RemovedLength != 0;
        }
        if (PreviewLength == 0) PreviewHasContent = false;
        else if (appended != null) PreviewHasContent = PreviewHasContent || !string.IsNullOrWhiteSpace(appended);
        // A replacement made directly on the editor can remove its last non-whitespace character.
        else if (removed || !PreviewHasContent) PreviewHasContent = !string.IsNullOrWhiteSpace(PreviewBox.Text);
        InvalidateCursorGeometry();
    }

    private void SetWorkingStatus() => SetStatus("翻译中…", null, StatusTone.Working);

    private void SetStatus(string message, string? keycap = null, StatusTone tone = StatusTone.Neutral)
    {
        string cue = keycap ?? "";
        bool changed = Status.Text != message || StatusKeycapText.Text != cue;
        if (changed)
        {
            Status.Text = message;
            StatusKeycapText.Text = cue;
            bool hasKeycap = cue.Length > 0;
            StatusKeycap.Visibility = hasKeycap ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(Status, hasKeycap ? 1 : 2);
            AutomationProperties.SetName(Status, hasKeycap ? $"{message}，{cue.Replace("↵", "Enter")}" : "");
            if (IsVisible && !_preparing && !_hiding && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(Status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        if (changed || (tone == StatusTone.Error) != (_tone == StatusTone.Error))
            Status.SetResourceReference(TextBlock.ForegroundProperty, tone == StatusTone.Error ? "ErrorInk" : "Muted");
        SetStatusTone(tone);
        UpdateLeadState();
    }

    internal async Task CopyResult(bool paste)
    {
        if (_closingAnim || !IsVisible || _copy != null || !HasReadyTranslation) return;
        if (paste && !SourceMatchesTranslation) return;
        using var activity = _idle?.BeginOperation();
        int session = _session;
        using var operation = new CancellationTokenSource();
        _copy = operation;
        _copyForPaste = paste;
        try
        {
            var replacement = paste && SourceBox.Text == _capturedSelection?.CoreText ? _capturedSelection : null;
            uint? version = await _clipboard.CopyAsync(PreviewBox.Text, _handle, operation.Token, replacement);
            operation.Token.ThrowIfCancellationRequested();
            if (_closingAnim || session != _session || (paste && !SourceMatchesTranslation)) return;
            if (version == null) { NotifyPasteOutcome(PasteOutcome.ClipboardChanged); return; }
            if (!paste) { SetStatus("已复制到剪贴板", null, StatusTone.Ready); return; }
            var target = _previousTarget;
            _copyForPaste = false; // Clearing the committed draft on hide is not a user edit.
            HideCardImmediate();
            var outcome = await _clipboard.PasteAsync(target, version.Value, _handle, _config().PasteDelayMs, operation.Token);
            if (!operation.IsCancellationRequested) NotifyPasteOutcome(outcome);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (ExternalException)
        {
            if (session == _session && !_closingAnim && !operation.IsCancellationRequested)
                SetStatus("剪贴板正忙，请重试。", null, StatusTone.Error);
        }
        finally
        {
            _copyForPaste = false;
            _copy = null;
        }
    }

    private void NotifyPasteOutcome(PasteOutcome outcome)
    {
        if (outcome == PasteOutcome.ClipboardChanged)
            _notify("剪贴板内容已被其他程序修改，未自动粘贴（请重新复制）。");
        else if (outcome == PasteOutcome.BlockedOrFocusChanged)
            _notify("已复制到剪贴板，请在目标窗口按 Ctrl+V 粘贴。");
    }
}
