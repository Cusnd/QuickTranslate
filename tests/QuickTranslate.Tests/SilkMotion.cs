using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static void SpringPhysics()
    {
        foreach (double hz in new[] { 60.0, 240.0 })
        {
            var spring = new SpringValue(460, 42.9);
            spring.Snap(15);
            spring.Target = 95;
            for (int i = 0; i < 2 * hz; i++)
            {
                double last = spring.Value;
                spring.Step(1 / hz, monotonic: true);
                Check(spring.Value >= last && spring.Value <= 95);
            }
            Check(spring.IsSettled() && spring.Value == 95 && spring.Velocity == 0);
        }
        var a = new SpringValue(480, 43.8) { Target = 10 };
        var b = new SpringValue(480, 43.8) { Target = 10 };
        for (int i = 0; i < 4; i++) a.Step(1.0 / 60);
        for (int i = 0; i < 16; i++) b.Step(1.0 / 240);
        Check(Math.Abs(a.Value - b.Value) < 1e-9 && Math.Abs(a.Velocity - b.Velocity) < 1e-9);
        double v = a.Velocity;
        a.Target = -7;
        a.Stiffness = 720;
        a.Damping = 53.7;
        Check(v > 0 && a.Velocity == v);
        a.Step(.0001);
        Check(Math.Abs(a.Velocity - v) < 2);
    }

    private static void DirectionalCanvas()
    {
        var work = new Rectangle(-1500, -120, 1400, 900);
        var size = new System.Drawing.Size(495, 350);
        var down = PopupBoundsCalculator.PlaceCanvas(new(-1400, 0), work, size, 15);
        Check(!down.OpensUpward && work.Contains(down.Bounds) && down.Bounds.Top == 15);
        var up = PopupBoundsCalculator.PlaceCanvas(new(-130, 700), work, size, 15);
        Check(up.OpensUpward && up.Bounds.Right == work.Right && up.Bounds.Bottom == 685);
        var compact = PopupBoundsCalculator.PlaceCanvas(new(-1400, 260), work, new(3500, 2500), 15);
        Check(!compact.OpensUpward && compact.Bounds.Width == work.Width && compact.Bounds.Bottom == work.Bottom);
        var tiny = PopupBoundsCalculator.PlaceCanvas(new(4, 3), new(0, 0, 10, 6), size, 15);
        Check(tiny.Bounds.Height > 0 && new Rectangle(0, 0, 10, 6).Contains(tiny.Bounds));
    }

    private static async Task CheckSilkPopup(PopupWindow popup)
    {
        var work = DesktopInterop.PrimaryWorkArea();
        var open = popup.ShowCardAsync(anchor: new System.Drawing.Point(work.Left + 100, work.Bottom - 5));
        var hwnd = new WindowInteropHelper(popup).Handle;
        DesktopInterop.Place(hwnd, new Rectangle(-32000, -32000, 0, 0));
        await open;
        await Until(() => !popup.IsMotionRunning);
        Check(Grid.GetRow(popup.SourceRow) > Grid.GetRow(popup.PreviewHost));
        var hintOrigin = popup.Hint.TranslatePoint(new System.Windows.Point(), popup.SourceBox);
        var caret = popup.SourceBox.GetRectFromCharacterIndex(0);
        Check(Math.Abs(hintOrigin.X - caret.Left) <= 2 && Math.Abs(hintOrigin.Y - caret.Top) <= 2);
        popup.SourceBox.Text = string.Join("\n", Enumerable.Repeat("source line", 20));
        popup.UpdateLayout();
        CheckOverlay(ContentHost(popup.SourceBox));
        popup.SourceBox.Text = "anchored source";
        popup.UpdateLayout();
        var source = popup.SourceBox.PointToScreen(new System.Windows.Point(0, 0));
        double canvasHeight = popup.ActualHeight;
        int resizes = 0;
        nint Hook(nint h, int msg, nint w, nint l, ref bool handled)
        { if (msg == 5) resizes++; return 0; }
        var native = HwndSource.FromHwnd(hwnd)!;
        native.AddHook(Hook);
        try
        {
            Check(PressEnter(popup, Keyboard.PreviewKeyDownEvent));
            await Until(() => popup.CopyButton.IsEnabled && !popup.IsMotionRunning);
            var scroll = ContentHost(popup.PreviewBox);
            var presenter = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
            double width = presenter.ActualWidth;
            Check(width > 0 && scroll.ComputedVerticalScrollBarVisibility == Visibility.Collapsed);
            popup.PreviewBox.AppendText(string.Concat(Enumerable.Repeat("\nstreamed line", 55)));
            await Until(() => scroll.ScrollableHeight > 20 && scroll.ScrollableHeight - scroll.VerticalOffset <= 1);
            var track = CheckOverlay(scroll);
            Equal(width, presenter.ActualWidth);
            Console.WriteLine($"      Preview presenter width before and after overflow: {width:F2} -> {presenter.ActualWidth:F2} DIP");
            await Until(() => !popup.IsMotionRunning);
            CheckPopupThemes(popup);
            double tail = scroll.VerticalOffset;
            popup.PreviewBox.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                { RoutedEvent = Mouse.MouseWheelEvent });
            await Until(() => scroll.VerticalOffset < tail);
            double wheelOffset = scroll.VerticalOffset;
            popup.PreviewBox.AppendText("\nwhile reading");
            popup.UpdateLayout();
            await Until(() => !popup.IsMotionRunning);
            Equal(wheelOffset, scroll.VerticalOffset);
            track.Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            track.Thumb.RaiseEvent(new DragDeltaEventArgs(0, -12) { RoutedEvent = Thumb.DragDeltaEvent });
            track.Thumb.RaiseEvent(new DragCompletedEventArgs(0, -12, false) { RoutedEvent = Thumb.DragCompletedEvent });
            await Until(() => scroll.VerticalOffset < wheelOffset);
            double manualOffset = scroll.VerticalOffset;
            popup.PreviewBox.AppendText("\nanother line");
            await Until(() => !popup.IsMotionRunning);
            Equal(manualOffset, scroll.VerticalOffset);
            scroll.ScrollToEnd();
            await Until(() => scroll.ScrollableHeight - scroll.VerticalOffset <= 1);
            popup.PreviewBox.AppendText("\nlast line");
            await Until(() => !popup.IsMotionRunning && scroll.ScrollableHeight - scroll.VerticalOffset <= 1);
            Equal(canvasHeight, popup.ActualHeight);
            var expandedSource = popup.SourceBox.PointToScreen(new System.Windows.Point(0, 0));
            Console.WriteLine($"      Upward editor {source} -> {expandedSource}, native resizes {resizes}, canvas {popup.ActualHeight:F1} DIP");
            Equal(source, expandedSource);
            Equal(0, resizes);
            popup.PreviewHost.MaxHeight = 75;
            popup.UpdateLayout();
            CheckOverlay(popup.PreviewHost);
            Check(!popup.CardRoot.HasAnimatedProperties && !popup.CardSlide.HasAnimatedProperties &&
                !popup.StatusDot.HasAnimatedProperties && popup.CardRoot.CacheMode == null);

            popup.Dismiss(false);
            await Task.Delay(20);
            double opacity = popup.CardRoot.Opacity;
            var reverse = popup.ShowCardAsync(anchor: new System.Drawing.Point(work.Left + 100, work.Bottom - 5));
            DesktopInterop.Place(hwnd, new Rectangle(-32000, -32000, 0, 0));
            Check(popup.CardRoot.Opacity >= opacity && popup.IsVisible);
            await reverse;
            await Until(() => !popup.IsMotionRunning && popup.CardRoot.Opacity == 1);
        }
        finally { native.RemoveHook(Hook); popup.Dismiss(false, immediate: true); }
    }
}
