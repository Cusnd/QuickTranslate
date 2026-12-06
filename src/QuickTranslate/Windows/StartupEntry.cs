using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace QuickTranslate.Windows;

internal static class StartupEntry
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "QuickTranslate";
    private static string Command => $"\"{Environment.ProcessPath}\"";
    internal static bool MatchesExecutable(object? command) =>
        command is string value && string.Equals(value, Command, StringComparison.OrdinalIgnoreCase);

    public static bool? Enabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Run);
                return MatchesExecutable(key?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
            }
            catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
            { return null; }
        }
    }

    public static void Set(bool enabled, Action? persist = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Run);
        object? previous = key.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (enabled == MatchesExecutable(previous)) { persist?.Invoke(); return; }
        var kind = previous == null ? RegistryValueKind.None : key.GetValueKind(Name);
        if (enabled) key.SetValue(Name, Command, RegistryValueKind.String);
        else key.DeleteValue(Name, throwOnMissingValue: false);
        try { persist?.Invoke(); }
        catch
        {
            if (previous == null) key.DeleteValue(Name, throwOnMissingValue: false);
            else key.SetValue(Name, previous, kind);
            throw;
        }
    }
}
