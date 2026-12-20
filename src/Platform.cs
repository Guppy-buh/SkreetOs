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

        static string home, folder;   // home: tests only (UseHome); folder: UseFolder

        public static string Home => home ?? Folder(Environment.SpecialFolder.UserProfile);

        // Windows: %LOCALAPPDATA%. Linux: $XDG_DATA_HOME, else ~/.local/share.
        public static string LocalData => home == null ? Folder(Environment.SpecialFolder.LocalApplicationData)
            : OperatingSystem.IsWindows() ? Path.Combine(home, "AppData", "Local") : Path.Combine(home, ".local", "share");

        // Every folder below belongs to one profile (Profiles.cs). Personal keeps the names SkreetOs always used; Work adds
        // "-work". Without a profile they throw, so nothing is read or written before SkreetOs knows which one it is.
        static string Suffix(Profile p) => p == Profile.Work ? "-work" : "";

        internal static string DataDirOf(Profile p) => OperatingSystem.IsWindows() ? Path.Combine(Home, ".skreetos" + Suffix(p)) : Path.Combine(LocalData, "skreetos" + Suffix(p));
        internal static string ConfigDirOf(Profile p) => OperatingSystem.IsWindows() ? DataDirOf(p)
            : Path.Combine(home != null ? Path.Combine(home, ".config") : Folder(Environment.SpecialFolder.ApplicationData), "skreetos" + Suffix(p));
        internal static string LocalDirOf(Profile p) => OperatingSystem.IsWindows() ? Path.Combine(LocalData, "SkreetOs" + Suffix(p)) : DataDirOf(p);

        // SkreetOs's database, worktrees and archives. Windows: ~\.skreetos. Linux: ~/.local/share/skreetos.
        public static string DataDir { get { var p = Profiles.Current; return folder ?? DataDirOf(p); } }

        // config.json's folder. Windows: ~\.skreetos. Linux: $XDG_CONFIG_HOME/skreetos, else ~/.config/skreetos.
        public static string ConfigDir { get { var p = Profiles.Current; return folder ?? ConfigDirOf(p); } }

        // Files from phones. Windows: %LOCALAPPDATA%\SkreetOs. Linux: with the rest of its data.
        public static string LocalDir { get { var p = Profiles.Current; return folder ?? LocalDirOf(p); } }

        // Pasted pictures and the helper models' scratch folder.
        public static string TempDir => Path.Combine(Path.GetTempPath(), "SkreetOs" + Suffix(Profiles.Current));

        // Where agents and terminals start when they have no folder of their own. Personal: your home folder, as before.
        // Work: a folder in Work's data, because an agent started in the home folder reads ~/.claude and ~/.codex there as
        // its project's settings, and those are Personal's.
        public static string StartFolder
        {
            get
            {
                if (Profiles.Current != Profile.Work) return Home;
                var dir = Path.Combine(DataDir, "workspace");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        // The install itself, whichever profile it is: the verified hook copy (a program, no data) and the record of the
        // install's profile. Windows: %LOCALAPPDATA%\SkreetOs. Linux: ~/.local/share/skreetos-install, a folder of its own,
        // because ~/.local/share/skreetos is Personal's data folder and a Work install must never create it.
        public static string SharedDir => folder ?? (OperatingSystem.IsWindows() ? LocalDirOf(Profile.Personal) : Path.Combine(LocalData, "skreetos-install"));

        // Linux builds before skreetos-install kept the install's files in Personal's data folder; null when there's no such place.
        internal static string LegacySharedDir => folder == null && !OperatingSystem.IsWindows() ? LocalDirOf(Profile.Personal) : null;

        internal static bool OneFolder => folder != null;
        internal static string OneFolderPath => folder;

        // Keeps everything in one folder instead (skreetos --data, and tests). Call it before anything else in SkreetOs is used.
        internal static void UseFolder(string dir) => folder = dir == null ? null : TrimEnd(Path.GetFullPath(dir));

        // Tests only: both profiles' usual folders, inside a stand-in for your home folder.
        internal static void UseHome(string dir) => home = dir == null ? null : Path.GetFullPath(dir);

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
