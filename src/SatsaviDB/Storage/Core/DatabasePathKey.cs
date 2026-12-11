using System.Runtime.InteropServices;

namespace SatsaviDB.Storage;

internal static class DatabasePathKey
{
    private const int MacPathConfCaseSensitive = 11;

    internal static string For(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return IsCaseInsensitiveLocation(fullPath) ? fullPath.ToUpperInvariant() : fullPath;
    }

    private static bool IsCaseInsensitiveLocation(string fullPath)
    {
        if (OperatingSystem.IsWindows()) return true;
        if (!OperatingSystem.IsMacOS()) return false;
        string? directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory)) return true;
        return PathConf(directory, MacPathConfCaseSensitive) != 1;
    }

    [DllImport("libc", EntryPoint = "pathconf", SetLastError = true)]
    private static extern long PathConf(string path, int name);
}
