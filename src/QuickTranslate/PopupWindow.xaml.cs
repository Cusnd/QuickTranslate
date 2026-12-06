using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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
    private string? _translatedSource;
    private string? _inFlightSource;
    private CapturedSelection? _capturedSelection;
    private int _session;
    private bool _opening;
    private bool _hiding;
    private bool _closingAnim;
    private bool _pendingConfirm;
    private bool _copyForPaste;

    public PopupWindow(DeepSeekClient client, Func<AppConfig> config, Action<string> notify, IClipboardTransfer clipboard,
        Func<bool>? animationsEnabled = null, IdleMemoryReclaimer? idle = null)
    {
        InitializeComponent();
        _client = client;
        _config = config;
        _notify = notify;
        _clipboard = clipboard;
        _idle = idle;
        _animationsEnabled = animationsEnabled ?? (() => SystemParameters.ClientAreaAnimation);
        _dotColor = new BrushFade(StatusBrush(_tone), .18, brush => StatusDot.Fill = brush);
        InitializeMotion();
        SystemParameters.StaticPropertyChanged += OnAnimationPreferenceChanged;
    }

    private bool HasReadyTranslation =>
        PreviewHost.Visibility == Visibility.Visible &&
        _translation == null &&
        _translatedSource != null &&
        !string.IsNullOrWhiteSpace(PreviewBox.Text);

    private bool SourceMatchesTranslation => string.Equals(SourceBox.Text, _translatedSource, StringComparison.Ordinal);

    internal bool IsOpen => IsVisible && !_closingAnim;
    internal void CancelPendingCopy() => _copy?.Cancel();

    public void Toggle(nint foreground)
    {
        if (IsOpen) { Dismiss(true); return; }
        Open(foreground, DesktopInterop.Cursor());
    }

    public void Open(nint foreground, System.Drawing.Point anchor, string? initialText = null)
    {
        _previousTarget = DesktopInterop.IsExternal(foreground) ? foreground : 0;
        _ = ShowCardAsync(initialText, anchor, activate: true);
    }

    private bool ActivateForInput()
    {
        Activate();
        DesktopInterop.Activate(_handle);
        SourceBox.Focus();
        if (DesktopInterop.GetForegroundWindow() != _handle)
        {
            Dismiss(false);
            return false;
        }
        int session = _session;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (session != _session || !IsVisible) return;
            _opening = false;
            nint active = DesktopInterop.GetForegroundWindow();
            if (active != 0 && active != _handle) { Dismiss(false); return; }
            SourceBox.Focus();
        }));
        return true;
    }

    internal async Task ShowCardAsync(string? initialText = null, System.Drawing.Point? anchor = null, bool activate = false)
    {
        _idle?.Interrupt();
        int session = ++_session;
        nint foreground = activate ? DesktopInterop.GetForegroundWindow() : 0;
        bool reverseExit = _closingAnim && IsVisible && _anchor == anchor;
        _opening = activate;
        _closingAnim = false;
        _pendingConfirm = false;
        _translation?.Cancel();
        _translation = null;
        _copy?.Cancel();
        CancelPriming();
        _handle = new WindowInteropHelper(this).EnsureHandle();
        if (!reverseExit) DesktopInterop.SetCloaked(_handle, true);
        try
        {
            BeginSessionMotion(reverseExit);
            ClearSessionText();
            _capturedSelection = CapturedSelection.FromRaw(initialText);
            if (_capturedSelection != null)
            {
                SeedSourceText(_capturedSelection.CoreText);
                PreviewHost.Visibility = Visibility.Visible;
                SetWorkingStatus();
            }
            _anchor = anchor;
            ConfigureCanvas(anchor);
            if (!reverseExit && _animationsEnabled())
            {
                _slide.Snap(_opensUpward ? 10 : -10);
                CardSlide.Y = _slide.Value;
            }
            Show();
            if (_canvasBounds is { } initialBounds) DesktopInterop.PlaceBounds(_handle, initialBounds);
            UpdateLayout();
            SnapCardHeight();

            if (!reverseExit && _animationsEnabled()) await PrimeTransparentFrame();
            if (session != _session || !IsVisible) return;
            if (_canvasBounds is { } bounds && DesktopInterop.BoundsOf(_handle) != bounds)
            {
                DesktopInterop.PlaceBounds(_handle, bounds);
                UpdateLayout();
                SnapCardHeight();
            }
            DesktopInterop.SetCloaked(_handle, false);
            nint active = DesktopInterop.GetForegroundWindow();
            if (activate && active != foreground && active != _handle)
            {
                HideCardImmediate();
                return;
            }
            if (activate && !ActivateForInput()) return;
            StartEntrance();
            if (_capturedSelection != null) await Translate();
        }
        finally
        {
            if (session == _session) DesktopInterop.SetCloaked(_handle, false);
        }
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

    public void Dismiss(bool restore, bool immediate = false)
    {
        _pendingConfirm = false;
        _copy?.Cancel();
        if (immediate || _priming != null || !IsVisible || !_animationsEnabled())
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
        SystemParameters.StaticPropertyChanged -= OnAnimationPreferenceChanged;
        _session++;
        _pendingConfirm = false;
        ResetMotion();
        DetachMotion();
        DesktopInterop.SetCloaked(_handle, false);
        _translation?.Cancel();
        _translation = null;
        _copy?.Cancel();
        ClearSessionText();
        base.OnClosed(e);
    }

    private void OnAnimationPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.ClientAreaAnimation) || !IsVisible || _animationsEnabled()) return;
        ApplyReducedMotion();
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
        Status.Text = "";
        _followPreviewTail = true;
    }

    private void SetPreviewTextVisible(bool visible)
    {
        PreviewBox.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ActionsRow.Margin = visible ? new Thickness(0, 6, 0, 0) : new Thickness(0);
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
            if (IsVisible) Hide();
            ResetMotion();
            ClearSessionText();
        }
        finally
        {
            DesktopInterop.SetCloaked(_handle, false);
            _hiding = false;
        }
        if (wasVisible) _idle?.WindowUseEnded();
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
        if (restore && DesktopInterop.IsExternal(_previousTarget)) DesktopInterop.Activate(_previousTarget);
        StartExit();
    }

    private void RevealPreview()
    {
        if (PreviewHost.Visibility == Visibility.Visible) return;
        PreviewHost.Visibility = Visibility.Visible;
        StartPreviewReveal();
    }

    private void OnSourceChanged(object sender, TextChangedEventArgs e)
    {
        _pendingConfirm = false;
        if (_copyForPaste) _copy?.Cancel();
        if (Hint != null) Hint.Visibility = SourceBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_translatedSource == null || _translation != null || PreviewHost.Visibility != Visibility.Visible) return;
        if (string.IsNullOrWhiteSpace(SourceBox.Text))
            SetStatus("输入原文 · Enter 翻译", StatusTone.Neutral);
        else
            SetCompletedStatus();
    }

    private void SetCompletedStatus()
    {
        if (SourceMatchesTranslation)
            SetStatus(DesktopInterop.CanPasteTo(_previousTarget) ? "就绪 · Enter 粘贴" : "就绪 · Enter 复制", StatusTone.Ready);
        else
            SetStatus("原文已修改 · Enter 重译", StatusTone.Neutral);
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
        SetWorkingStatus();
        RevealPreview();
        try
        {
            await StreamPreviewAsync(_config(), sourceText, request);
            if (session != _session || _closingAnim || _translation != request || request.IsCancellationRequested) return;
            _translatedSource = sourceText;
            SetCompletedStatus();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (OperationCanceledException) { if (session == _session && !_closingAnim && _translation == request) SetStatus("请求超时，请重试。", StatusTone.Error); }
        catch (InvalidDataException e) { if (session == _session && !_closingAnim && _translation == request) SetStatus(e.Message, StatusTone.Error); }
        catch (Exception e) when (e is HttpRequestException or IOException or FormatException or ArgumentException)
        {
            if (session == _session && !_closingAnim && _translation == request) SetStatus("连接失败，请检查网络和 API 设置。", StatusTone.Error);
        }
        finally
        {
            if (_translation == request)
            {
                _translation = null;
                _inFlightSource = null;
                CopyButton.IsEnabled = HasReadyTranslation;
            }
        }
    }

    private async Task StreamPreviewAsync(AppConfig config, string source, CancellationTokenSource request)
    {
        var pending = new StringBuilder();
        void Flush(object? sender, EventArgs e)
        {
            if (_translation != request || request.IsCancellationRequested) return;
            string batch;
            lock (pending)
            {
                if (pending.Length == 0) return;
                batch = pending.ToString();
                pending.Clear();
            }
            if (PreviewBox.Visibility != Visibility.Visible) SetPreviewTextVisible(true);
            PreviewBox.AppendText(batch);
            if (_followPreviewTail) RequestMotion();
        }

        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(22), DispatcherPriority.Background, Flush, Dispatcher);
        try
        {
            await Task.Run(async () =>
            {
                await foreach (string chunk in _client.TranslateAsync(config, source, request.Token).ConfigureAwait(false))
                    lock (pending) pending.Append(chunk);
            }, request.Token);
        }
        finally
        {
            timer.Stop();
            Flush(null, EventArgs.Empty);
        }
    }

    private void SetWorkingStatus() => SetStatus("翻译中…", StatusTone.Working);

    private void SetStatus(string message, StatusTone tone = StatusTone.Neutral)
    {
        Status.Text = message;
        Status.SetResourceReference(TextBlock.ForegroundProperty, tone == StatusTone.Error ? "ErrorInk" : "Muted");
        SetStatusTone(tone);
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
            if (!paste) { SetStatus("已复制到剪贴板", StatusTone.Ready); return; }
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
                SetStatus("剪贴板正忙，请重试。", StatusTone.Error);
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
