using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static void CheckThemeResolution()
    {
        foreach (bool systemLight in new[] { true, false })
        {
            Equal(systemLight, ThemeManager.ResolveIsLight("system", () => systemLight));
            Equal(systemLight, ThemeManager.ResolveIsLight(null, () => systemLight));
            Equal(systemLight, ThemeManager.ResolveIsLight("unknown", () => systemLight));
        }
        bool UnexpectedRead() => throw new InvalidOperationException("Explicit theme read the OS preference.");
        Check(ThemeManager.ResolveIsLight("light", UnexpectedRead));
        Check(!ThemeManager.ResolveIsLight("dark", UnexpectedRead));
        Check(ThemeManager.IsImmersiveColorSetChange(0x001A, 0));
        Check(!ThemeManager.IsImmersiveColorSetChange(0x0001, 0));
        foreach (var (setting, expected) in new[] { ("iMMersiveColorSet", true), ("Environment", false) })
        {
            nint name = Marshal.StringToHGlobalUni(setting);
            try { Equal(expected, ThemeManager.IsImmersiveColorSetChange(0x001A, name)); }
            finally { Marshal.FreeHGlobal(name); }
        }
    }

    private static void CheckBrush(Brush brush, string hex)
    {
        if (brush is not SolidColorBrush solid || !solid.IsFrozen || solid.Color != (Color)ColorConverter.ConvertFromString(hex))
            throw new InvalidOperationException($"Expected frozen {hex}, got {brush} (frozen: {brush?.IsFrozen}).");
    }

    private static void CheckPopupThemes(PopupWindow popup)
    {
        var resources = Application.Current.Resources;
        var dictionaries = resources.MergedDictionaries;
        var styles = dictionaries[0];
        bool initial = ThemeManager.IsLight;
        void Apply(bool light)
        {
            ThemeManager.ApplyTheme(resources, light);
            popup.ApplyTheme(light);
            popup.UpdateLayout();
        }
        try
        {
            foreach (bool light in new[] { false, true, false })
            {
                Apply(light);
                Equal(light, ThemeManager.IsLight);
                Equal(2, dictionaries.Count);
                Check(ReferenceEquals(styles, dictionaries[0]));
                var palette = dictionaries[^1];
                ThemeManager.EnsureThemeResources(resources, light);
                Check(ReferenceEquals(palette, dictionaries[^1]));
                Equal(34, palette.Count);
                foreach (var key in palette.Keys)
                    Check(palette[key] is SolidColorBrush { IsFrozen: true } brush && ReferenceEquals(brush, popup.FindResource(key)));
                CheckBrush(popup.SourceBox.Background, light ? "#FFFFFF" : "#1A1C23");
                Check(ReferenceEquals(popup.SourceBox.Background, popup.PreviewBox.Background));
                CheckBrush(popup.Divider.Background, light ? "#E6EAF2" : "#2E3342");
                CheckBrush(popup.RetryButton.Background, light ? "#EEF1F8" : "#2A2E3B");
                CheckBrush(popup.RetryButton.BorderBrush, light ? "#D0D7E5" : "#3A4052");
                CheckBrush(popup.StatusDot.Fill, light ? "#10B981" : "#6EE7B7");
                CheckBrush(popup.Status.Foreground, light ? "#5B657C" : "#9AA3BA");
                CheckShadowTransparency(popup);
                if (light) CheckLightRimHasNoBlackHalo(popup);
            }
        }
        finally { Apply(initial); }
    }

    private static void CheckLightRimHasNoBlackHalo(PopupWindow popup)
    {
        var shell = popup.CardShell;
        var dpi = VisualTreeHelper.GetDpi(shell);
        int width = (int)Math.Ceiling(popup.CardRoot.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Ceiling(popup.CardRoot.ActualHeight * dpi.DpiScaleY);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(shell);
        byte[] pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);

        // Verify no opaque dark halo pixels exist anywhere in the light card shell (card is white + soft cool-gray border + translucent shadow).
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
            if (a >= 180)
            {
                int ur = r * 255 / a, ug = g * 255 / a, ub = b * 255 / a;
                int minChannel = Math.Min(ur, Math.Min(ug, ub));
                if (minChannel < 160)
                    throw new InvalidOperationException($"Unexpected dark opaque pixel in light card shell: BGRA=({b},{g},{r},{a}), unpremul RGB=({ur},{ug},{ub}).");
            }
        }
    }
}
