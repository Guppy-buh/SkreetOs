using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // Finding and starting agent CLIs, including npm's .cmd shims (claude.cmd from `npm install -g`, codex.cmd, …).
    // A .cmd can't be started safely with CreateProcess (cmd.exe re-parses the command line with its own rules), so
    // Prepare() turns it into something that can:
    //   1. An npm/pnpm/yarn shim is read for its target: a .js runs with node.exe directly; an .exe runs directly.
    //   2. Anything else runs through `cmd.exe /d /s /c "…"`, every argument quoted and its cmd.exe metacharacters escaped.
    // Linux has no shims: npm links the command's name to its .js file. See "Linux" below.
    public static class CliLauncher
    {
        static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public static string NpmGlobal => Path.Combine(AppData, "npm");

        static bool IsBatch(string file) =>
            file != null && (file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        static IEnumerable<string> PathDirs() =>
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(d => d.Trim().Trim('"')).Where(d => d != "");

        // ---------------- Linux ----------------
        // Where installers put commands for one person. An app started from the desktop menu doesn't get the PATH that
        // ~/.bashrc builds, so nvm's node and npm's global commands have to be looked for here.
        internal static IEnumerable<string> UserBins(string home)
        {
            yield return Path.Combine(home, ".local", "bin");          // Claude Code's own installer
            yield return Path.Combine(home, ".opencode", "bin");       // OpenCode's own installer
            yield return Path.Combine(home, ".npm-global", "bin");     // npm config set prefix ~/.npm-global
            foreach (var bin in NvmBins(Path.Combine(home, ".nvm"))) yield return bin;
            yield return Path.Combine(home, ".volta", "bin");
            yield return Path.Combine(home, ".bun", "bin");
            yield return Path.Combine(home, ".local", "share", "pnpm");
            yield return Path.Combine(home, ".local", "share", "mise", "shims");
            yield return "/home/linuxbrew/.linuxbrew/bin";
            yield return "/usr/local/bin";
            yield return "/usr/bin";
        }

        // nvm keeps one bin folder per Node version: newest first (v22 before v9).
        static IEnumerable<string> NvmBins(string nvm)
        {
            try
            {
                return new DirectoryInfo(Path.Combine(nvm, "versions", "node")).GetDirectories()
                    .OrderByDescending(d => Version.TryParse(d.Name.TrimStart('v'), out var v) ? v : new Version(0, 0))
                    .Select(d => Path.Combine(d.FullName, "bin")).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        // A file that may be run. Windows goes by the extension instead, so there any file counts.
        internal static bool IsExecutable(string file)
        {
            try
            {
                return File.Exists(file) && (OperatingSystem.IsWindows() ||
                    (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        internal static string FindIn(string name, IEnumerable<string> dirs) =>
            dirs.Select(d => Path.Combine(d, name)).FirstOrDefault(IsExecutable);

        // What to start for a command found on Linux: the file itself or, when it's a link to an npm package's .js, that
        // script and the node to run it with. The node beside the link comes first: nvm keeps the two together.
        internal static (string Program, string Script) UnixCommand(string file)
        {
            if (file == null) return (null, null);
            var target = file;
            try { target = File.ResolveLinkTarget(file, returnFinalTarget: true)?.FullName ?? file; } catch (IOException) { }
            if (!IsScript(target)) return (file, null);
            var beside = Path.Combine(Path.GetDirectoryName(file) ?? "", "node");
            return (IsExecutable(beside) ? beside : FindNode(), target);
        }

        // Why a command can't run on Linux, or null when it can.
        internal static string UnixProblem(string name, string what, string install)
        {
            if (Find(name) is not string file) return $"{what} was not found. Install it with: {install}";
            return UnixCommand(file).Program == null ? $"Node.js was not found, and {what} needs it." : null;
        }

        // Puts the folders of the program and of node on the child's PATH, for commands that start others by name.
        static void AddToPath(ProcessStartInfo psi)
        {
            psi.Environment.TryGetValue("PATH", out var path);
            var have = (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            var add = new[] { Path.GetDirectoryName(psi.FileName), Path.GetDirectoryName(FindNode()) }
                .Where(d => !string.IsNullOrEmpty(d) && !have.Contains(d)).Distinct();
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, add.Concat(have));
        }

        // ---------------- both ----------------
        public static string FindNode()
        {
            if (!OperatingSystem.IsWindows()) return Find("node");
            foreach (var dir in PathDirs())
            {
                try { var p = Path.Combine(dir, "node.exe"); if (File.Exists(p)) return p; } catch { }
            }
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
            return File.Exists(pf) ? pf : null;
        }

        // Makes psi start an npm-installed CLI, before any arguments it already has. windowsScript finds its .js there.
        internal static void Use(ProcessStartInfo psi, string name, Func<string> windowsScript, string missing)
        {
            var (program, script) = OperatingSystem.IsWindows() ? (FindNode(), windowsScript() ?? throw new InvalidOperationException(missing)) : UnixCommand(Find(name));
            psi.FileName = program ?? throw new InvalidOperationException(missing);
            if (script != null) psi.ArgumentList.Insert(0, script);
        }

        // The CLI called name. Windows: name.exe on PATH, then name.cmd / name.bat on PATH, then the npm global folder
        // (%APPDATA%\npm). Linux: an executable on PATH, then in the usual folders for one person's installs.
        public static string Find(string name)
        {
            if (!OperatingSystem.IsWindows()) return FindIn(name, PathDirs().Concat(UserBins(Platform.Home)));
            foreach (var ext in new[] { ".exe", ".cmd", ".bat" })
                foreach (var dir in PathDirs())
                {
                    try { var p = Path.Combine(dir, name + ext); if (File.Exists(p)) return p; } catch { }
                }
            foreach (var ext in new[] { ".cmd", ".exe" })
            {
                var p = Path.Combine(NpmGlobal, name + ext);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        static readonly Regex ShimTarget = new(@"""%~?dp0%?\\?([^""%*]+)""", RegexOptions.Compiled);

        // What a package manager's .cmd shim runs (a .js, .exe or another shim), or null when it isn't one we can read.
        internal static string ReadShim(string shim)
        {
            try
            {
                if (!IsBatch(shim) || !File.Exists(shim) || new FileInfo(shim).Length > 64 * 1024) return null;
                var dir = Path.GetDirectoryName(Path.GetFullPath(shim));
                // npm: "%_prog%"  "%dp0%\node_modules\pkg\cli.js" %*  ·  older: "%~dp0\node_modules\…"  ·  an .exe target in newer cmd-shim
                var targets = ShimTarget.Matches(File.ReadAllText(shim))
                    .Select(m => m.Groups[1].Value.Trim())
                    .Where(rel => rel != "" && !Path.GetFileName(rel).Equals("node.exe", StringComparison.OrdinalIgnoreCase)
                                  && !Path.GetFileName(rel).Equals("node", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                for (var i = targets.Count - 1; i >= 0; i--)
                {
                    var full = Path.GetFullPath(Path.Combine(dir, targets[i]));
                    if (File.Exists(full)) return full;
                }
            }
            catch { }
            return null;
        }

        // The script or program a CLI path finally runs: a shim's target (following shims of shims), else the path itself.
        public static string Resolve(string file)
        {
            for (var depth = 0; depth < 4 && IsBatch(file); depth++)
            {
                var next = ReadShim(file);
                if (next == null) break;
                file = next;
            }
            return file;
        }

        static bool IsScript(string f) =>
            f != null && new[] { ".js", ".cjs", ".mjs" }.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase));

        // Call just before Process.Start. Leaves an .exe alone; makes a .cmd / .bat safe to start (see the top).
        public static void Prepare(ProcessStartInfo psi)
        {
            Profiles.CheckLaunch(psi);   // every agent CLI starts through here: only ever with this profile's folders
            if (psi.UseShellExecute) return;
            if (!OperatingSystem.IsWindows())
            {
                var (program, script) = UnixCommand(psi.FileName);
                if (script != null && program != null) { psi.FileName = program; psi.ArgumentList.Insert(0, script); }
                AddToPath(psi);
                return;
            }
            if (!IsBatch(psi.FileName)) return;
            var shim = psi.FileName;
            var target = Resolve(shim);
            if (target != null && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = target;
                return;
            }
            if (IsScript(target))
            {
                var local = Path.Combine(Path.GetDirectoryName(shim) ?? "", "node.exe");   // npm prefers a node.exe beside the shim
                var node = File.Exists(local) ? local : FindNode();
                if (node != null)
                {
                    psi.FileName = node;
                    psi.ArgumentList.Insert(0, target);
                    return;
                }
            }
            var args = psi.ArgumentList.ToList();
            psi.ArgumentList.Clear();
            psi.Arguments = CmdArguments(shim, args);
            psi.FileName = ComSpec();
        }

        static string ComSpec()
        {
            var c = Environment.GetEnvironmentVariable("ComSpec");
            return !string.IsNullOrEmpty(c) && File.Exists(c) ? c : Path.Combine(Environment.SystemDirectory, "cmd.exe");
        }

        // cmd.exe's metacharacters, each escaped with ^ (after the cross-spawn package, which npm itself relies on).
        static readonly Regex Meta = new(@"([()\][%!^""`<>&|;, *?])", RegexOptions.Compiled);

        // The arguments for `cmd.exe /d /s /c "<batch> <args>"`: each argument quoted for the program's own parser
        // (MSVCRT rules: backslashes before a quote doubled, quotes escaped), then its metacharacters escaped twice:
        // once for this cmd.exe line and once for the batch file's %* re-expansion. cmd.exe ends a command at a line
        // break, so line breaks inside an argument become spaces.
        internal static string CmdArguments(string batch, IEnumerable<string> args)
        {
            var sb = new StringBuilder("/d /s /c \"");
            sb.Append(Meta.Replace(Path.GetFullPath(batch), "^$1"));
            foreach (var a in args)
            {
                var s = Regex.Replace(a ?? "", @"\r\n|\r|\n", " ");
                s = Regex.Replace(s, @"(\\*)""", m => m.Groups[1].Value + m.Groups[1].Value + "\\\"");
                s = Regex.Replace(s, @"(\\+)$", m => m.Groups[1].Value + m.Groups[1].Value);
                s = "\"" + s + "\"";
                s = Meta.Replace(s, "^$1");
                s = Meta.Replace(s, "^$1");
                sb.Append(' ').Append(s);
            }
            return sb.Append('"').ToString();
        }

        // The entry script of an npm-installed CLI found as name.cmd on PATH or in %APPDATA%\npm, or null.
        public static string NpmScript(string name)
        {
            var file = Find(name);
            if (!IsBatch(file)) return null;
            var target = Resolve(file);
            return IsScript(target) ? target : null;
        }
    }
}
