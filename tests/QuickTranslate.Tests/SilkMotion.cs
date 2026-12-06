using System.Drawing;
using System.Windows;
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

        // A 1366 × 768 display with a 40-pixel taskbar, above and left of the primary display.
        var laptop = new Rectangle(-1366, -728, 1366, 728);
        foreach (double scale in new[] { 1.25, 1.5 })
        {
            int Pixels(double dips) => (int)Math.Round(dips * scale);
            var maxBody = new System.Drawing.Size(Pixels(384), Pixels(320));
            int gap = Pixels(12);
            (Rectangle CanvasBounds, Rectangle BodyBounds, bool OpensUpward) Place(System.Drawing.Point anchor) =>
                PopupBoundsCalculator.PlaceCardCanvas(anchor, laptop, maxBody, gap, Pixels(64), Pixels(48), Pixels(64), Pixels(84));

            var cursor = new System.Drawing.Point(laptop.Left + laptop.Width / 2, laptop.Top + laptop.Height / 2);
            var middle = Place(cursor);
            Check(!middle.OpensUpward && laptop.Contains(middle.CanvasBounds) && middle.CanvasBounds.Contains(middle.BodyBounds));
            Equal(new Rectangle(cursor.X + gap, cursor.Y + gap, maxBody.Width, laptop.Bottom - cursor.Y - gap), middle.BodyBounds);
            Equal(middle.BodyBounds.Top - Pixels(48), middle.CanvasBounds.Top);
            Equal(laptop.Bottom, middle.CanvasBounds.Bottom);

            var topLeft = Place(laptop.Location);
            Check(!topLeft.OpensUpward && topLeft.CanvasBounds.Location == laptop.Location);
            Equal(new Rectangle(laptop.Left + gap, laptop.Top + gap, maxBody.Width, maxBody.Height), topLeft.BodyBounds);

            var bottomRight = Place(new(laptop.Right - 1, laptop.Bottom - 1));
            Check(bottomRight.OpensUpward && bottomRight.BodyBounds.Size == maxBody);
            Equal(laptop.Right, bottomRight.BodyBounds.Right);
            Equal(laptop.Bottom - 1 - gap, bottomRight.BodyBounds.Bottom);
            Equal(laptop.Right, bottomRight.CanvasBounds.Right);
            Equal(laptop.Bottom, bottomRight.CanvasBounds.Bottom);
        }
    }

    private static async Task CheckSilkPopup(PopupWindow popup)
    {
        await CheckLongSourceSubmission(popup);
        await OpenUpwardForTest(popup);
        var hwnd = new WindowInteropHelper(popup).Handle;
        await Until(() => !popup.IsMotionRunning);
        Check(Math.Abs(popup.CardStage.ActualWidth - 384) < .01);
        Check(Grid.GetRow(popup.SourceRow) > Grid.GetRow(popup.PreviewHost));
        Equal("Enter", popup.EnterCueLabel.Text);
        Equal(Visibility.Visible, popup.EnterCueButton.Visibility);
        Check(Math.Abs(popup.ContentClip.RadiusX - (ShadowNineSlice.CompactRadius - .5)) < .05);
        var hintOrigin = popup.Hint.TranslatePoint(new System.Windows.Point(), popup.SourceBox);
        var caret = popup.SourceBox.GetRectFromCharacterIndex(0);
        Check(Math.Abs(hintOrigin.X - caret.Left) <= 2 && Math.Abs(hintOrigin.Y - caret.Top) <= 2);
        // Use the current monitor's actual wrap boundary: the last character occupies a second line.
        popup.SourceBox.Text = new string('测', 48);
        popup.UpdateLayout();
        popup.SourceBox.Text = new string('测', popup.SourceBox.GetLineLength(0) + 1);
        popup.UpdateLayout();
        Equal(2, popup.SourceBox.LineCount);
        Equal("翻译", popup.EnterCueLabel.Text);
        await Until(() => !popup.IsMotionRunning);
        var source = popup.SourceBox.PointToScreen(new System.Windows.Point(0, 0));
        double canvasHeight = popup.ActualHeight;
        int resizes = 0;
        nint Hook(nint h, int msg, nint w, nint l, ref bool handled)
        { if (msg == 5) resizes++; return 0; }
        var native = HwndSource.FromHwnd(hwnd)!;
        native.AddHook(Hook);
        try
        {
            await SubmitWithStationaryEditor(popup);
            Check(!popup.EnterCueButton.IsVisible && !popup.EnterCueButton.IsHitTestVisible);
            Check(Math.Abs(popup.ContentClip.RadiusX - (ShadowNineSlice.ExpandedRadius - .5)) < .05);
            Equal(0.0, popup.ShimmerBar.Opacity);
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
            Equal(Visibility.Hidden, popup.EnterCueButton.Visibility);
            double reservedWidth = popup.SourceBox.ActualWidth;
            popup.SourceBox.Text = new string('字', popup.SourceBox.Text.Length);
            popup.UpdateLayout();
            Equal(Visibility.Collapsed, popup.EnterCueButton.Visibility);
            Equal(1, popup.SourceBox.LineCount);
            Check(popup.SourceBox.ActualWidth > reservedWidth);
            popup.PreviewHost.MaxHeight = 75;
            popup.UpdateLayout();
            CheckOverlay(popup.PreviewHost);
            Check(!popup.CardRoot.HasAnimatedProperties && !popup.CardSlide.HasAnimatedProperties &&
                !popup.StatusDot.HasAnimatedProperties && popup.CardRoot.CacheMode == null);

            popup.Dismiss(false);
            await Task.Delay(20);
            double opacity = popup.CardRoot.Opacity;
            double reversingHeight = popup.ContentClip.Rect.Height;
            double reversingRadius = popup.ContentClip.RadiusX;
            var reverse = OpenUpwardForTest(popup);
            Equal(reversingHeight, popup.ContentClip.Rect.Height);
            Equal(reversingRadius, popup.ContentClip.RadiusX);
            Check(popup.CardRoot.Opacity >= opacity && popup.IsVisible);
            await reverse;
            await Until(() => !popup.IsMotionRunning && popup.CardRoot.Opacity == 1);
            Check(popup.ContentClip.Rect.Height < reversingHeight && popup.ContentClip.RadiusX > reversingRadius);
            Check(Math.Abs(popup.ContentClip.RadiusX - 21.5) < .05);

            popup.SourceBox.Text = "a";
            await Until(() => !popup.IsMotionRunning);
            popup.SourceBox.AppendText("b");
            Check(!popup.IsMotionRunning);
            popup.Dismiss(false, immediate: true);
            Check(!popup.IsMotionRunning && popup.SourceBox.Foreground.IsFrozen &&
                popup.LeadDot.Fill.IsFrozen && popup.LeadHalo.Fill.IsFrozen &&
                popup.StatusDot.Fill.IsFrozen && popup.StatusHalo.Fill.IsFrozen &&
                popup.EnterCueButton.Background.IsFrozen && popup.EnterCueButton.Foreground.IsFrozen);
        }
        finally { native.RemoveHook(Hook); popup.Dismiss(false, immediate: true); }
    }

    private static Task OpenUpwardForTest(PopupWindow popup)
    {
        var work = DesktopInterop.PrimaryWorkArea();
        var open = popup.ShowCardAsync(anchor: new System.Drawing.Point(work.Left + 100, work.Bottom - 5));
        DesktopInterop.Place(new WindowInteropHelper(popup).Handle, new Rectangle(-32000, -32000, 0, 0));
        return open;
    }

    private static async Task SubmitWithStationaryEditor(PopupWindow popup)
    {
        await Until(() => !popup.IsMotionRunning);
        var before = popup.SourceBox.PointToScreen(new System.Windows.Point());
        double movement = 0;
        int frames = 0;
        void Sample(object? sender, EventArgs e)
        {
            var position = popup.SourceBox.PointToScreen(new System.Windows.Point());
            movement = Math.Max(movement, (position - before).Length);
            frames++;
        }
        CompositionTarget.Rendering += Sample;
        try
        {
            Check(PressEnter(popup, Keyboard.PreviewKeyDownEvent));
            await Until(() => popup.CopyButton.IsEnabled && !popup.IsMotionRunning);
        }
        finally { CompositionTarget.Rendering -= Sample; }
        Check(frames > 0 && movement < .01);
        Equal(before, popup.SourceBox.PointToScreen(new System.Windows.Point()));
    }

    private static async Task CheckLongSourceSubmission(PopupWindow popup)
    {
        await OpenUpwardForTest(popup);
        try
        {
            var editor = popup.SourceBox;
            editor.Text = "天才的设想";
            popup.UpdateLayout();
            Equal(1, editor.LineCount);
            await SubmitWithStationaryEditor(popup);
            Equal(Visibility.Collapsed, popup.EnterCueButton.Visibility);
            popup.Dismiss(false, immediate: true);
            await OpenUpwardForTest(popup);
            editor.Text = string.Join("\r\n", Enumerable.Repeat("source line", 4));
            popup.UpdateLayout();
            Equal(Visibility.Collapsed, ContentHost(editor).ComputedVerticalScrollBarVisibility);
            string longSource = string.Join("\r\n", Enumerable.Repeat("source line", 20));
            editor.Text = longSource;
            popup.UpdateLayout();
            double pitch = editor.GetRectFromCharacterIndex(editor.GetCharacterIndexFromLineIndex(1)).Y -
                editor.GetRectFromCharacterIndex(0).Y;
            Check(Math.Abs(pitch - 21.3) < .1);
            CheckOverlay(ContentHost(editor));
            Check(PressEnter(popup, Keyboard.PreviewKeyDownEvent));
            var footerMargin = new Thickness(16, 5, 12, 10);
            Equal(footerMargin, popup.ActionsRow.Margin);
            await Until(() => popup.CopyButton.IsEnabled && !popup.IsMotionRunning);
            Equal(footerMargin, popup.ActionsRow.Margin);
            Equal(longSource, editor.Text);
            Equal(20, editor.LineCount);
            Check(editor.ActualHeight > 3 * pitch && editor.ActualHeight <= 4 * pitch + editor.Padding.Top + editor.Padding.Bottom + 2);
            Check(editor.ExtentHeight > editor.ViewportHeight);
            popup.PreviewBox.AppendText("\r\nsecond line");
            popup.UpdateLayout();
            var preview = popup.PreviewBox;
            double previewPitch = preview.GetRectFromCharacterIndex(preview.GetCharacterIndexFromLineIndex(1)).Y -
                preview.GetRectFromCharacterIndex(0).Y;
            Check(Math.Abs(previewPitch - 21.8) < .1);
            Check(popup.PreviewHost.ViewportHeight > 0 && popup.ActionsRow.ActualHeight > 0);
            var footer = popup.ActionsRow.TransformToAncestor(popup.PreviewHost).TransformBounds(new Rect(popup.ActionsRow.RenderSize));
            Check(footer.Top >= -.01 && footer.Bottom <= popup.PreviewHost.ActualHeight + .01);

            preview.AppendText(string.Concat(Enumerable.Repeat("\r\nlong translation", 20)));
            foreach (double availableHeight in new[] { 227.2, 160 })
            {
                popup.CardStage.MaxHeight = availableHeight;
                popup.UpdateLayout();
                await Until(() => !popup.IsMotionRunning);
                var viewport = popup.PreviewHost;
                footer = popup.ActionsRow.TransformToAncestor(viewport).TransformBounds(new Rect(popup.ActionsRow.RenderSize));
                Check(footer.Top >= 0 && footer.Bottom <= viewport.ViewportHeight + .01);
                Equal(0d, viewport.ScrollableHeight);
                Equal(0d, viewport.VerticalOffset);
                Check(preview.MaxHeight >= 22 && preview.MaxHeight < PopupWindow.PreviewHeightLimit);
                Check(ContentHost(preview).ScrollableHeight > 0 && ContentHost(editor).ScrollableHeight > 0);
            }

            popup.CardStage.ClearValue(FrameworkElement.MaxHeightProperty);
            popup.Dismiss(false, immediate: true);
            await OpenUpwardForTest(popup);
            editor.Text = new string('测', 48);
            popup.UpdateLayout();
            editor.Text = new string('测', editor.GetLineLength(0) + 1) + "\r\n乙\r\n丙\r\n丁";
            popup.UpdateLayout();
            Equal(5, editor.LineCount);
            double widthBeforeSubmit = editor.ActualWidth;
            await SubmitWithStationaryEditor(popup);
            Equal(Visibility.Hidden, popup.EnterCueButton.Visibility);
            Equal(widthBeforeSubmit, editor.ActualWidth);
            Equal(5, editor.LineCount);
        }
        finally
        {
            popup.CardStage.ClearValue(FrameworkElement.MaxHeightProperty);
            popup.Dismiss(false, immediate: true);
        }
    }
}
