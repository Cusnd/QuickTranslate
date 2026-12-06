using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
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
    private readonly SpringValue _slide = new(480, 43.8), _height = new(460, 42.9), _previewSlide = new(460, 42.9);
    private readonly Fade _opacity = new(), _previewOpacity = new();
    private readonly BrushFade _dotColor;
    private ButtonFeedback[] _buttons = [];
    private ScrollViewer? _previewScroll;
    private System.Drawing.Rectangle? _canvasBounds;
    private TaskCompletionSource? _priming;
    private DispatcherTimer? _primeTimeout;
    private TimeSpan _lastRendering = TimeSpan.MinValue;
    private long _lastTick;
    private int _primeTicks;
    private int _leadTicks;
    private long _leadStart;
    private Task? _leadPresent;
    private bool _subscribed, _preparing, _placing, _opensUpward, _firstEntranceTick, _followPreviewTail = true;
    private StatusTone _tone = StatusTone.Neutral;
    private double _pulseTime;

    internal bool IsMotionRunning => _subscribed;

    private void InitializeMotion()
    {
        CardShell.SetTheme(ThemeManager.IsLight);
        _buttons = [new ButtonFeedback(RetryButton, RequestMotion), new ButtonFeedback(CopyButton, RequestMotion)];
        PreviewBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(PreviewScrolled));
        DpiChanged += (_, _) =>
        {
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
        foreach (var button in _buttons) button.Detach();
    }

    internal void ApplyTheme(bool isLight)
    {
        CardShell.SetTheme(isLight);
        foreach (var button in _buttons) button.RefreshTheme();
        _dotColor.Set(StatusBrush(_tone), snap: true);
    }

    private double MaximumContentHeight(double stageWidth, double scale)
    {
        var padding = CardContent.Margin;
        double innerWidth = Math.Max(1, stageWidth - padding.Left - padding.Right - PreviewPanel.Margin.Right);
        ActionsRow.Measure(new Size(innerWidth, double.PositiveInfinity));
        var metrics = new FormattedText("中Ag", System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, new Typeface(SourceBox.FontFamily, SourceBox.FontStyle, SourceBox.FontWeight,
                SourceBox.FontStretch), SourceBox.FontSize, Brushes.Black, scale);
        double lineHeight = Math.Ceiling(Math.Max(metrics.Height, SourceBox.FontFamily.LineSpacing * SourceBox.FontSize));
        double source = SourceBox.MaxLines * lineHeight + SourceBox.Padding.Top + SourceBox.Padding.Bottom;
        double divider = Divider.Height + Divider.Margin.Top + Divider.Margin.Bottom;
        double actions = Math.Max(ActionsRow.DesiredSize.Height, Math.Ceiling(3 * Status.FontSize)) + 6;
        return padding.Top + padding.Bottom + source + divider + PreviewBox.MaxHeight + actions;
    }

    private void OnAvailableSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double room = Math.Max(0, CardStage.ActualHeight - CardContent.Margin.Top - CardContent.Margin.Bottom);
        SourceRow.MaxHeight = room;
        PreviewHost.MaxHeight = Math.Max(0, room - SourceRow.ActualHeight);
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
                Height = Math.Ceiling(MaximumContentHeight(Math.Max(1, Width-gutter.Left-gutter.Right),
                    VisualTreeHelper.GetDpi(this).DpiScaleX) + gutter.Top + gutter.Bottom);
                return;
            }
            var work = DesktopInterop.WorkAreaAt(p);
            double dpi = DesktopInterop.ScaleAt(p);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                double width = Math.Min(396, work.Width / dpi);
                double height = MaximumContentHeight(Math.Max(1, width-gutter.Left-gutter.Right), dpi) + gutter.Top + gutter.Bottom;
                var maximum = new System.Drawing.Size((int)Math.Ceiling(width*dpi), (int)Math.Ceiling(height*dpi));
                var placement = PopupBoundsCalculator.PlaceCanvas(p, work, maximum, (int)Math.Round(12*dpi));
                SetDirection(placement.OpensUpward);
                _canvasBounds = placement.Bounds;
                // Set the native rectangle atomically. WPF receives its logical size via WM_SIZE.
                DesktopInterop.PlaceBounds(_handle, placement.Bounds);
                double actualDpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                if (Math.Abs(actualDpi - dpi) < .001 && DesktopInterop.BoundsOf(_handle) == placement.Bounds) break;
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
        Grid.SetRow(Divider, up ? 1 : 0);
        Grid.SetRow(PreviewBody, up ? 0 : 1);
    }

    private void BeginSessionMotion(bool reverseExit)
    {
        _leadStart = 0;
        _preparing = true;
        _tone = StatusTone.Neutral;
        _pulseTime = 0;
        StatusDot.Opacity = 1;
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

    private Task PrimeTransparentFrame()
    {
        _primeTicks = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _priming = gate;
        _primeTimeout ??= new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(120) };
        _primeTimeout.Tick -= PrimeTimedOut;
        _primeTimeout.Tick += PrimeTimedOut;
        _primeTimeout.Start();
        StartClock();
        return gate.Task;
    }

    private void PrimeTimedOut(object? sender, EventArgs e) => CancelPriming();

    private void CancelPriming()
    {
        _primeTimeout?.Stop();
        var gate = _priming;
        _priming = null;
        gate?.TrySetResult();
    }

    private void StartEntrance()
    {
        _preparing = false;
        _slide.Stiffness = 480;
        _slide.Damping = 43.8;
        if (CardRoot.Opacity == 0) _slide.Snap(_opensUpward ? 10 : -10);
        _slide.Target = 0;
        CardSlide.Y = _slide.Value;
        if (CardRoot.Opacity == 0 && _animationsEnabled())
        {
            // Expose a near-transparent first sample before starting elapsed-time motion.
            // Rendering precedes WPF's scene commit. Fence once off the input dispatcher.
            _opacity.Snap(.025);
            CardRoot.Opacity = .025;
            _leadStart = Stopwatch.GetTimestamp();
            _leadTicks = 0;
            _leadPresent = null;
        }
        else _opacity.Start(CardRoot.Opacity, 1, .115);
        _firstEntranceTick = true;
        RequestMotion();
    }

    private void StartExit()
    {
        _leadStart = 0;
        _preparing = false;
        _firstEntranceTick = false;
        _slide.Stiffness = 720;
        _slide.Damping = 53.7;
        _slide.Target = _opensUpward ? 7 : -7;
        _opacity.Start(CardRoot.Opacity, 0, .130);
        RequestMotion();
    }

    private void StartPreviewReveal()
    {
        if (_preparing) return;
        _previewSlide.Snap(_opensUpward ? 8 : -8);
        _previewSlide.Target = 0;
        _previewOpacity.Start(0, 1, .140);
        PreviewSlide.Y = _previewSlide.Value;
        PreviewPanel.Opacity = 0;
        RequestMotion();
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsVisible || _preparing || _placing || _hiding) return;
        _height.Target = CardLayout.ActualHeight;
        RequestMotion();
    }

    private void SnapCardHeight()
    {
        _height.Snap(CardLayout.ActualHeight);
        DrawHeight();
    }

    private void DrawHeight()
    {
        double w = CardStage.ActualWidth, h = Math.Clamp(_height.Value, 0, CardStage.ActualHeight);
        double y = _opensUpward ? CardStage.ActualHeight - h : 0;
        var clip = new Rect(0, y, w, h);
        if (ContentClip.Rect == clip) return;
        ContentClip.Rect = clip;
        var offset = VisualTreeHelper.GetOffset(CardStage);
        CardShell.SetCard(new Rect(offset.X, offset.Y + y, w, h));
    }

    private void PreviewScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroller || scroller.TemplatedParent != PreviewBox
            && scroller != PreviewBox.Template?.FindName("PART_ContentHost", PreviewBox)) return;
        _previewScroll = scroller;
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
        {
            if (e.VerticalChange < 0) _followPreviewTail = false;
            if (e.VerticalChange != 0 && scroller.ScrollableHeight - e.VerticalOffset <= 1) _followPreviewTail = true;
        }
        if (NeedsScroll) RequestMotion();
    }

    // The text view can round its final offset just below ScrollableHeight at fractional DPI.
    private bool NeedsScroll => _followPreviewTail && PreviewHost.Visibility == Visibility.Visible &&
        _previewScroll != null && _previewScroll.ScrollableHeight - _previewScroll.VerticalOffset > .5;

    private void ScrollTail(double dt, bool snap)
    {
        if (!NeedsScroll) return;
        var scroll = _previewScroll!;
        double from = scroll.VerticalOffset, end = scroll.ScrollableHeight;
        double next = snap || end - from < 1 ? end : Math.Min(end, Math.Max(from + .5, SpringMotion.Damp(from, end, 22, dt)));
        scroll.ScrollToVerticalOffset(next);
    }

    private void SetStatusTone(StatusTone tone)
    {
        if (tone != _tone) _pulseTime = 0;
        _tone = tone;
        _dotColor.Set(StatusBrush(tone), _preparing || !_animationsEnabled());
        if (tone != StatusTone.Working) StatusDot.Opacity = 1;
        RequestMotion();
    }

    private SolidColorBrush StatusBrush(StatusTone tone) => (SolidColorBrush)FindResource(tone switch
    {
        StatusTone.Working => "Accent", StatusTone.Ready => "ReadyDot", StatusTone.Error => "ErrorInk", _ => "Muted"
    });

    private void StartClock()
    {
        if (_subscribed) return;
        _subscribed = true;
        _lastTick = Stopwatch.GetTimestamp();
        _lastRendering = TimeSpan.MinValue;
        CompositionTarget.Rendering += RenderMotion;
    }

    private void StopClock()
    {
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
        if (_priming != null)
        {
            if (++_primeTicks >= 2) CancelPriming();
            return;
        }
        if (_preparing) return;
        if (!_animationsEnabled()) { SnapMotion(); return; }

        long now = Stopwatch.GetTimestamp();
        if (_leadStart != 0)
        {
            if (++_leadTicks == 2) _leadPresent = Task.Run(DesktopInterop.DwmFlush);
            if ((_leadTicks < 4 || _leadPresent?.IsCompleted != true) &&
                Stopwatch.GetElapsedTime(_leadStart, now).TotalMilliseconds < 100) return;
            _leadStart = 0;
            _leadPresent = null;
            _opacity.Start(CardRoot.Opacity, 1, .114);
            _firstEntranceTick = true;
        }
        double dt = _firstEntranceTick ? 0 : Math.Clamp((now-_lastTick)/(double)Stopwatch.Frequency, 0, .05);
        _firstEntranceTick = false;
        _lastTick = now;
        _slide.Step(dt);
        _previewSlide.Step(dt);
        _height.Step(dt, monotonic: true);
        CardSlide.Y = _slide.Value;
        PreviewSlide.Y = _previewSlide.Value;
        CardRoot.Opacity = _opacity.Step(dt);
        PreviewPanel.Opacity = _previewOpacity.Step(dt);
        DrawHeight();
        if (_closingAnim && CardRoot.Opacity <= .005) { HideCardImmediate(); return; }

        bool colorsMoving = _dotColor.Step(dt);
        foreach (var button in _buttons) colorsMoving |= button.Step(dt);
        bool pulse = _tone == StatusTone.Working && PreviewHost.Visibility == Visibility.Visible && !_closingAnim;
        if (pulse)
        {
            _pulseTime = (_pulseTime + dt) % 1.3;
            StatusDot.Opacity = .66 + .34*Math.Cos(2*Math.PI*_pulseTime/1.3);
        }
        ScrollTail(dt, false);
        if (!pulse && !colorsMoving && !NeedsScroll && _opacity.Done && _previewOpacity.Done &&
            _slide.IsSettled() && _previewSlide.IsSettled() && _height.IsSettled()) StopClock();
    }

    private void SnapMotion()
    {
        _leadStart = 0;
        CancelPriming();
        StopClock();
        if (_closingAnim) { HideCardImmediate(); return; }
        _slide.Snap(0);
        _previewSlide.Snap(0);
        _opacity.Snap(1);
        _previewOpacity.Snap(1);
        CardSlide.Y = PreviewSlide.Y = 0;
        CardRoot.Opacity = PreviewPanel.Opacity = StatusDot.Opacity = 1;
        SnapCardHeight();
        _dotColor.Finish();
        foreach (var button in _buttons) button.Finish();
        ScrollTail(0, true);
    }

    private void ResetMotion()
    {
        _leadStart = 0;
        _preparing = _firstEntranceTick = false;
        CancelPriming();
        StopClock();
        _tone = StatusTone.Neutral;
        _slide.Snap(0);
        _previewSlide.Snap(0);
        _opacity.Snap(0);
        _previewOpacity.Snap(1);
        CardRoot.Opacity = 0;
        CardSlide.Y = PreviewSlide.Y = 0;
        PreviewPanel.Opacity = StatusDot.Opacity = 1;
    }

    private sealed class Fade
    {
        private double _from, _target, _elapsed, _duration;
        public bool Done => _elapsed >= _duration;
        public void Start(double from, double target, double seconds)
        { _from = from; _target = target; _duration = seconds; _elapsed = 0; }
        public void Snap(double value) { _target = _from = value; _elapsed = _duration = 0; }
        public double Step(double dt)
        {
            _elapsed = Math.Min(_duration, _elapsed + dt);
            return Done ? _target : _from + (_target-_from)*SpringMotion.EaseOutCubic(_elapsed/_duration);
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

        public void Set(SolidColorBrush target, bool snap)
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
                }
            }
            if (snap) Finish();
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
            double t = SpringMotion.EaseOutCubic(_elapsed/_duration);
            byte Mix(byte a, byte b) => (byte)Math.Round(a+(b-a)*t);
            Color to = _target.Color;
            _transition.Color = Color.FromArgb(Mix(_from.A,to.A), Mix(_from.R,to.R), Mix(_from.G,to.G), Mix(_from.B,to.B));
            return true;
        }
    }

    private sealed class ButtonFeedback
    {
        private readonly Button _button;
        private readonly Action _request;
        private readonly BrushFade _fill, _edge;
        private static readonly DependencyPropertyDescriptor Pressed =
            DependencyPropertyDescriptor.FromProperty(ButtonBase.IsPressedProperty, typeof(Button));

        public ButtonFeedback(Button button, Action request)
        {
            _button = button;
            _request = request;
            _fill = new BrushFade(Resource("ButtonBackground"), .12, brush => button.Background = brush);
            _edge = new BrushFade(Resource("ButtonBorder"), .12, brush => button.BorderBrush = brush);
            button.MouseEnter += Changed;
            button.MouseLeave += Changed;
            Pressed.AddValueChanged(button, Changed);
        }
        private SolidColorBrush Resource(string key) => (SolidColorBrush)_button.FindResource(key);
        private void UpdateColors(bool snap)
        {
            string fill = _button.IsPressed ? "ButtonPressedBackground" :
                _button.IsMouseOver ? "ButtonHoverBackground" : "ButtonBackground";
            _fill.Set(Resource(fill), snap);
            _edge.Set(Resource(_button.IsMouseOver ? "ButtonHoverBorder" : "ButtonBorder"), snap);
        }
        public void RefreshTheme() => UpdateColors(snap: true);
        private void Changed(object? sender, EventArgs e)
        {
            UpdateColors(snap: false);
            _request();
        }
        public bool Step(double dt) => _fill.Step(dt) | _edge.Step(dt);
        public void Finish() { _fill.Finish(); _edge.Finish(); }
        public void Detach()
        {
            _button.MouseEnter -= Changed;
            _button.MouseLeave -= Changed;
            Pressed.RemoveValueChanged(_button, Changed);
        }
    }
}
