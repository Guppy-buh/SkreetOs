using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // A file named in a chat. Line: 0 = none was given. Start and Length: where it is in the text it was found in.
    public readonly record struct FileRef(string Path, int Line, int Start = 0, int Length = 0);

    // Finds the files a chat names, and where they really are. What's found only looks like a file: a caller links it once it knows the
    // file exists. src\Web\files.js knows the same shapes. No WPF: Windows (LocalLink.cs) and the web server (Remote\RemoteFiles.cs) use it.
    public static class FileRefs
    {
        const int MaxLength = 400;
        const string Name = @"\p{L}\p{N}_@+~$\-";   // plus . [ ] inside a name
        const string LineSuffix = @"(?::(?<n>\d+)(?::\d+)?(?:-\d+)?|\#L(?<n>\d+)(?:C\d+)?(?:-L?\d+(?:C\d+)?)?|(?<!\s)\((?<n>\d+)(?:,\s?\d+)?\))";   // not "New folder (2)"

        static readonly Regex Whole = new("^(?<path>.+?)" + LineSuffix + "?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        // src/Foo.cs, ..\a\b.txt:42, C:\x\y.cs(3,1), Foo.cs:12. Every repeat has a limit, so odd text can't make it slow.
        static readonly Regex Prose = new($@"(?<![{Name}.:\\/])(?!\[)(?<path>(?:[A-Za-z]:(?=[\\/]))?[\\/]?(?:[{Name}.\[\]]{{1,120}}[\\/]){{0,24}}[{Name}.\[\]]{{0,120}}\.[A-Za-z][A-Za-z0-9]{{0,9}}){LineSuffix}?(?!\.*[{Name}\\/])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        static readonly Regex Plain = new(@"^(?:Makefile|Dockerfile|LICENSE|README|CHANGELOG)$", RegexOptions.CultureInvariant);

        // The whole text is one file: what's in backticks, or a link's target. Spaces are fine here. null: it doesn't look like one.
        public static FileRef? Parse(string text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > MaxLength || text.IndexOfAny(new[] { '\n', '\r', '\0', '*', '?', '"', '<', '>', '|' }) >= 0 ||
                text.Contains("://") || text.StartsWith("//") || text.StartsWith(@"\\") || text.StartsWith('-')) return null;
            var m = Whole.Match(text);
            var path = m.Groups["path"].Value;
            return m.Success && (m.Groups["n"].Success || path.IndexOfAny(new[] { '/', '\\', '.' }) >= 0 || Plain.IsMatch(path)) ? new FileRef(path, Line(m), 0, text.Length) : null;
        }

        // Files named in plain text. Only with a folder or a line number: "Node.js" and "e.g." are just words.
        public static List<FileRef> Find(string text)
        {
            var found = new List<FileRef>();
            if (string.IsNullOrEmpty(text)) return found;
            try
            {
                for (var m = Prose.Match(text); m.Success; m = m.NextMatch())
                {
                    var path = m.Groups["path"].Value;
                    if (m.Groups["n"].Success || path.IndexOfAny(new[] { '/', '\\' }) >= 0) found.Add(new FileRef(path, Line(m), m.Index, m.Length));
                }
            }
            catch (RegexMatchTimeoutException) { }
            return found;
        }

        static int Line(Match m) => int.TryParse(m.Groups["n"].Value, out var n) ? n : 0;

        public static bool IsDrivePath(string path) => path?.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';

        // The full path of one named in a chat that works in folder, or null when it can't be one on this computer. Looks at nothing on disk.
        public static string Full(string path, string folder)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
            try
            {
                if (path.StartsWith("~/") || path.StartsWith(@"~\")) path = Path.Combine(Platform.Home, path.Substring(2));
                if (OperatingSystem.IsWindows())
                {
                    if (path.Length > 3 && path[0] == '/' && IsDrivePath(path.Substring(1))) path = path.Substring(1);
                    if (!IsDrivePath(path))
                    {
                        if (Path.IsPathRooted(path) || path.Contains(':') || !IsDrivePath(folder)) return null;
                        path = Path.Combine(folder, path);
                    }
                    if (path.IndexOf(':', 2) >= 0) return null;   // another stream of a file
                    path = Path.GetFullPath(path);
                    return IsDrivePath(path) ? path : null;   // not a device such as \\.\NUL
                }
                if (IsDrivePath(path)) return null;
                path = path.Replace('\\', '/');
                if (!path.StartsWith('/'))
                {
                    if (folder?.StartsWith('/') != true) return null;
                    path = Path.Combine(folder, path);
                }
                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
        }

        // Where a file or folder really is, with links and junctions followed. null: it isn't there, or a link on the way leads to a network
        // share. It goes from the top down and looks at a link before what's behind it, so a chat can't make this PC sign in to a server.
        // mapped: a network drive with a letter is fine too (you clicked it).
        public static string Real(string path, bool mapped = false)
        {
            try
            {
                var todo = Path.GetFullPath(path);
                for (int hops = 0; hops < 32; hops++)
                {
                    var root = Path.GetPathRoot(todo);
                    if (OperatingSystem.IsWindows() && !(IsDrivePath(root) && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom ||
                                                         mapped && IsDrivePath(root))) return null;
                    var at = root;
                    string next = null;
                    var parts = todo.Substring(root.Length).Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < parts.Length && next == null; i++)
                    {
                        at = Path.Combine(at, parts[i]);
                        var kind = File.GetAttributes(at);   // of the link itself; throws when it isn't there
                        if ((kind & FileAttributes.ReparsePoint) == 0) continue;
                        if (((kind & FileAttributes.Directory) != 0 ? (FileSystemInfo)new DirectoryInfo(at) : new FileInfo(at)).LinkTarget is not string to) continue;
                        next = Path.GetFullPath(to, Path.GetDirectoryName(at));
                        for (int rest = i + 1; rest < parts.Length; rest++) next = Path.Combine(next, parts[rest]);
                    }
                    if (next == null) return Platform.TrimEnd(at);
                    todo = next;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException) { }
            return null;
        }

        // Whether a real path is in one of the folders, wherever those really are.
        public static bool Inside(string real, params string[] folders)
        {
            foreach (var folder in folders)
                if (!string.IsNullOrEmpty(folder) && Path.IsPathFullyQualified(folder) && Real(folder, mapped: true) is string root && Git.IsSameOrUnder(real, root)) return true;
            return false;
        }
    }
}
