using System;
using System.IO;
using System.Security;

namespace QuickTranslate.Core;

internal sealed record ConfigLocation(string FilePath, string? LegacyPath = null, string? OverrideVariable = null);

internal static class ConfigPathResolver
{
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();
    internal const string FileVariable = "QUICKTRANSLATE_CONFIG_PATH";
    internal const string DirectoryVariable = "QUICKTRANSLATE_CONFIG_DIR";

    public static ConfigLocation Resolve() => Resolve(AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable(FileVariable), Environment.GetEnvironmentVariable(DirectoryVariable));

    internal static ConfigLocation Resolve(string appDirectory, string localAppData, string? file, string? directory)
    {
        if (!string.IsNullOrWhiteSpace(file)) return ResolveOverride(FileVariable, file, isDirectory: false);
        if (!string.IsNullOrWhiteSpace(directory)) return ResolveOverride(DirectoryVariable, directory, isDirectory: true);

        string legacy = Path.Combine(appDirectory, "config.json");
        if (File.Exists(Path.Combine(appDirectory, ".portable"))) return new(legacy);
        if (!Path.IsPathFullyQualified(localAppData))
            throw new InvalidDataException($"无法定位 Windows 本地应用数据目录。请设置 {FileVariable} 或 {DirectoryVariable}。");
        return new(Path.Combine(localAppData, "QuickTranslate", "config.json"), legacy);
    }

    private static ConfigLocation ResolveOverride(string variable, string value, bool isDirectory)
    {
        string expected = isDirectory ? "目录的绝对路径" : ".json 文件的绝对路径";
        try
        {
            if (!Path.IsPathFullyQualified(value)) throw new ArgumentException();
            string path = Path.GetFullPath(value);
            string relative = path[Path.GetPathRoot(path)!.Length..];
            foreach (string component in relative.Split(Path.DirectorySeparatorChar))
                if (component.IndexOfAny(InvalidNameCharacters) >= 0 || IsDeviceName(component)) throw new ArgumentException();
            if (!isDirectory && (relative.Length == 0 ||
                !string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException();
            // GetAttributes also surfaces inaccessible or invalid targets. A missing target can be created on save.
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.Directory) != isDirectory)
                    throw new ArgumentException();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            return new(isDirectory ? Path.Combine(path, "config.json") : path, OverrideVariable: variable);
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidDataException($"{variable} 的值「{value}」无效或无法访问。请指定{expected}并检查权限。", e);
        }
    }

    private static bool IsDeviceName(string component)
    {
        string name = component.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            name.Length == 4 && name[..3] is "COM" or "LPT" && "123456789¹²³".Contains(name[3]);
    }
}
