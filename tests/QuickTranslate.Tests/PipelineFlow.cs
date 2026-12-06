using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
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
            await burst.TailRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var latency = await input.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => popup.PreviewBox.Text == expected);
            Check(!popup.CopyButton.IsEnabled);
            burst.ReleaseTail.SetResult();
            await Until(() => popup.CopyButton.IsEnabled);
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
            popup.Dismiss(false);
            Check(!popup.IsVisible);
            CheckCleared(popup);
            var next = popup.ShowCardAsync("new seed");
            await Task.WhenAll(staleRequest, next);
            Equal("Hello", popup.PreviewBox.Text);
            Check(popup.CopyButton.IsEnabled);
            Check(!popup.IsMotionRunning);
            popup.Dismiss(false, immediate: true);
            animationEnabled = true;
            var opening = popup.ShowCardAsync();
            popup.Dismiss(false, immediate: true);
            await opening;
            Check(!popup.IsVisible && !popup.IsMotionRunning);
            await popup.ShowCardAsync();
            Check(popup.IsMotionRunning);
            animationEnabled = false;
            popup.ApplyReducedMotion();
            Check(!popup.IsMotionRunning && popup.CardRoot.Opacity == 1 && popup.CardSlide.Y == 0);
        }
        finally { popup.Close(); }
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
