using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private sealed class DeferredSelection : ISelectionCapture
    {
        public readonly TaskCompletionSource<string?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public Task<string?> TryCaptureSelectionAsync(nint target, CancellationToken token)
        {
            Calls++;
            return Result.Task; // Deliberately models a provider returning after cancellation.
        }
    }

    private static async Task CheckHotkeyReentry(App app, AppConfig config)
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected translation")));
        bool animate = true;
        nint foreground = 1;
        int focusRequests = 0;
        var popup = new PopupWindow(new DeepSeekClient(http), () => config, _ => { }, new FakeClipboard(), () => animate)
        {
            Left = -32000, Top = -32000, Topmost = false, ShowActivated = false,
            SetCloaked = (_, _) => false,
            ReadForeground = () => foreground,
            ActivateForInput = () => { focusRequests++; return true; }
        };
        var capture = new DeferredSelection();
        var work = DesktopInterop.PrimaryWorkArea();
        var above = new System.Drawing.Point(work.Right - 10, work.Bottom - 10);
        try
        {
            // Cancel during cold TextStore attachment, then reuse the same HWND before its callback.
            var abandoned = popup.ShowCardAsync(anchor: above, activate: true);
            Check(!abandoned.IsCompleted);
            popup.Dismiss(false, immediate: true);
            var open = popup.ShowCardAsync(anchor: above);
            Check(open.IsCompletedSuccessfully && popup.CardRoot.Opacity is > 0 and < 1 && popup.IsMotionRunning);
            double initial = popup.CardRoot.Opacity;
            var frame = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            void FirstFrame(object? sender, EventArgs e) => frame.TrySetResult(popup.CardRoot.Opacity);
            System.Windows.Media.CompositionTarget.Rendering += FirstFrame;
            try { Check(await frame.Task.WaitAsync(TimeSpan.FromSeconds(2)) > initial); }
            finally { System.Windows.Media.CompositionTarget.Rendering -= FirstFrame; }
            await abandoned;
            Equal(0, focusRequests);
            await Until(() => !popup.IsMotionRunning);
            Equal(1.0, popup.CardRoot.Opacity);
            Equal(0.0, popup.CardSlide.Y);

            popup.SourceBox.Text = "previous draft";
            popup.Dismiss(false);
            await Until(() => popup.IsExiting && popup.CardRoot.Opacity < .99);
            double opacity = popup.CardRoot.Opacity, slide = popup.CardSlide.Y;
            await app.HandleHotkeyAsync(foreground, above, popup, capture);
            Check(popup.IsOpen && popup.SourceBox.Text == "" && focusRequests == 1);
            Equal(opacity, popup.CardRoot.Opacity);
            Equal(slide, popup.CardSlide.Y);
            popup.Dismiss(false);
            await app.HandleHotkeyAsync(foreground,
                new System.Drawing.Point(work.Left + 10, work.Top + 10), popup, capture);
            Check(popup.IsOpen && popup.CardSlide.Y < 0 && focusRequests == 2);
            Equal(0, capture.Calls);

            popup.Dismiss(false, true);
            animate = false;
            await popup.ShowCardAsync();
            Check(popup.IsOpen && !popup.IsMotionRunning && popup.CardRoot.Opacity == 1 && popup.CardSlide.Y == 0);
            popup.Dismiss(false);
            await popup.ShowCardAsync(activate: true, expectedForeground: foreground + 1);
            Check(!popup.IsVisible && focusRequests == 2);
            var late = app.HandleHotkeyAsync(DesktopInterop.GetForegroundWindow(), above, popup, capture);
            await app.HandleHotkeyAsync(DesktopInterop.GetForegroundWindow(), above, popup, capture);
            var newer = new DeferredSelection();
            int windowCount = app.Windows.Count;
            var pending = app.HandleHotkeyAsync(new nint(-1), above, popup, newer);
            capture.Result.SetResult("obsolete selection");
            await late;
            Check(!popup.IsVisible && !pending.IsCompleted);
            newer.Result.SetResult(null); // The snapshotted target differs from the real foreground.
            await pending;
            Check(!popup.IsVisible && app.Windows.OfType<PopupWindow>().All(w => !w.IsVisible));
            Equal(windowCount, app.Windows.Count);
            Equal(1, capture.Calls);
            Equal(1, newer.Calls);
        }
        finally { popup.Close(); }
    }

    private static async Task CheckBufferedStreamAndReducedMotion(AppConfig config, App app)
    {
        const int chunks = 512;
        string expected = string.Concat(Enumerable.Repeat("Hello", chunks));
        using var burst = new HeldSseStream(string.Concat(Enumerable.Repeat(Hello, chunks)), Hello + Done);
        using var old = new HeldSseStream(Hello, Hello + Done);
        var responses = new Queue<HttpContent>([new StreamContent(burst), new StreamContent(old), new StringContent(Hello + Done)]);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = responses.Dequeue() })));
        var clipboard = new FakeClipboard();
        bool animationEnabled = false;
        int idleCollections = 0;
        using var idle = new IdleMemoryReclaimer(Dispatcher.CurrentDispatcher, () => true,
            TimeSpan.FromMilliseconds(25), () => idleCollections++);
        var popup = new PopupWindow(new DeepSeekClient(http), () => config, _ => { }, clipboard, () => animationEnabled, idle)
        {
            Left = -32000, Top = -32000, Topmost = false, ShowActivated = false
        };
        try
        {
            await popup.ShowCardAsync();
            await Until(() => popup.CardShell.CachedProfiles == 6);
            foreach (string value in new[] { "文字😀\r\n", " \t\u2003", "", "fragment" })
            {
                popup.PreviewBox.Text = value;
                CheckPreviewState(popup);
                popup.PreviewBox.AppendText("\n ");
                CheckPreviewState(popup);
                popup.PreviewBox.SelectAll();
                popup.PreviewBox.SelectedText = "\t";
                CheckPreviewState(popup);
            }
            popup.PreviewBox.Clear();
            CheckPreviewState(popup);
            Check(!popup.CardRoot.HasAnimatedProperties && !popup.CardSlide.HasAnimatedProperties);
            Equal(1.0, popup.CardRoot.Opacity);
            Equal(0.0, popup.CardSlide.Y);
            popup.SourceBox.Text = "burst";
            var input = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            int batches = 0;
            void CountBatch(object sender, TextChangedEventArgs e)
            {
                if (++batches != 1) return;
                var clock = Stopwatch.StartNew();
                popup.Dispatcher.InvokeAsync(() => input.TrySetResult(clock.Elapsed), DispatcherPriority.Input);
            }
            bool readyWithFinalText = false;
            void OnCopyEnabled(object sender, DependencyPropertyChangedEventArgs e)
            {
                if ((bool)e.NewValue) readyWithFinalText = popup.PreviewBox.Text == expected + "Hello";
            }
            popup.PreviewBox.TextChanged += CountBatch;
            popup.CopyButton.IsEnabledChanged += OnCopyEnabled;
            Check(PressEnter(popup, Keyboard.PreviewKeyDownEvent));
            CheckPreviewAtRest(popup);
            Check(!popup.StatusDot.HasAnimatedProperties && popup.StatusDot.Opacity == 1);
            Check(!popup.StreamingCursor.IsVisible);
            var footerMargin = popup.ActionsRow.Margin;
            // Queue an input-priority observer after the producer has received its first burst.
            // The first append must reach the editor even while background work is still queued.
            Check(burst.TailRequested.Task.Wait(TimeSpan.FromSeconds(5)));
            await popup.Dispatcher.InvokeAsync(() => Check(popup.PreviewLength > 0), DispatcherPriority.Input);
            var latency = await input.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => popup.PreviewBox.Text == expected);
            Check(!popup.CopyButton.IsEnabled);
            Equal(new Thickness(16, 5, 12, 10), footerMargin);
            Equal(footerMargin, popup.ActionsRow.Margin);
            await Until(() => popup.StreamingCursor.IsVisible);
            CheckStreamingCursor(popup);
            popup.SourceBox.Text = "edited during stream";
            Equal(popup.FindResource("Accent"), popup.LeadDot.Fill);
            Equal(popup.FindResource("AccentSoft"), popup.LeadHalo.Fill);
            popup.SourceBox.Text = "burst";
            animationEnabled = true;
            popup.ApplyAnimationPreference();
            await Until(() => popup.IsMotionRunning && popup.ShimmerBar.Opacity > .5 && popup.LeadIndicator.PulseOpacity < .95);
            await Until(() => popup.IsDecorating);
            var decorationClock = Stopwatch.StartNew();
            for (int i = 0; i < 5; i++)
            {
                double previous = popup.ShimmerSlide.X;
                await Until(() => popup.ShimmerSlide.X != previous);
            }
            Check(decorationClock.Elapsed >= TimeSpan.FromMilliseconds(90));
            Equal(popup.LeadIndicator.PulseOpacity, popup.StatusIndicator.PulseOpacity);
            double shimmerOffset = popup.ShimmerSlide.X;
            await Until(() => Math.Abs(popup.ShimmerSlide.X - shimmerOffset) > 1);
            animationEnabled = false;
            popup.ApplyAnimationPreference();
            Check(!popup.IsMotionRunning && popup.ShimmerBar.Opacity == 0 &&
                popup.LeadIndicator.PulseOpacity == 1 && popup.StatusIndicator.PulseOpacity == 1);
            CheckStreamingCursor(popup);
            animationEnabled = true;
            popup.ApplyAnimationPreference();
            await Until(() => popup.IsMotionRunning && popup.ShimmerBar.Opacity > .5 && popup.LeadIndicator.PulseOpacity < .95);
            Equal(popup.LeadIndicator.PulseOpacity, popup.StatusIndicator.PulseOpacity);
            double CursorOpacity() => popup.StreamingCursor.Opacity * popup.StreamingCursor.Fill.Opacity;
            double cursorOpacity = CursorOpacity();
            await Until(() => Math.Abs(CursorOpacity() - cursorOpacity) > .08);
            animationEnabled = false;
            popup.ApplyAnimationPreference();
            burst.ReleaseTail.SetResult();
            await Until(() => popup.CopyButton.IsEnabled);
            Check(!popup.StreamingCursor.IsVisible && !popup.IsMotionRunning && popup.StreamingCursor.Fill.IsFrozen);
            Check(popup.LeadIndicator.PulseOpacity == 1 && popup.StatusIndicator.PulseOpacity == 1);
            Equal(popup.FindResource("ReadySoft"), popup.LeadHalo.Fill);
            Equal(popup.FindResource("ReadySoft"), popup.StatusHalo.Fill);
            popup.PreviewBox.TextChanged -= CountBatch;
            popup.CopyButton.IsEnabledChanged -= OnCopyEnabled;
            Check(readyWithFinalText && batches < chunks / 4 && latency < TimeSpan.FromSeconds(1));
            Console.WriteLine($"      {chunks} buffered deltas plus a final delta: {batches} appends, input callback in {latency.TotalMilliseconds:F1} ms");

            clipboard.PasteGate = new();
            var paste = popup.CopyResult(paste: true);
            Check(!popup.IsVisible && !paste.IsCompleted);
            await Task.Delay(80);
            Equal(0, idleCollections);
            var capture = new HeldCapture(() => Check(clipboard.PasteToken.IsCancellationRequested));
            var summon = app.HandleHotkeyAsync(0, default, popup, capture);
            Check(capture.Started && !summon.IsCompleted);
            await app.HandleHotkeyAsync(0, default, popup, capture);
            await Task.WhenAll(summon, paste);
            Equal(0, clipboard.Pastes);
            await Until(() => idleCollections == 1);

            var staleRequest = popup.ShowCardAsync("old seed");
            CheckPreviewAtRest(popup);
            Check(!popup.CardSlide.HasAnimatedProperties && !popup.StatusDot.HasAnimatedProperties);
            await old.TailRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            animationEnabled = true;
            popup.ApplyAnimationPreference();
            await Until(() => popup.IsDecorating);
            popup.Dismiss(false);
            Check(popup.IsMotionRunning && !popup.IsDecorating);
            popup.Dismiss(false, immediate: true);
            double hiddenShimmer = popup.ShimmerSlide.X;
            await Task.Delay(80);
            Check(!popup.IsMotionRunning && popup.ShimmerSlide.X == hiddenShimmer);
            animationEnabled = false;
            Check(!popup.IsVisible);
            CheckCleared(popup);
            var next = popup.ShowCardAsync("new seed");
            await Task.WhenAll(staleRequest, next);
            Equal("Hello", popup.PreviewBox.Text);
            Check(popup.CopyButton.IsEnabled);
            Check(!popup.IsMotionRunning);
            await CheckScrolledStreamingCursor(popup, responses);
            popup.Dismiss(false, immediate: true);
            animationEnabled = true;
            var opening = popup.ShowCardAsync();
            popup.Dismiss(false, immediate: true);
            await opening;
            Check(!popup.IsVisible && !popup.IsMotionRunning);
            await popup.ShowCardAsync();
            Check(popup.IsMotionRunning);
            animationEnabled = false;
            popup.ApplyAnimationPreference();
            Check(!popup.IsMotionRunning && popup.CardRoot.Opacity == 1 && popup.CardSlide.Y == 0);
        }
        finally { popup.Close(); }
    }

    private static void CheckPreviewState(PopupWindow popup)
    {
        string text = popup.PreviewBox.Text;
        Equal(text.Length, popup.PreviewLength);
        Equal(!string.IsNullOrWhiteSpace(text), popup.PreviewHasContent);
    }

    private static void CheckStreamingCursor(PopupWindow popup)
    {
        var cursor = popup.StreamingCursor;
        popup.UpdateLayout();
        Check(cursor.IsVisible && cursor.Opacity > 0 && !cursor.IsHitTestVisible);
        Check(!cursor.HasAnimatedProperties && !cursor.RenderTransform.HasAnimatedProperties);
        Equal(2.0, cursor.Width);
        Equal(14.0, cursor.Height);
        Equal(popup.FindResource("Accent"), cursor.Fill);
        var box = popup.PreviewBox;
        Rect tail = box.GetRectFromCharacterIndex(box.Text.Length, trailingEdge: true);
        Point origin = cursor.TranslatePoint(new Point(), box);
        Check(!tail.IsEmpty && Math.Abs(origin.X - tail.Right) <= 4);
        Check(Math.Abs(origin.Y + cursor.ActualHeight / 2 - (tail.Y + tail.Height / 2 + 2)) <= .5);
        Check(origin.X >= 0 && origin.X + cursor.ActualWidth <= box.ActualWidth + 1 &&
              origin.Y >= -1 && origin.Y + cursor.ActualHeight <= box.ActualHeight + 1);
    }

    private static async Task CheckScrolledStreamingCursor(PopupWindow popup, Queue<HttpContent> responses)
    {
        // Measure a full line using this machine's font and DPI before streaming it at the bottom.
        var box = popup.PreviewBox;
        box.Text = new string('i', 256);
        popup.UpdateLayout();
        Check(box.LineCount >= 2);
        string fullLine = box.GetLineText(0);
        foreach (string lastLine in new[] { fullLine, "Trailing spaces" + new string(' ', 128) })
            await StreamRightEdge(popup, responses, lastLine);
    }

    private static async Task StreamRightEdge(PopupWindow popup, Queue<HttpContent> responses, string lastLine)
    {
        var box = popup.PreviewBox;
        string text = string.Concat(Enumerable.Repeat("A preview line\n", 11)) + lastLine;
        string delta = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });
        using var stream = new HeldSseStream($"data: {delta}\n\n", Done);
        responses.Enqueue(new StreamContent(stream));
        var translate = popup.ShowCardAsync("full-width streaming line");
        try
        {
            var scroll = ContentHost(box);
            await Until(() => popup.StreamingCursor.IsVisible && box.Text.EndsWith(lastLine, StringComparison.Ordinal) &&
                scroll.ScrollableHeight > 0 &&
                scroll.ScrollableHeight - scroll.VerticalOffset <= 1);
            var thumb = CheckOverlay(scroll).Thumb;
            var thumbBounds = thumb.TransformToAncestor(box).TransformBounds(new Rect(thumb.RenderSize));
            var cursor = popup.StreamingCursor;
            var cursorBounds = new Rect(cursor.TranslatePoint(new Point(), box), cursor.RenderSize);
            Check(cursorBounds.Bottom > thumbBounds.Top && cursorBounds.Top < thumbBounds.Bottom);
            // The thumb's whole hit area includes its wider hover rendering.
            double gap = thumbBounds.Left - cursorBounds.Right;
            Check(gap >= 0 && gap <= 10);
        }
        finally
        {
            stream.ReleaseTail.TrySetResult();
            await translate;
        }
    }

    private sealed class HeldCapture(Action onCapture) : ISelectionCapture
    {
        public bool Started { get; private set; }
        public async Task<string?> TryCaptureSelectionAsync(nint target, CancellationToken token)
        {
            onCapture();
            Started = true;
            await Task.Delay(Timeout.Infinite, token);
            return null;
        }
    }

    private sealed class HeldSseStream(string prefix, string tail) : MemoryStream(Encoding.UTF8.GetBytes(prefix + tail))
    {
        private readonly int _prefixLength = Encoding.UTF8.GetByteCount(prefix);
        public TaskCompletionSource TailRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseTail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position < _prefixLength)
                buffer = buffer[..(int)Math.Min(buffer.Length, _prefixLength - Position)];
            else
            {
                TailRequested.TrySetResult();
                await ReleaseTail.Task.WaitAsync(token).ConfigureAwait(false);
            }
            return await base.ReadAsync(buffer, token).ConfigureAwait(false);
        }
    }
}
