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
    public static class CliLauncher
    {
        static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public static string NpmGlobal => Path.Combine(AppData, "npm");

        static bool IsBatch(string file) =>
            file != null && (file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        static IEnumerable<string> PathDirs() =>
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(d => d.Trim().Trim('"')).Where(d => d != "");

        // The CLI called name: name.exe on PATH, then name.cmd / name.bat on PATH, then the npm global folder (%APPDATA%\npm).
        public static string Find(string name)
        {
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
            if (psi.UseShellExecute || !IsBatch(psi.FileName)) return;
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
                var node = File.Exists(local) ? local : EccTools.FindNode();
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
