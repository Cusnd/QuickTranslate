using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using Microsoft.Win32;
using QuickTranslate.Core;

namespace QuickTranslate.Windows;

internal static class ThemeManager
{
    private const string Component = "/QuickTranslate;component/";
    private const string Styles = "Theme.xaml";
    private const string Light = "Themes/Light.xaml";
    private const string Dark = "Themes/Dark.xaml";

    public static bool IsLight { get; private set; }

    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return false;
        }
    }

    public static bool ResolveIsLight(string? themeMode, Func<bool>? systemLightProvider = null) => themeMode switch
    {
        AppConfig.LightTheme => true,
        AppConfig.DarkTheme => false,
        _ => (systemLightProvider ?? IsSystemLightTheme)()
    };

    public static bool IsImmersiveColorSetChange(uint message, nint lParam) =>
        message == 0x001A && (lParam == 0 ||
            string.Equals(Marshal.PtrToStringUni(lParam), "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase));

    private static ReadOnlySpan<char> ComponentPath(ResourceDictionary dictionary)
    {
        const string pack = "pack://application:,,,";
        var source = (dictionary.Source?.OriginalString).AsSpan();
        if (source.StartsWith(pack, StringComparison.OrdinalIgnoreCase)) source = source[pack.Length..];
        if (source.StartsWith(Component, StringComparison.OrdinalIgnoreCase)) source = source[Component.Length..];
        return source;
    }

    private static ResourceDictionary Load(string path) =>
        new() { Source = new Uri(Component + path, UriKind.Relative) };

    public static void EnsureThemeResources(ResourceDictionary appResources, bool isLight) =>
        ApplyTheme(appResources, isLight);

    public static void ApplyTheme(ResourceDictionary appResources, bool isLight)
    {
        var dictionaries = appResources.MergedDictionaries;
        string palette = isLight ? Light : Dark;
        bool hasStyles = false;
        ResourceDictionary? active = null;
        for (int i = dictionaries.Count - 1; i >= 0; i--)
        {
            var dictionary = dictionaries[i];
            var path = ComponentPath(dictionary);
            if (path.Equals(Styles, StringComparison.OrdinalIgnoreCase)) hasStyles = true;
            else if (path.Equals(Light, StringComparison.OrdinalIgnoreCase) || path.Equals(Dark, StringComparison.OrdinalIgnoreCase))
            {
                if (active == null) active = dictionary;
                else dictionaries.RemoveAt(i);
            }
        }
        if (!hasStyles) dictionaries.Add(Load(Styles));
        if (active == null) dictionaries.Add(Load(palette));
        else
        {
            var next = ComponentPath(active).Equals(palette, StringComparison.OrdinalIgnoreCase) ? active : Load(palette);
            if (active != dictionaries[^1])
            {
                dictionaries.Remove(active);
                dictionaries.Add(next);
            }
            else if (active != next) dictionaries[^1] = next;
        }
        IsLight = isLight;
    }
}
