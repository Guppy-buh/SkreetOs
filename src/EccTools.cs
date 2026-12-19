using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    public class EccCommand
    {
        public string Label { get; set; }
        public string[] Args { get; set; }
        public string Help { get; set; }
        public bool Interactive { get; set; }
    }

    // Runs ECC's own CLI (the ecc-universal npm package). No web server: commands run as
    // short-lived processes, either captured into the app or opened in a terminal window.
    public static class EccTools
    {
        public const string PackageSpec = "ecc-universal@2.2.3";

        public static readonly List<EccCommand> Checks = new List<EccCommand>
        {
            new EccCommand { Label = "Status", Args = new[] { "status" }, Help = "Summary of ECC's state store: installs, sessions, work items." },
            new EccCommand { Label = "Doctor", Args = new[] { "doctor" }, Help = "Finds missing or changed ECC-managed files." },
            new EccCommand { Label = "What's installed", Args = new[] { "list-installed" }, Help = "Shows what ECC has installed for this context." },
            new EccCommand { Label = "ECC sessions", Args = new[] { "sessions" }, Help = "Lists sessions from ECC's state store." },
            new EccCommand { Label = "Work items", Args = new[] { "work-items" }, Help = "Linked Linear / GitHub / handoff work items." },
            new EccCommand { Label = "Catalog", Args = new[] { "catalog" }, Help = "Install profiles and component IDs you can add." },
            new EccCommand { Label = "Loop check", Args = new[] { "loop-status" }, Help = "Looks through Claude transcripts for stuck loops and unanswered tool calls." },
            new EccCommand { Label = "Security scan", Args = new[] { "security-ioc-scan" }, Help = "Scans dependencies and AI-tool startup files for known supply-chain attack signs." },
        };

        public static readonly List<EccCommand> Interactive = new List<EccCommand>
        {
            new EccCommand { Label = "Guided setup (Claude Code)", Args = new[] { "setup" }, Interactive = true, Help = "Installs or updates the ECC plugin for Claude Code. Asks you questions." },
            new EccCommand { Label = "Multi-tool install", Args = new[] { "install", "--guided" }, Interactive = true, Help = "Installs ECC for Codex, OpenCode, Cursor and others too." },
            new EccCommand { Label = "Repair", Args = new[] { "repair" }, Interactive = true, Help = "Restores missing or changed ECC files." },
            new EccCommand { Label = "Update", Args = new[] { "auto-update" }, Interactive = true, Help = "Pulls the latest ECC and reinstalls what you have." },
            new EccCommand { Label = "Uninstall", Args = new[] { "uninstall" }, Interactive = true, Help = "Removes the files ECC installed." },
        };

        static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        public static string FindNode()
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    var p = Path.Combine(dir.Trim().Trim('"'), "node.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
            return File.Exists(pf) ? pf : null;
        }

        public static string FindNpm()
        {
            var node = FindNode();
            if (node == null) return null;
            var npm = Path.Combine(Path.GetDirectoryName(node), "npm.cmd");
            return File.Exists(npm) ? npm : null;
        }

        // Where `npm install -g ecc-universal` puts ECC's CLI.
        public static string FindScript()
        {
            var custom = App.Config?.EccScriptPath;
            if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom)) return custom;
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "ecc-universal", "scripts", "ecc.js"),
                Path.Combine(Path.GetDirectoryName(FindNode() ?? "") ?? "", "node_modules", "ecc-universal", "scripts", "ecc.js"),
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        public static string InstalledVersion()
        {
            var script = FindScript();
            if (script == null) return null;
            try
            {
                var pkg = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(script)), "package.json");
                var m = Regex.Match(File.ReadAllText(pkg), "\"version\"\\s*:\\s*\"([^\"]+)\"");
                return m.Success ? m.Groups[1].Value : "installed";
            }
            catch { return "installed"; }
        }

        public static bool ClaudePluginInstalled()
        {
            try
            {
                var f = Path.Combine(Home, ".claude", "plugins", "installed_plugins.json");
                if (File.Exists(f) && Regex.IsMatch(File.ReadAllText(f), "\"ecc@[^\"]*\"")) return true;
                var settings = Path.Combine(Home, ".claude", "settings.json");
                return File.Exists(settings) && Regex.IsMatch(File.ReadAllText(settings), "\"ecc@ecc\"\\s*:\\s*true");
            }
            catch { return false; }
        }

        static readonly Regex Ansi = new Regex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07]*\x07", RegexOptions.Compiled);

        // Run a read-only ECC command and capture its output. Arguments are passed as a list
        // straight to node.exe (no shell), so a typed query can't run anything else.
        public class RunResult
        {
            public string Text { get; set; }
            public int? ExitCode { get; set; }   // null when it didn't finish (stopped, timed out or couldn't start)
            public bool Cancelled { get; set; }
        }

        public static async Task<string> RunCaptured(IEnumerable<string> args, string workingDir = null, int timeoutSec = 120)
        {
            var r = await Run(args, CancellationToken.None, workingDir, timeoutSec);
            return r.Text + (r.ExitCode != null ? $"\n\n[exit code {r.ExitCode}]" : "");
        }

        // Same as RunCaptured, but can be stopped and reports the exit code separately.
        public static async Task<RunResult> Run(IEnumerable<string> args, CancellationToken cancel, string workingDir = null, int timeoutSec = 120)
        {
            var node = FindNode();
            var script = FindScript();
            if (node == null) return new RunResult { Text = "Node.js was not found. Install Node.js 18 or newer first." };
            if (script == null) return new RunResult { Text = "ECC's command-line tool is not installed. Click \"Install ECC CLI\" first." };

            var psi = new ProcessStartInfo(node)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Directory.Exists(workingDir ?? "") ? workingDir : Home
            };
            psi.ArgumentList.Add(script);
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["NO_COLOR"] = "1";
            psi.Environment["FORCE_COLOR"] = "0";
            psi.Environment["CI"] = "1"; // tells interactive prompts not to wait for input

            using var p = new Process { StartInfo = psi };
            var sb = new StringBuilder();
            p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.Start();
            p.StandardInput.Close();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            bool finished;
            try { finished = await p.WaitForExitAsync(cancel).WaitAsync(TimeSpan.FromSeconds(timeoutSec)).ContinueWith(t => t.IsCompletedSuccessfully); }
            catch { finished = false; }
            bool cancelled = cancel.IsCancellationRequested;
            if (!finished)
            {
                try { p.Kill(true); } catch { }
                lock (sb) sb.AppendLine(cancelled ? "\n[Stopped]" : $"\n[Stopped after {timeoutSec} seconds]");
            }
            else p.WaitForExit();
            string text; lock (sb) text = sb.ToString();
            text = Ansi.Replace(text, "").TrimEnd();
            return new RunResult { Text = text == "" ? "(no output)" : text, ExitCode = finished ? p.ExitCode : (int?)null, Cancelled = cancelled };
        }

        // Interactive commands open in their own terminal window, so you answer ECC's questions yourself.
        public static void OpenInTerminal(EccCommand cmd, string workingDir = null)
        {
            var node = FindNode();
            var script = FindScript();
            if (node == null || script == null) throw new InvalidOperationException("Install ECC CLI first.");
            var line = $"title ECC {cmd.Label} && \"{node}\" \"{script}\" {string.Join(" ", cmd.Args)} & echo. & pause";
            StartCmd(line, workingDir);
        }

        public static void InstallCli()
        {
            var npm = FindNpm();
            if (npm == null) throw new InvalidOperationException("npm was not found. Install Node.js 18 or newer first.");
            StartCmd($"title Install ECC CLI && \"{npm}\" install -g {PackageSpec} & echo. & echo When it says 'added', go back to SkreetOs and click Check again. & pause", null);
        }

        static void StartCmd(string line, string workingDir)
        {
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = true, WorkingDirectory = Directory.Exists(workingDir ?? "") ? workingDir : Home };
            psi.Arguments = "/c \"" + line + "\"";
            Process.Start(psi);
        }
    }
}
