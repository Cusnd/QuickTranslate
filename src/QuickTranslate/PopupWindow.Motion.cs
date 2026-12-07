using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QuickTranslate.Core;
using QuickTranslate.Windows;
using PixelPoint = System.Drawing.Point;

namespace QuickTranslate;

internal partial class PopupWindow
{
    private const double CardWidth = 384;
    private const double EntranceOpacity = .25;
    private const double MinimumPreviewHeight = 22;
    public const double PreviewHeightLimit = 136;
    private static double PopupCanvasWidth => CardWidth + ShadowNineSlice.Gutter.Left + ShadowNineSlice.Gutter.Right;
    // WPF boxes scalar dependency properties; the compositor ultimately draws eight-bit alpha.
    private static readonly object[] AlphaValues = CreateAlphaValues();
    private readonly SolidColorBrush _cursorAccent = new();
    private SolidColorBrush _themeAccent = null!;
    private readonly SpringValue _slide = new(480, 43.8), _height = new(460, 42.9), _previewSlide = new(460, 42.9), _radius = new(460, 42.9);
    private readonly Fade _opacity = new(), _previewOpacity = new(), _cueOpacity = new(), _shimmerOpacity = new();
    private readonly BrushFade _dotColor, _dotHalo, _leadColor, _leadHalo, _sourceInk;
    private PillButtonFeedback[] _buttons = [];
    private EnterCueFeedback? _cueFeedback;
    private ScrollViewer? _previewScroll;
    private System.Drawing.Rectangle? _canvasBounds;
    private TimeSpan _lastRendering = TimeSpan.MinValue;
    private long _lastTick;
    private bool _subscribed, _preparing, _placing, _opensUpward, _followPreviewTail = true, _sourceDimmed, _cueWanted = true;
    private StatusTone _tone = StatusTone.Neutral, _leadTone = StatusTone.Neutral;
    private Visibility _hiddenCueLayout = Visibility.Hidden;
    private DispatcherOperation? _cursorLayout;
    private bool _awaitingCursorLayout, _cursorInView;
    private DispatcherTimer? _streamingTimer;
    private long _lastStreamingTick;
    private static readonly long StreamingPeriod = (Stopwatch.Frequency + 29) / 30;
    private double _requestedOffset = double.NaN;
    private Rect _tailInContent = Rect.Empty;
    private double _pulseTime, _shimmerTime, _cursorTime;

    internal bool IsMotionRunning => _subscribed || _streamingTimer?.IsEnabled == true;
    internal bool IsDecorating => _streamingTimer?.IsEnabled == true && NeedsDecoration;

    private double TargetRadius => PreviewHost.Visibility == Visibility.Visible
        ? ShadowNineSlice.ExpandedRadius
        : ShadowNineSlice.CompactRadius;

    private void InitializeMotion()
    {
        CardShell.SetTheme(ThemeManager.IsLight);
        CardRim.SetTheme(ThemeManager.IsLight);
        RefreshShimmerBrush();
        _cueFeedback = new EnterCueFeedback(EnterCueButton, RequestMotion);
        DividerHost.SizeChanged += (_, args) => ShimmerBar.Width = args.NewSize.Width * .42;
        ActionsRow.SizeChanged += OnAvailableSizeChanged;
        ResultWrap.IsVisibleChanged += (_, _) => UpdateAvailableHeights();
        PreviewHost.IsVisibleChanged += (_, args) =>
        {
            if ((bool)args.NewValue && _buttons.Length == 0)
            {
                _buttons = [new PillButtonFeedback(RetryButton, RequestMotion), new PillButtonFeedback(CopyButton, RequestMotion)];
                foreach (var button in _buttons) button.RefreshTheme();
            }
            UpdateAvailableHeights();
        };
        PreviewBox.TextChanged += OnPreviewChanged;
        PreviewBox.SizeChanged += (_, _) => InvalidateCursorGeometry();
        PreviewBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(PreviewScrolled));
        DpiChanged += (_, _) =>
        {
            InvalidateCursorGeometry();
            if (_placing || _preparing || !IsVisible || _anchor == null) return;
            int session = _session;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (session != _session || !IsVisible) return;
                ConfigureCanvas(_anchor);
                UpdateLayout();
                SnapCardHeight();
            }));
        };
    }

    private void DetachMotion()
    {
        CancelCursorLayout();
        foreach (var button in _buttons) button.Detach();
        _cueFeedback?.Detach();
    }

    internal void ApplyTheme(bool isLight)
    {
        CardShell.SetTheme(isLight);
        CardRim.SetTheme(isLight);
        RefreshShimmerBrush();
        foreach (var button in _buttons) button.RefreshTheme();
        _cueFeedback?.RefreshTheme();
        _dotColor.Set(StatusBrush(_tone), snap: true);
        _dotHalo.Set(StatusHaloBrush(_tone), snap: true);
        _leadColor.Set(LeadBrush(_leadTone), snap: true);
        _leadHalo.Set(StatusHaloBrush(_leadTone), snap: true);
        _sourceInk.Set(SourceInkBrush(_sourceDimmed), snap: true);
        SetCursorBrush(_cursorInView && !SnapFeedback);
    }

    private void RefreshShimmerBrush()
    {
        _themeAccent = (SolidColorBrush)FindResource("Accent");
        var accent = _themeAccent.Color;
        _cursorAccent.Color = accent;
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0, accent.R, accent.G, accent.B), 0),
            new(accent, .5),
            new(Color.FromArgb(0, accent.R, accent.G, accent.B), 1)
        }, new Point(0, .5), new Point(1, .5));
        brush.Freeze();
        ShimmerBar.Fill = brush;
    }

    private double MaximumContentHeight(double stageWidth)
    {
        ActionsRow.Measure(new Size(Math.Max(1, stageWidth), double.PositiveInfinity));
        double source = SourceBox.MaxHeight + SourceRow.Padding.Top + SourceRow.Padding.Bottom;
        double divider = DividerHost.Height;
        // The preview viewport has an explicit DIP cap and may end partway through its last line.
        double result = ResultWrap.Padding.Top + ResultWrap.Padding.Bottom + PreviewHeightLimit;
        double actions = Math.Max(ActionsRow.DesiredSize.Height,
            Math.Ceiling(3 * Status.FontSize) + ActionsRow.Margin.Top + ActionsRow.Margin.Bottom);
        return source + divider + result + actions;
    }

    private void OnAvailableSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateAvailableHeights();
        if (sender == CardStage && IsVisible && !_preparing && !_placing) DrawCardFrame();
    }

    private void UpdateAvailableHeights()
    {
        double dpi = VisualTreeHelper.GetDpi(CardStage).DpiScaleY;
        // Fractional-DPI layout can round each child independently. Reserve whole pixels for chrome.
        double CeilingToPixel(double dips) => Math.Ceiling(dips * dpi - 1e-8) / dpi;
        double FloorToPixel(double dips) => Math.Floor(dips * dpi + 1e-8) / dpi;

        double room = Math.Max(0, CardStage.ActualHeight);
        double actionsHeight = Math.Max(ActionsRow.DesiredSize.Height, RetryButton.Height + ActionsRow.Margin.Top + ActionsRow.Margin.Bottom);
        double footerHeight = CeilingToPixel(actionsHeight) + CeilingToPixel(DividerHost.Height);
        double resultPadding = CeilingToPixel(ResultWrap.Padding.Top) + CeilingToPixel(ResultWrap.Padding.Bottom);
        double reserved = PreviewHost.Visibility == Visibility.Visible ? footerHeight : 0;
        if (ResultWrap.Visibility == Visibility.Visible) reserved += resultPadding + CeilingToPixel(MinimumPreviewHeight);
        double singleLineSource = SourceRow.Padding.Top + SourceRow.Padding.Bottom + SourceEditor.MinHeight;
        SourceRow.MaxHeight = Math.Max(Math.Min(room, singleLineSource), FloorToPixel(room - reserved));
        double previewRoom = Math.Max(0, room - SourceRow.ActualHeight);
        PreviewHost.MaxHeight = previewRoom;
        double availableForText = previewRoom - footerHeight - resultPadding;
        PreviewBox.MaxHeight = Math.Clamp(FloorToPixel(availableForText), MinimumPreviewHeight, PreviewHeightLimit);
    }

    private void ConfigureCanvas(PixelPoint? anchor)
    {
        var gutter = ShadowNineSlice.Gutter;
        _placing = true;
        try
        {
            if (anchor is not { } p)
            {
                _canvasBounds = null;
                SetDirection(false);
                CardStage.Margin = gutter;
                Width = PopupCanvasWidth;
                Height = Math.Ceiling(MaximumContentHeight(Math.Max(1, Width - gutter.Left - gutter.Right))
                    + gutter.Top + gutter.Bottom);
                return;
            }
            var work = DesktopInterop.WorkAreaAt(p);
            double dpi = DesktopInterop.ScaleAt(p);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                double width = Math.Min(CardWidth, work.Width / dpi);
                double height = MaximumContentHeight(Math.Max(1, width));
                var maximum = new System.Drawing.Size((int)Math.Ceiling(width * dpi), (int)Math.Ceiling(height * dpi));
                int Pixels(double dips) => (int)Math.Round(dips * dpi);
                var placement = PopupBoundsCalculator.PlaceCardCanvas(p, work, maximum, Pixels(12),
                    Pixels(gutter.Left), Pixels(gutter.Top), Pixels(gutter.Right), Pixels(gutter.Bottom));
                SetDirection(placement.OpensUpward);
                var canvas = placement.CanvasBounds;
                var body = placement.BodyBounds;
                CardStage.Margin = new Thickness((body.Left - canvas.Left) / dpi, (body.Top - canvas.Top) / dpi,
                    (canvas.Right - body.Right) / dpi, (canvas.Bottom - body.Bottom) / dpi);
                _canvasBounds = canvas;
                // Set the native rectangle atomically. WPF receives its logical size via WM_SIZE.
                DesktopInterop.PlaceBounds(_handle, canvas);
                double actualDpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                if (Math.Abs(actualDpi - dpi) < .001 && DesktopInterop.BoundsOf(_handle) == canvas) break;
                dpi = actualDpi;
            }
        }
        finally { _placing = false; }
    }

    private void SetDirection(bool up)
    {
        _opensUpward = up;
        CardLayout.VerticalAlignment = up ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        Grid.SetRow(SourceRow, up ? 1 : 0);
        Grid.SetRow(PreviewHost, up ? 0 : 1);
        Grid.SetRow(DividerHost, up ? 1 : 0);
        Grid.SetRow(PreviewBody, up ? 0 : 1);
    }

    private void BeginSessionMotion(bool reverseExit)
    {
        _preparing = true;
        _tone = StatusTone.Neutral;
        _pulseTime = 0;
        _shimmerTime = 0;
        _cursorTime = 0;
        StatusIndicator.PulseOpacity = LeadIndicator.PulseOpacity = 1;
        _shimmerOpacity.Snap(0);
        ShimmerBar.Opacity = 0;
        _previewSlide.Snap(0);
        PreviewSlide.Y = 0;
        _previewOpacity.Snap(1);
        PreviewPanel.Opacity = 1;
        if (!reverseExit)
        {
            _opacity.Snap(0);
            CardRoot.Opacity = 0;
            _slide.Snap(0);
        }
        StopClock();
    }

    private void PrepareEntrance(bool reverseExit)
    {
        _preparing = false;
        _slide.Stiffness = 480;
        _slide.Damping = 43.8;
        if (!_animationsEnabled()) { SnapMotion(); return; }
        if (!reverseExit)
        {
            _slide.Snap(_opensUpward ? 10 : -10);
            CardRoot.Opacity = EntranceOpacity;
        }
        _slide.Target = 0;
        CardSlide.Y = _slide.Value;
        _opacity.Start(CardRoot.Opacity, 1, .115);
    }

    private void StartExit()
    {
        _preparing = false;
        _slide.Stiffness = 720;
        _slide.Damping = 53.7;
        _slide.Target = _opensUpward ? 7 : -7;
        _opacity.Start(CardRoot.Opacity, 0, .130);
        RequestMotion();
    }

    private void StartPreviewReveal()
    {
        if (_preparing) return;
        _radius.Target = ShadowNineSlice.ExpandedRadius;
        _previewSlide.Snap(_opensUpward ? 8 : -8);
        _previewSlide.Target = 0;
        _previewOpacity.Start(0, 1, .140);
        PreviewSlide.Y = _previewSlide.Value;
        PreviewPanel.Opacity = 0;
        RequestMotion();
    }

    private void SetEnterCueVisible(bool visible, bool snap)
    {
        if (visible == _cueWanted && !snap) return;
        _cueWanted = visible;
        if (!visible)
            _hiddenCueLayout = CanReleaseCueWidth() ? Visibility.Collapsed : Visibility.Hidden;
        if (snap || _preparing || !_animationsEnabled())
        {
            _cueOpacity.Snap(visible ? 1 : 0);
            ApplyEnterCueVisual(visible ? 1 : 0);
            EnterCueButton.Visibility = visible ? Visibility.Visible : _hiddenCueLayout;
            EnterCueButton.IsHitTestVisible = visible;
            return;
        }
        if (visible)
        {
            EnterCueButton.Visibility = Visibility.Visible;
            EnterCueButton.IsHitTestVisible = true;
            _cueOpacity.Start(EnterCueButton.Opacity, 1, .140);
        }
        else
        {
            EnterCueButton.IsHitTestVisible = false;
            _cueOpacity.Start(EnterCueButton.Opacity, 0, .115);
        }
        RequestMotion();
    }

    private bool CanReleaseCueWidth()
    {
        if (_preparing && _capturedSelection != null) return true;
        if (!SourceBox.IsMeasureValid || !SourceBox.IsArrangeValid) return false;
        int visualLines = SourceBox.LineCount;
        if (visualLines < 1) return false;
        int hardLines = 1;
        var source = SourceBox.Text.AsSpan();
        for (int i = 0; i < source.Length && hardLines < visualLines; i++)
        {
            if (source[i] == '\r' || (source[i] == '\n' && (i == 0 || source[i - 1] != '\r'))) hardLines++;
        }
        return hardLines == visualLines;
    }

    private void ReleaseCueWidthOnEdit()
    {
        if (_cueWanted || _preparing || _hiding || _hiddenCueLayout != Visibility.Hidden) return;
        _hiddenCueLayout = Visibility.Collapsed;
        if (EnterCueButton.Visibility == Visibility.Hidden)
            EnterCueButton.Visibility = Visibility.Collapsed;
    }

    private void ApplyEnterCueVisual(double opacity)
    {
        EnterCueButton.Opacity = opacity;
        double scale = .92 + .08 * opacity;
        EnterCueScale.ScaleX = scale;
        EnterCueScale.ScaleY = scale;
        if (!_cueWanted && opacity <= .01) EnterCueButton.Visibility = _hiddenCueLayout;
    }

    internal TextBlock EnterCueLabel => EnterCueActiveText.Visibility == Visibility.Visible ? EnterCueActiveText : EnterCueIdleText;

    private void UpdateEnterCueContent(bool hasText, bool snap)
    {
        if (EnterCueIdleText != null && EnterCueActiveText != null)
        {
            var idleVis = hasText ? Visibility.Collapsed : Visibility.Visible;
            var activeVis = hasText ? Visibility.Visible : Visibility.Collapsed;
            if (EnterCueIdleText.Visibility != idleVis)
            {
                EnterCueIdleText.Visibility = idleVis;
                EnterCueActiveText.Visibility = activeVis;
                AutomationProperties.SetName(EnterCueButton, hasText ? "翻译" : "按 Enter 翻译");
            }
        }
        _cueFeedback?.SetActive(hasText, snap || _preparing || !_animationsEnabled());
    }

    private void SetSourceDimmed(bool dimmed, bool snap)
    {
        _sourceDimmed = dimmed;
        if (_sourceInk.Set(SourceInkBrush(dimmed), snap || SnapFeedback)) RequestMotion();
    }

    private bool SnapFeedback => _preparing || _hiding || !IsVisible || !_animationsEnabled();

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsVisible || _preparing || _placing || _hiding) return;
        RetargetCardHeight();
    }

    private void RetargetCardHeight()
    {
        if (_height.Target == CardLayout.ActualHeight && _radius.Target == TargetRadius) return;
        _height.Target = CardLayout.ActualHeight;
        _radius.Target = TargetRadius;
        RequestMotion();
    }

    private void SnapCardHeight()
    {
        _height.Snap(CardLayout.ActualHeight);
        _radius.Snap(TargetRadius);
        DrawCardFrame();
    }

    private void DrawCardFrame()
    {
        double w = CardStage.ActualWidth, h = Math.Clamp(_height.Value, 0, CardStage.ActualHeight);
        double y = _opensUpward ? CardStage.ActualHeight - h : 0;
        double r = Math.Clamp(_radius.Value, 0, Math.Min(w, h) * .5);
        var clip = new Rect(.5, y + .5, Math.Max(0, w - 1), Math.Max(0, h - 1));
        double clipRadius = Math.Max(0, r - .5);
        if (ContentClip.Rect != clip) ContentClip.Rect = clip;
        if (Math.Abs(ContentClip.RadiusX - clipRadius) > .001)
        {
            ContentClip.RadiusX = clipRadius;
            ContentClip.RadiusY = clipRadius;
        }
        var offset = VisualTreeHelper.GetOffset(CardStage);
        var card = new Rect(offset.X, offset.Y + y, w, h);
        CardShell.SetCard(card, r);
        CardRim.SetCard(card, r);
    }

    private void PreviewScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroller || scroller.TemplatedParent != PreviewBox
            && scroller != PreviewBox.Template?.FindName("PART_ContentHost", PreviewBox)) return;
        if (_previewScroll != scroller || e.ViewportWidthChange != 0 || e.ExtentWidthChange != 0 ||
            e.ExtentHeightChange != 0) _tailInContent = Rect.Empty;
        _previewScroll = scroller;
        _requestedOffset = double.NaN;
        if (CanShowStreamingCursor && !_tailInContent.IsEmpty)
            PlaceStreamingCursor();
        else InvalidateStreamingCursor();
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
        {
            if (e.VerticalChange < 0) _followPreviewTail = false;
            if (e.VerticalChange != 0 && scroller.ScrollableHeight - e.VerticalOffset <= 1) _followPreviewTail = true;
        }
        if (NeedsScroll && !_subscribed && !_preparing && !_hiding && IsVisible)
        {
            if (_animationsEnabled()) StartStreamingTimer();
            else ScrollTail(0, true);
        }
    }

    // The text view can round its final offset just below ScrollableHeight at fractional DPI.
    private bool NeedsScroll => _followPreviewTail && PreviewHost.Visibility == Visibility.Visible &&
        _previewScroll != null && _previewScroll.ScrollableHeight - _previewScroll.VerticalOffset > 1 &&
        _requestedOffset != _previewScroll.ScrollableHeight;

    private void ScrollTail(double dt, bool snap)
    {
        if (!NeedsScroll) return;
        var scroll = _previewScroll!;
        double from = scroll.VerticalOffset, end = scroll.ScrollableHeight;
        double next = snap || end - from <= 2 ? end : Math.Max(from + 1, SpringMotion.Damp(from, end, 22, dt));
        if (next == _requestedOffset) return;
        _requestedOffset = next;
        scroll.ScrollToVerticalOffset(next);
    }

    private void SetStatusTone(StatusTone tone)
    {
        if (tone != _tone) _pulseTime = 0;
        _tone = tone;
        bool instant = SnapFeedback;
        bool changed = _dotColor.Set(StatusBrush(tone), instant) | _dotHalo.Set(StatusHaloBrush(tone), instant);
        if (tone != StatusTone.Working)
        {
            StatusIndicator.PulseOpacity = 1;
            if (instant)
            {
                _shimmerOpacity.Snap(0);
                ShimmerBar.Opacity = 0;
            }
            else
                changed |= _shimmerOpacity.Retarget(ShimmerBar.Opacity, 0, .140);
        }
        else if (!instant)
        {
            changed |= _shimmerOpacity.Retarget(ShimmerBar.Opacity, .92, .160);
        }
        if (changed) RequestMotion();
    }

    private void UpdateLeadState()
    {
        bool working = _translation != null || (_preparing && _capturedSelection != null && _tone == StatusTone.Working);
        _leadTone = working ? StatusTone.Working :
            HasReadyTranslation && SourceMatchesTranslation ? StatusTone.Ready : StatusTone.Neutral;
        bool snap = SnapFeedback;
        bool changed = _leadColor.Set(LeadBrush(_leadTone), snap) | _leadHalo.Set(StatusHaloBrush(_leadTone), snap);
        if (_leadTone != StatusTone.Working) LeadIndicator.PulseOpacity = 1;
        if (!CanShowStreamingCursor) HideStreamingCursor();
        if (changed) RequestMotion();
    }

    private void ResumeWorkingMotion()
    {
        if (_closingAnim || _translation == null || _tone != StatusTone.Working) return;
        SetStatusTone(StatusTone.Working);
        UpdateLeadState();
        if (_cursorInView) SetCursorBrush(animate: true);
        InvalidateStreamingCursor();
        RequestMotion();
    }

    private bool CanShowStreamingCursor => _translation != null && !_closingAnim && IsVisible &&
        PreviewBox.Visibility == Visibility.Visible && PreviewLength > 0;

    private void HideStreamingCursor()
    {
        CancelCursorLayout();
        _cursorInView = false;
        SetCursorBrush(animate: false);
        if (StreamingCursor.Visibility != Visibility.Collapsed) StreamingCursor.Visibility = Visibility.Collapsed;
    }

    private void InvalidateStreamingCursor()
    {
        if (!CanShowStreamingCursor) { HideStreamingCursor(); return; }
        if (!_awaitingCursorLayout)
        {
            _awaitingCursorLayout = true;
            PreviewBox.LayoutUpdated += OnCursorLayoutUpdated;
            _cursorLayout = Dispatcher.InvokeAsync(PositionStreamingCursor, DispatcherPriority.Loaded);
        }
    }

    private void InvalidateCursorGeometry()
    {
        _tailInContent = Rect.Empty;
        InvalidateStreamingCursor();
    }

    private void CancelCursorLayout()
    {
        _cursorLayout?.Abort();
        _cursorLayout = null;
        if (_awaitingCursorLayout) PreviewBox.LayoutUpdated -= OnCursorLayoutUpdated;
        _awaitingCursorLayout = false;
    }

    private void OnCursorLayoutUpdated(object? sender, EventArgs e)
    {
        if (!PreviewBox.IsArrangeValid || !PreviewBox.IsMeasureValid) return;
        PositionStreamingCursor();
    }

    private void PositionStreamingCursor()
    {
        if (!CanShowStreamingCursor) { HideStreamingCursor(); return; }
        if (!PreviewBox.IsArrangeValid || !PreviewBox.IsMeasureValid)
            return;
        CancelCursorLayout();
        // Scrolling translates the line box without changing its position in the text.
        if (_tailInContent.IsEmpty)
        {
            _tailInContent = PreviewBox.GetRectFromCharacterIndex(PreviewLength, trailingEdge: true);
            if (!_tailInContent.IsEmpty) _tailInContent.Offset(PreviewBox.HorizontalOffset, PreviewBox.VerticalOffset);
        }
        PlaceStreamingCursor();
    }

    private void PlaceStreamingCursor()
    {
        Rect tail = _tailInContent;
        if (!tail.IsEmpty) tail.Offset(-PreviewBox.HorizontalOffset, -PreviewBox.VerticalOffset);
        _cursorInView = !tail.IsEmpty && tail.Bottom > 0 && tail.Top < PreviewBox.ActualHeight;
        if (!_cursorInView) { HideStreamingCursor(); return; }
        // WPF can report trailing spaces past the wrapping boundary. Keep the cursor out of the scrollbar gutter.
        CursorTranslate.X = Math.Clamp(tail.X + 2, 0, Math.Max(0, PreviewBox.ActualWidth - PreviewBox.Padding.Right));
        // English glyphs sit slightly below the center of the WPF line box.
        CursorTranslate.Y = tail.Top + (tail.Height - StreamingCursor.Height) * .5 + 2;
        if (StreamingCursor.Visibility != Visibility.Visible)
        {
            _cursorTime = 0;
            SetCursorBrush(!SnapFeedback);
            StreamingCursor.Visibility = Visibility.Visible;
        }
    }

    private void SetCursorBrush(bool animate)
    {
        var brush = animate ? _cursorAccent : _themeAccent;
        if (StreamingCursor.Fill != brush) StreamingCursor.Fill = brush;
        double opacity = animate || !_cursorInView ? 1 : .9;
        if (StreamingCursor.Opacity != opacity) StreamingCursor.Opacity = opacity;
    }

    private static object[] CreateAlphaValues()
    {
        var values = new object[256];
        for (int i = 0; i < values.Length; i++) values[i] = i / 255d;
        return values;
    }

    private static void SetBrushOpacity(SolidColorBrush brush, double opacity) =>
        brush.SetValue(Brush.OpacityProperty, AlphaValues[(int)Math.Round(opacity * 255)]);

    private SolidColorBrush StatusBrush(StatusTone tone) => (SolidColorBrush)FindResource(tone switch
    {
        StatusTone.Working => "Accent", StatusTone.Ready => "ReadyDot", StatusTone.Error => "ErrorInk", _ => "Muted"
    });

    private SolidColorBrush LeadBrush(StatusTone tone) => (SolidColorBrush)FindResource(tone switch
    {
        StatusTone.Working => "Accent", StatusTone.Ready => "ReadyDot", StatusTone.Error => "ErrorInk", _ => "LeadDotIdle"
    });

    private SolidColorBrush StatusHaloBrush(StatusTone tone) => (SolidColorBrush)FindResource(tone switch
    {
        StatusTone.Working => "AccentSoft", StatusTone.Ready => "ReadySoft", StatusTone.Error => "ErrorSoft", _ => "TransparentBrush"
    });

    private SolidColorBrush SourceInkBrush(bool dimmed) => (SolidColorBrush)FindResource(dimmed ? "SourceReadyInk" : "Ink");

    private void StartClock()
    {
        if (_subscribed) return;
        _streamingTimer?.Stop();
        _subscribed = true;
        _lastTick = Stopwatch.GetTimestamp();
        _lastRendering = TimeSpan.MinValue;
        CompositionTarget.Rendering += RenderMotion;
    }

    private void StopClock()
    {
        _streamingTimer?.Stop();
        if (!_subscribed) return;
        CompositionTarget.Rendering -= RenderMotion;
        _subscribed = false;
    }

    private void RequestMotion()
    {
        if (_preparing || _hiding || !IsVisible) return;
        if (_animationsEnabled()) StartClock();
        else SnapMotion();
    }

    private void RenderMotion(object? sender, EventArgs e)
    {
        var rendering = ((RenderingEventArgs)e).RenderingTime;
        if (rendering == _lastRendering) return;
        _lastRendering = rendering;
        if (_preparing) return;
        if (!_animationsEnabled()) { SnapMotion(); return; }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lastTick) / (double)Stopwatch.Frequency, 0, .05);
        _lastTick = now;
        _slide.Step(dt);
        _previewSlide.Step(dt);
        double previousHeight = _height.Value, previousRadius = _radius.Value;
        _height.Step(dt, monotonic: true);
        _radius.Step(dt, monotonic: true);
        if (CardSlide.Y != _slide.Value) CardSlide.Y = _slide.Value;
        if (PreviewSlide.Y != _previewSlide.Value) PreviewSlide.Y = _previewSlide.Value;
        double opacity = _opacity.Step(dt), previewOpacity = _previewOpacity.Step(dt);
        if (CardRoot.Opacity != opacity) CardRoot.Opacity = opacity;
        if (PreviewPanel.Opacity != previewOpacity) PreviewPanel.Opacity = previewOpacity;
        if (!_cueOpacity.Done || (EnterCueButton.Visibility == Visibility.Visible && !_cueWanted))
            ApplyEnterCueVisual(_cueOpacity.Step(dt));
        if (_height.Value != previousHeight || _radius.Value != previousRadius) DrawCardFrame();
        if (_closingAnim && CardRoot.Opacity <= .005) { HideCardImmediate(); return; }

        bool colorsMoving = _dotColor.Step(dt) | _dotHalo.Step(dt) | _leadColor.Step(dt) | _leadHalo.Step(dt) | _sourceInk.Step(dt);
        if (_cueFeedback != null) colorsMoving |= _cueFeedback.Step(dt);
        foreach (var button in _buttons) colorsMoving |= button.Step(dt);

        UpdateStreamingVisuals(now);
        double shimmerAlpha = _shimmerOpacity.Step(dt);
        if (ShimmerBar.Opacity != shimmerAlpha) ShimmerBar.Opacity = shimmerAlpha;

        if (!colorsMoving && _opacity.Done && _previewOpacity.Done &&
            _cueOpacity.Done && _shimmerOpacity.Done &&
            _slide.IsSettled() && _previewSlide.IsSettled() && _height.IsSettled() && _radius.IsSettled())
        {
            StopClock();
            if (NeedsDecoration || NeedsScroll) StartStreamingTimer();
        }
    }

    private bool NeedsDecoration => (_tone == StatusTone.Working || _leadTone == StatusTone.Working) &&
        PreviewHost.Visibility == Visibility.Visible && !_closingAnim;

    private void StartStreamingTimer()
    {
        if (_streamingTimer == null)
        {
            _streamingTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            _streamingTimer.Tick += OnStreamingTick;
        }
        if (_streamingTimer.IsEnabled) return;
        SetStreamingInterval();
        _streamingTimer.Start();
    }

    private void SetStreamingInterval()
    {
        // DispatcherTimer truncates to integral milliseconds. Round up to avoid spinning early.
        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), _lastStreamingTick + StreamingPeriod);
        _streamingTimer!.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
    }

    private void OnStreamingTick(object? sender, EventArgs e)
    {
        UpdateStreamingVisuals(Stopwatch.GetTimestamp());
        if (NeedsDecoration || NeedsScroll) SetStreamingInterval();
        else _streamingTimer!.Stop();
    }

    private void UpdateStreamingVisuals(long now)
    {
        // Both clock sources share the last write time, including the frame on which they switch.
        if (now - _lastStreamingTick < StreamingPeriod) return;
        double dt = Math.Min(Stopwatch.GetElapsedTime(_lastStreamingTick, now).TotalSeconds, .05);
        _lastStreamingTick = now;
        ScrollTail(dt, false);
        if (!NeedsDecoration) return;
        _pulseTime = (_pulseTime + dt) % 1.3;
        double breath = Math.Round((.66 + .34 * Math.Cos(2 * Math.PI * _pulseTime / 1.3)) * 255) / 255;
        if (_tone == StatusTone.Working) StatusIndicator.PulseOpacity = breath;
        if (_leadTone == StatusTone.Working) LeadIndicator.PulseOpacity = breath;

        _shimmerTime = (_shimmerTime + dt) % 1.25;
        double t = _shimmerTime / 1.25;
        double eased = t < .5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) * .5;
        double span = Math.Max(1, DividerHost.ActualWidth);
        double barW = ShimmerBar.Width;
        ShimmerSlide.X = -barW + eased * (span + barW);

        if (_cursorInView)
        {
            _cursorTime = (_cursorTime + dt) % .9;
            SetBrushOpacity(_cursorAccent, .525 + .375 * Math.Cos(2 * Math.PI * _cursorTime / .9));
        }
    }

    private void SnapMotion()
    {
        StopClock();
        if (_closingAnim) { HideCardImmediate(); return; }
        _slide.Snap(0);
        _previewSlide.Snap(0);
        _opacity.Snap(1);
        _previewOpacity.Snap(1);
        _cueOpacity.Snap(_cueWanted ? 1 : 0);
        _shimmerOpacity.Snap(0);
        CardSlide.Y = PreviewSlide.Y = 0;
        CardRoot.Opacity = PreviewPanel.Opacity = 1;
        StatusIndicator.PulseOpacity = LeadIndicator.PulseOpacity = 1;
        ShimmerBar.Opacity = 0;
        ApplyEnterCueVisual(_cueWanted ? 1 : 0);
        EnterCueButton.Visibility = _cueWanted ? Visibility.Visible : _hiddenCueLayout;
        EnterCueButton.IsHitTestVisible = _cueWanted;
        SnapCardHeight();
        _dotColor.Set(StatusBrush(_tone), snap: true);
        _dotHalo.Finish();
        _leadColor.Set(LeadBrush(_leadTone), snap: true);
        _leadHalo.Finish();
        _sourceInk.Finish();
        _cueFeedback?.Finish();
        foreach (var button in _buttons) button.Finish();
        ScrollTail(0, true);
        SetCursorBrush(animate: false);
    }

    private void ResetMotion()
    {
        _preparing = false;
        StopClock();
        _tone = StatusTone.Neutral;
        _leadTone = StatusTone.Neutral;
        _sourceDimmed = false;
        _cueWanted = true;
        _pulseTime = 0;
        _shimmerTime = 0;
        _slide.Snap(0);
        _previewSlide.Snap(0);
        _radius.Snap(ShadowNineSlice.CompactRadius);
        _opacity.Snap(0);
        _previewOpacity.Snap(1);
        _cueOpacity.Snap(1);
        _shimmerOpacity.Snap(0);
        CardRoot.Opacity = 0;
        CardSlide.Y = PreviewSlide.Y = 0;
        PreviewPanel.Opacity = 1;
        StatusIndicator.PulseOpacity = LeadIndicator.PulseOpacity = 1;
        ShimmerBar.Opacity = 0;
        HideStreamingCursor();
        _cueFeedback?.Finish();
        foreach (var button in _buttons) button.Finish();
        ApplyEnterCueVisual(1);
    }

    private sealed class Fade
    {
        private double _from, _target, _elapsed, _duration;
        public bool Done => _elapsed >= _duration;
        public void Start(double from, double target, double seconds)
        { _from = from; _target = target; _duration = seconds; _elapsed = 0; }
        public bool Retarget(double from, double target, double seconds)
        {
            if (_target == target) return false;
            if (from == target) { Snap(target); return false; }
            Start(from, target, seconds);
            return true;
        }
        public void Snap(double value) { _target = _from = value; _elapsed = _duration = 0; }
        public double Step(double dt)
        {
            _elapsed = Math.Min(_duration, _elapsed + dt);
            return Done ? _target : _from + (_target - _from) * SpringMotion.EaseOutCubic(_elapsed / _duration);
        }
    }

    private sealed class BrushFade
    {
        private readonly SolidColorBrush _transition = new();
        private readonly Action<SolidColorBrush> _apply;
        private readonly double _duration;
        private SolidColorBrush _target;
        private Color _from;
        private double _elapsed;

        public BrushFade(SolidColorBrush initial, double duration, Action<SolidColorBrush> apply)
        {
            _target = initial;
            _elapsed = _duration = duration;
            _apply = apply;
            _apply(initial);
        }

        public bool Set(SolidColorBrush target, bool snap)
        {
            if (_target != target)
            {
                _from = _elapsed < _duration ? _transition.Color : _target.Color;
                _target = target;
                _elapsed = 0;
                if (!snap)
                {
                    _transition.Color = _from;
                    _apply(_transition);
                    return true;
                }
            }
            if (snap) Finish();
            return false;
        }
        public void Finish()
        {
            if (_elapsed >= _duration) return;
            _elapsed = _duration;
            _apply(_target);
        }
        public bool Step(double dt)
        {
            if (_elapsed >= _duration) return false;
            if (_elapsed + dt >= _duration) { Finish(); return false; }
            _elapsed += dt;
            double t = SpringMotion.EaseOutCubic(_elapsed / _duration);
            byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * t);
            Color to = _target.Color;
            _transition.Color = Color.FromArgb(Mix(_from.A, to.A), Mix(_from.R, to.R), Mix(_from.G, to.G), Mix(_from.B, to.B));
            return true;
        }
    }

    private sealed class PillButtonFeedback
    {
        private readonly Button _button;
        private readonly Action _request;
        private readonly BrushFade _fill, _ink;
        private static readonly DependencyPropertyDescriptor Pressed =
            DependencyPropertyDescriptor.FromProperty(ButtonBase.IsPressedProperty, typeof(Button));

        public PillButtonFeedback(Button button, Action request)
        {
            _button = button;
            _request = request;
            _fill = new BrushFade(Resource("PillButtonBackground"), .12, brush => button.Background = brush);
            _ink = new BrushFade(Resource("PillButtonForeground"), .12, brush => button.Foreground = brush);
            button.MouseEnter += Changed;
            button.MouseLeave += Changed;
            Pressed.AddValueChanged(button, Changed);
        }
        private SolidColorBrush Resource(string key) => (SolidColorBrush)_button.FindResource(key);
        private bool UpdateColors(bool snap)
        {
            string fill = _button.IsPressed ? "PillButtonPressedBackground" :
                _button.IsMouseOver ? "PillButtonHoverBackground" : "PillButtonBackground";
            string ink = _button.IsMouseOver || _button.IsPressed ? "Ink" : "PillButtonForeground";
            return _fill.Set(Resource(fill), snap) | _ink.Set(Resource(ink), snap);
        }
        public void RefreshTheme() => UpdateColors(snap: true);
        private void Changed(object? sender, EventArgs e)
        {
            if (UpdateColors(snap: !_button.IsVisible)) _request();
        }
        public bool Step(double dt) => _fill.Step(dt) | _ink.Step(dt);
        public void Finish() { _fill.Finish(); _ink.Finish(); }
        public void Detach()
        {
            _button.MouseEnter -= Changed;
            _button.MouseLeave -= Changed;
            Pressed.RemoveValueChanged(_button, Changed);
        }
    }

    private sealed class EnterCueFeedback
    {
        private readonly Button _button;
        private readonly Action _request;
        private readonly BrushFade _fill, _ink;
        private bool _active;

        public EnterCueFeedback(Button button, Action request)
        {
            _button = button;
            _request = request;
            _fill = new BrushFade(Resource("CueBackground"), .14, brush => button.Background = brush);
            _ink = new BrushFade(Resource("CueForeground"), .14, brush => button.Foreground = brush);
            button.MouseEnter += Changed;
            button.MouseLeave += Changed;
        }
        private SolidColorBrush Resource(string key) => (SolidColorBrush)_button.FindResource(key);
        public void SetActive(bool active, bool snap)
        {
            if (_active == active && !snap) return;
            _active = active;
            if (UpdateColors(snap || !_button.IsVisible)) _request();
        }
        private bool UpdateColors(bool snap)
        {
            string fill = _active
                ? (_button.IsMouseOver ? "CueActiveHoverBackground" : "CueActiveBackground")
                : (_button.IsMouseOver ? "CueHoverBackground" : "CueBackground");
            string ink = _active ? "CueActiveForeground" : (_button.IsMouseOver ? "Ink" : "CueForeground");
            return _fill.Set(Resource(fill), snap) | _ink.Set(Resource(ink), snap);
        }
        public void RefreshTheme() => UpdateColors(snap: true);
        private void Changed(object? sender, EventArgs e)
        {
            if (UpdateColors(snap: !_button.IsVisible)) _request();
        }
        public bool Step(double dt) => _fill.Step(dt) | _ink.Step(dt);
        public void Finish() { _fill.Finish(); _ink.Finish(); }
        public void Detach()
        {
            _button.MouseEnter -= Changed;
            _button.MouseLeave -= Changed;
        }
    }
}

// Fade the dot and its halo together without mutating their shared palette brushes.
internal sealed class PulseIndicator : Grid
{
    public double PulseOpacity
    {
        get => VisualOpacity;
        set
        {
            if (VisualOpacity != value) VisualOpacity = value;
        }
    }
}

// The divider owns this layer's horizontal origin. Moving its visual leaves layout untouched.
internal sealed class ShimmerLayer : Decorator
{
    public double X
    {
        get => VisualOffset.X;
        set => VisualOffset = new Vector(value, VisualOffset.Y);
    }
}
