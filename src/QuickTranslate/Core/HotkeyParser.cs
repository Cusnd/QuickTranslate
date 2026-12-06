using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace QuickTranslate.Core;

internal readonly record struct Hotkey(ModifierKeys Modifiers, Key Key)
{
    public bool IsReserved =>
        (Modifiers == ModifierKeys.Control && Key is Key.C or Key.V or Key.R) ||
        (Modifiers == ModifierKeys.Shift && Key == Key.Return);

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(Key is >= Key.D0 and <= Key.D9 ? ((int)(Key - Key.D0)).ToString() : Key.ToString());
        return string.Join("+", parts);
    }
}

internal static class HotkeyParser
{
    public const string ReservedMessage = "Ctrl+C、Ctrl+V、Ctrl+R 和 Shift+Enter 分别用于复制、粘贴、重试和换行，请选择其他全局快捷键。";

    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        ModifierKeys mods = ModifierKeys.None;
        foreach (var part in parts[..^1])
        {
            var modifier = part.ToLowerInvariant() switch
            {
                "ctrl" or "control" => ModifierKeys.Control,
                "alt" => ModifierKeys.Alt,
                "shift" => ModifierKeys.Shift,
                "win" or "windows" => ModifierKeys.Windows,
                _ => ModifierKeys.None
            };
            if (modifier == ModifierKeys.None || mods.HasFlag(modifier)) return false;
            mods |= modifier;
        }
        string name = parts[^1];
        if (name.Length == 1 && char.IsAsciiDigit(name[0])) name = "D" + name;
        if (name.Length == 0 || char.IsDigit(name[0]) || name.Contains(',') ||
            !Enum.TryParse<Key>(name, true, out var key)) return false;
        return TryCreate(mods, key, out hotkey);
    }

    public static bool TryCreate(ModifierKeys mods, Key key, out Hotkey hotkey)
    {
        hotkey = new(mods, key);
        return !hotkey.IsReserved && mods != ModifierKeys.None && key is
            (>= Key.A and <= Key.Z) or (>= Key.D0 and <= Key.D9) or
            (>= Key.F1 and <= Key.F24) or (>= Key.NumPad0 and <= Key.NumPad9) or
            Key.Space or Key.Insert or Key.Home or Key.End or Key.PageUp or Key.PageDown or
            Key.Up or Key.Down or Key.Left or Key.Right or Key.Delete or Key.Back or Key.Return or
            (>= Key.Oem1 and <= Key.OemBackslash);
    }
}
