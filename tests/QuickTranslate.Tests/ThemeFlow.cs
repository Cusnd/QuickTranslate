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

    private static void CheckReopenedEnterCue(PopupWindow popup)
    {
        popup.UpdateLayout();
        var button = popup.EnterCueButton;
        var label = popup.EnterCueLabel;
        Check(button.IsVisible && button.Opacity == 1 && label.IsVisible && label.Text == "Enter");
        var dpi = VisualTreeHelper.GetDpi(label);
        var natural = new FormattedText(label.Text, label.Language.GetEquivalentCulture(), label.FlowDirection,
            new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
            label.FontSize, label.Foreground, dpi.PixelsPerDip);
        Check(label.ActualWidth + .5 / dpi.DpiScaleX >= natural.Width);
        var arrow = Descendants<System.Windows.Shapes.Path>(button).Single();
        foreach (var part in new FrameworkElement[] { arrow, label })
        {
            var ink = VisualTreeHelper.GetContentBounds(part);
            Check(!ink.IsEmpty && ink.Width > 0);
            for (Visual ancestor = part; ; ancestor = (Visual)VisualTreeHelper.GetParent(ancestor))
            {
                var bounds = part == ancestor ? ink : part.TransformToAncestor(ancestor).TransformBounds(ink);
                if (VisualTreeHelper.GetClip(ancestor) is { } clip)
                    Check(clip.Bounds.Contains(bounds));
                if (ancestor == button)
                {
                    Check(new Rect(button.RenderSize).Contains(bounds));
                    break;
                }
            }
        }
    }

    private static void CheckPopupThemes(PopupWindow popup)
    {
        var resources = Application.Current.Resources;
        var dictionaries = resources.MergedDictionaries;
        var styles = dictionaries[0];
        string[] popupKeys =
        [
            "PopupSurface", "PopupPreviewSurface", "Ink", "PreviewInk", "SourceReadyInk", "PlaceholderInk", "Muted",
            "Accent", "AccentSoft", "ReadyDot", "ReadySoft", "ErrorInk", "ErrorSoft", "LeadDotIdle", "TransparentBrush",
            "DividerBrush", "CueBackground", "CueForeground", "CueHoverBackground", "CueActiveBackground",
            "CueActiveForeground", "CueActiveHoverBackground", "KbdBackground", "KbdForeground", "PillButtonBackground",
            "PillButtonForeground", "PillButtonHoverBackground", "PillButtonPressedBackground", "FieldSelection"
        ];
        HashSet<string>? firstPaletteKeys = null;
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
                var keys = palette.Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);
                if (!keys.IsSupersetOf(popupKeys))
                    throw new InvalidOperationException("Missing popup resources: " + string.Join(", ", popupKeys.Except(keys)));
                firstPaletteKeys ??= keys;
                Check(firstPaletteKeys.SetEquals(keys));
                foreach (var key in palette.Keys)
                    Check(palette[key] is SolidColorBrush { IsFrozen: true } brush && ReferenceEquals(brush, popup.FindResource(key)));
                CheckBrush(popup.SourceBox.Background, light ? "#FFFFFF" : "#191A1E");
                CheckBrush(popup.SourceBox.SelectionBrush, light ? "#293B82F6" : "#477CB3FF");
                Equal(1.0, popup.SourceBox.SelectionOpacity);
                CheckBrush(popup.PreviewBox.Background, light ? "#F7F8FB" : "#1F2127");
                Check(!ReferenceEquals(popup.SourceBox.Background, popup.PreviewBox.Background));
                CheckBrush(popup.SourceBox.Foreground, light ? "#6C7385" : "#9CA2B2");
                CheckBrush(popup.Divider.Background, light ? "#ECEEF3" : "#282A31");
                CheckBrush(popup.RetryButton.Background, light ? "#0C0F172A" : "#0CFFFFFF");
                CheckBrush(popup.RetryButton.Foreground, light ? "#5A6275" : "#A2A8B8");
                CheckBrush(popup.StatusDot.Fill, light ? "#10B981" : "#4ADE80");
                CheckBrush(popup.LeadDot.Fill, light ? "#10B981" : "#4ADE80");
                CheckBrush(popup.Status.Foreground, light ? "#6C7385" : "#9096A6");
                CheckShadowTransparency(popup);
                if (light) CheckLightRimHasNoBlackHalo(popup);
            }
            CheckShadowFalloff();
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
        bitmap.Render(popup.CardRim);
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
