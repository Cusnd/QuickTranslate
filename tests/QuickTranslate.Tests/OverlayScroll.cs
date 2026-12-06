using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static ScrollViewer ContentHost(TextBox box) =>
        (ScrollViewer)box.Template.FindName("PART_ContentHost", box);

    private static Track CheckOverlay(ScrollViewer viewer, Orientation orientation = Orientation.Vertical)
    {
        bool vertical = orientation == Orientation.Vertical;
        var bar = (ScrollBar)viewer.Template.FindName(vertical ? "PART_VerticalScrollBar" : "PART_HorizontalScrollBar", viewer);
        Equal(Visibility.Visible, bar.Visibility);
        Equal(8.0, vertical ? bar.ActualWidth : bar.ActualHeight);
        var background = (Grid)VisualTreeHelper.GetChild(bar, 0);
        Equal((byte)0, ((SolidColorBrush)background.Background).Color.A);
        var track = (Track)bar.Template.FindName("PART_Track", bar);
        Equal(vertical, track.IsDirectionReversed);
        Equal(vertical ? ScrollBar.PageUpCommand : ScrollBar.PageLeftCommand, track.DecreaseRepeatButton.Command);
        Equal(vertical ? ScrollBar.PageDownCommand : ScrollBar.PageRightCommand, track.IncreaseRepeatButton.Command);
        Check(Descendants<RepeatButton>(bar).Count() == 2);
        Check((vertical ? track.Thumb.ActualHeight : track.Thumb.ActualWidth) >= 24);
        var pill = (Border)track.Thumb.Template.FindName("Pill", track.Thumb);
        var pillBounds = pill.TransformToAncestor(bar).TransformBounds(new Rect(pill.RenderSize));
        Check(Math.Abs((vertical ? pillBounds.Width : pillBounds.Height) - 4) < .01);
        return track;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void CheckShadowTransparency(PopupWindow popup)
    {
        var root = popup.CardRoot;
        var dpi = VisualTreeHelper.GetDpi(root);
        int width = (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY);
        byte[] Render(Visual visual)
        {
            var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            byte[] pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        var shell = Render(popup.CardShell);
        var canvas = Render(root);
        int transparent = 0;
        for (int alpha = 3; alpha < shell.Length; alpha += 4)
        {
            if (shell[alpha] != 0) continue;
            transparent++;
            Equal((byte)0, canvas[alpha]);
        }
        Check(transparent > 0 && transparent < width * height);
        Console.WriteLine($"      All {transparent} canvas pixels outside the shadow have zero alpha.");
    }
}
