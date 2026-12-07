using System;
using System.IO;

namespace QuickTranslate.Core;

internal static class EnvFileReader
{
    public static string ResolvePath(string? path, string? configDirectory = null) => string.IsNullOrWhiteSpace(path)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ".env.local")
        : Path.GetFullPath(path, configDirectory ?? AppContext.BaseDirectory);

    public static string? ReadKey(string? path, string? configDirectory = null)
    {
        try
        {
            foreach (string raw in File.ReadLines(ResolvePath(path, configDirectory)))
            {
                string line = raw.Trim();
                if (line.StartsWith("export", StringComparison.Ordinal) && line.Length > 6 && char.IsWhiteSpace(line[6]))
                    line = line[6..].TrimStart();
                int equals = line.IndexOf('=');
                if (equals < 0 || line[..equals].Trim() != "DEEPSEEK_API_KEY") continue;
                string value = line[(equals + 1)..].Trim();
                if (value.StartsWith('"') || value.StartsWith('\''))
                {
                    int end = value.IndexOf(value[0], 1);
                    if (end < 0) continue;
                    value = value[1..end];
                }
                else
                {
                    for (int i = 0; i < value.Length; i++)
                        if (value[i] == '#' && (i == 0 || char.IsWhiteSpace(value[i - 1])))
                        {
                            value = value[..i].TrimEnd();
                            break;
                        }
                }
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException) { }
        return null;
    }
}
