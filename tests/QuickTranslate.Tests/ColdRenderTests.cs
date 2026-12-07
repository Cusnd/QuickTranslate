using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    internal static Task CheckColdAndStreamingPerf() => WithFiles(dir =>
        Application.Current is { } app
            ? app.Dispatcher.InvokeAsync<Task>(() => CheckColdRenderOnDispatcher(dir)).Task.Unwrap()
            : OnStaDispatcher(() => CheckColdRenderOnDispatcher(dir),
                () => new TestApp(new ConfigService(Path.Combine(dir, "config.json")))));

    private static async Task CheckColdRenderOnDispatcher(string dir)
    {
        const int count = 120;
        const string words = "streaming translation ";
        const string delta = "data: {\"choices\":[{\"delta\":{\"content\":\"" + words + "\"}}]}\n\n";
        using var stream = new PacedRenderStream(delta, count);
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) })));
        var config = Fixture(dir);
        var app = (App)Application.Current;
        app.PrepareWindowResources();
        var popup = new PopupWindow(new DeepSeekClient(http), () => config, _ => { }, new FakeClipboard(), () => true)
            { Left = -32000, Top = -32000, Topmost = false, ShowActivated = false };
        try
        {
            var resources = app.Resources;
            Equal(2, resources.MergedDictionaries.Count);
            var shared = resources.MergedDictionaries[0];
            Check(!shared.Contains("Accent")); // The shared dictionary must not bring its own palette.
            foreach (object key in new object[] { typeof(ComboBox), typeof(ComboBoxItem), typeof(CheckBox),
                typeof(PasswordBox), "PrimaryButton" })
                Check(!shared.Contains(key));
            await popup.ShowCardAsync();
            var translate = popup.ShowCardAsync("stream");
            await Until(() => popup.PreviewLength > 0);
            var scroll = ContentHost(popup.PreviewBox);
            var clock = Stopwatch.StartNew();
            double shimmer = popup.ShimmerSlide.X;
            int changes = 0;
            bool timerOwnedScroll = false;
            void Sample(object? sender, EventArgs e)
            {
                if (popup.IsDecorating && scroll.ScrollableHeight - scroll.VerticalOffset > 2)
                    timerOwnedScroll = true;
                if (popup.ShimmerSlide.X == shimmer) return;
                shimmer = popup.ShimmerSlide.X;
                changes++;
            }
            CompositionTarget.Rendering += Sample;
            try { await translate; }
            finally { CompositionTarget.Rendering -= Sample; }
            Check(changes >= 2 && changes <= Math.Ceiling(clock.Elapsed.TotalSeconds * 30) + 1);
            Check(timerOwnedScroll);
            Equal(string.Concat(Enumerable.Repeat(words, count)), popup.PreviewBox.Text);
            Check(popup.CopyButton.IsEnabled);
            await Until(() => !popup.IsMotionRunning && scroll.ScrollableHeight > 0 &&
                scroll.ScrollableHeight - scroll.VerticalOffset <= 1);
        }
        finally { popup.Close(); }
    }

    private sealed class PacedRenderStream(string delta, int count)
        : MemoryStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(delta, count)) + Done))
    {
        private readonly int _deltaSize = Encoding.UTF8.GetByteCount(delta);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(8, cancellationToken).ConfigureAwait(false);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, _deltaSize)], cancellationToken);
        }
    }
}
