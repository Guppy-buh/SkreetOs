using System;
using System.IO;

namespace SkreetOs
{
    // Where Windows and Linux differ for the engine: folders, path rules and the hook pipe's name. The engine files are
    // shared by the Windows app (src\SkreetOs.csproj) and the Linux one (linux/app), so they ask here instead of assuming.
    public static class Platform
    {
        // Windows paths ignore case; on Linux "App" and "app" are two folders.
        public static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        // A path from git, which always prints "/". On Linux a "\" is an ordinary character in a name, so nothing changes.
        public static string Native(string path) => OperatingSystem.IsWindows() ? path?.Replace('/', '\\') : path;

        // Without trailing separators; the Linux root stays "/".
        public static string TrimEnd(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            var t = OperatingSystem.IsWindows() ? path.TrimEnd('\\', '/') : path.TrimEnd('/');
            return t == "" ? path.Substring(0, 1) : t;
        }

        // A special folder's path even when it doesn't exist yet. Plain GetFolderPath answers "" then, and "" joined with
        // a name is a folder in whatever directory SkreetOs was started from.
        public static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

        public static string Home => Folder(Environment.SpecialFolder.UserProfile);

        // Windows: %LOCALAPPDATA%. Linux: $XDG_DATA_HOME, else ~/.local/share.
        public static string LocalData => Folder(Environment.SpecialFolder.LocalApplicationData);

        static string data, config, local;

        // SkreetOs's database, worktrees and archives. Windows: ~\.skreetos. Linux: ~/.local/share/skreetos.
        public static string DataDir => data ??= OperatingSystem.IsWindows() ? Path.Combine(Home, ".skreetos") : Path.Combine(LocalData, "skreetos");

        // config.json's folder. Windows: ~\.skreetos. Linux: $XDG_CONFIG_HOME/skreetos, else ~/.config/skreetos.
        public static string ConfigDir => config ??= OperatingSystem.IsWindows() ? Path.Combine(Home, ".skreetos") : Path.Combine(Folder(Environment.SpecialFolder.ApplicationData), "skreetos");

        // The verified hook copy and files from phones. Windows: %LOCALAPPDATA%\SkreetOs. Linux: with the rest of its data.
        public static string LocalDir => local ??= OperatingSystem.IsWindows() ? Path.Combine(LocalData, "SkreetOs") : DataDir;

        // Keeps everything in one folder instead (skreetos --data, and tests). Call it before anything else in SkreetOs is used.
        internal static void UseFolder(string folder) => data = config = local = Path.GetFullPath(folder);

        // A pipe's name. On Linux a .NET named pipe is a Unix socket; a full path puts it in the session's own private
        // folder ($XDG_RUNTIME_DIR, which only you can open) instead of the shared /tmp, wherever the hook thinks /tmp is.
        public static string PipeName(string name)
        {
            if (OperatingSystem.IsWindows()) return name;
            var run = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return Path.Combine(!string.IsNullOrEmpty(run) && Path.IsPathRooted(run) && Directory.Exists(run) ? run : Path.GetTempPath(), name);
        }
    }
}
