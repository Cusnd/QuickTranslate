using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuickTranslate.Windows;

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

    private static void CheckShadowFalloff()
    {
        // Centerline alpha bytes from the Airy CSS rendered on transparency. The compact
        // card's opposite edge also influences the wide shadow kernel.
        var profiles = new[]
        {
            (Light: false, Height: 46,  Top8: 6, Side8: 10, Bottom8: 64, Bottom24: 30, Bottom40: 11),
            (Light: false, Height: 150, Top8: 6, Side8: 32, Bottom8: 87, Bottom24: 36, Bottom40: 12),
            (Light: true,  Height: 46,  Top8: 1, Side8: 2,  Bottom8: 15, Bottom24: 6,  Bottom40: 2),
            (Light: true,  Height: 150, Top8: 1, Side8: 7,  Bottom8: 18, Bottom24: 7,  Bottom40: 2),
        };
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        foreach (var profile in profiles)
        {
            double scale = dpi / 96.0;
            var gutter = ShadowNineSlice.Gutter;
            var card = new Rect(gutter.Left, gutter.Top, 384, profile.Height);
            var size = new Size(card.Right + gutter.Right, card.Bottom + gutter.Bottom);
            var shell = new ShadowNineSlice();
            VisualTreeHelper.SetRootDpi(shell, new DpiScale(scale, scale));
            shell.SetTheme(profile.Light);
            shell.Measure(size);
            shell.Arrange(new Rect(size));
            shell.SetCard(card, profile.Height == 46 ? 22 : 16);
            int width = (int)Math.Ceiling(size.Width * scale), height = (int)Math.Ceiling(size.Height * scale);
            var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(shell);
            byte[] pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            byte Alpha(int x, int y) => pixels[(y * width + x) * 4 + 3];
            for (int x = 0; x < width; x++)
                Check(Alpha(x, 0) == 0 && Alpha(x, height - 1) == 0);
            for (int y = 0; y < height; y++)
                Check(Alpha(0, y) == 0 && Alpha(width - 1, y) == 0);
            void Sample(double x, double y, int expected)
            {
                int px = (int)Math.Floor(x * scale), py = (int)Math.Floor(y * scale);
                Check(px >= 0 && px < width && py >= 0 && py < height);
                int actual = Alpha(px, py);
                if (Math.Abs(actual - expected) > (profile.Light ? 3 : 5))
                    throw new InvalidOperationException($"Shadow at ({x},{y}), {dpi} DPI, light={profile.Light}, height={profile.Height}: expected alpha near {expected}, got {actual}.");
            }
            double centerX = card.Left + card.Width / 2;
            Sample(centerX, card.Top - 8, profile.Top8);
            Sample(card.Left - 8, card.Top + card.Height / 2, profile.Side8);
            Sample(centerX, card.Bottom + 8, profile.Bottom8);
            Sample(centerX, card.Bottom + 24, profile.Bottom24);
            Sample(centerX, card.Bottom + 40, profile.Bottom40);
        }
    }
}
