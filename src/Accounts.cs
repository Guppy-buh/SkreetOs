using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace SkreetOs
{
    // The folders where the agent CLIs keep their sign-ins, settings and chats, per profile.
    //   Personal: the CLIs' own, ~/.claude, ~/.codex and ~/.gemini (or wherever their variables already point).
    //   Work:     <Work data folder>/accounts/{claude,codex,gemini,opencode}.
    // For Work the CLIs' own variables are set on SkreetOs itself, so every agent, helper and terminal it starts inherits
    // them. SkreetOs never copies a sign-in: you sign in to each CLI once per profile, in one of SkreetOs's terminals.
    public static class Accounts
    {
        static readonly (string Variable, string Folder)[] Variables =
        {
            ("CLAUDE_CONFIG_DIR", "claude"), ("CODEX_HOME", "codex"), ("GEMINI_CLI_HOME", "gemini")
        };
        static Dictionary<string, string> before;   // the variables as they were before Apply

        static string Root => Path.Combine(Platform.DataDir, "accounts");
        static bool Work => Profiles.Current == Profile.Work;
        static string Set(string variable) => Environment.GetEnvironmentVariable(variable) is string v && Path.IsPathFullyQualified(v) ? v : null;

        public static string Claude => Work ? Path.Combine(Root, "claude") : Set("CLAUDE_CONFIG_DIR") ?? Path.Combine(Platform.Home, ".claude");
        // Claude Code keeps this file beside ~/.claude, but inside a folder its variable names.
        public static string ClaudeJson => Work || Set("CLAUDE_CONFIG_DIR") != null ? Path.Combine(Claude, ".claude.json") : Path.Combine(Platform.Home, ".claude.json");
        public static string Codex => Work ? Path.Combine(Root, "codex") : Set("CODEX_HOME") ?? Path.Combine(Platform.Home, ".codex");
        // Gemini's variable names the folder that holds .gemini.
        public static string Gemini => Path.Combine(Work ? Path.Combine(Root, "gemini") : Set("GEMINI_CLI_HOME") ?? Platform.Home, ".gemini");

        // ---------------- OpenCode ----------------
        // OpenCode has no variable of its own for its folders, only the XDG ones, and it adds "opencode" to each. Git and
        // others read those too, so for Work they're set on OpenCode alone (UseOpenCode), not on SkreetOs. That's also why a
        // plain `opencode` in a Work terminal would be Personal's: use OpenCodeProvider.SignInCommand.
        static readonly (string Variable, string Folder, string Usual)[] Xdg =
        {
            ("XDG_DATA_HOME", "data", ".local/share"), ("XDG_CONFIG_HOME", "config", ".config"),
            ("XDG_STATE_HOME", "state", ".local/state"), ("XDG_CACHE_HOME", "cache", ".cache")
        };
        static string OpenCodeFolder((string Variable, string Folder, string Usual) x) =>
            Path.Combine(Work ? Path.Combine(Root, "opencode", x.Folder) : Set(x.Variable) ?? Path.Combine(Platform.Home, Path.Combine(x.Usual.Split('/'))), "opencode");

        public static string OpenCodeData => OpenCodeFolder(Xdg[0]);      // chats and sign-ins, in opencode.db
        public static string OpenCodeConfig => OpenCodeFolder(Xdg[1]);

        // Personal's OpenCode folders, for Work to stay out of. ~/.opencode holds settings and plugins too.
        internal static IEnumerable<string> PersonalOpenCode()
        {
            foreach (var x in Xdg) yield return Path.Combine(Platform.Home, Path.Combine(x.Usual.Split('/')), "opencode");
            yield return Path.Combine(Platform.Home, ".opencode");
            // Or where the computer account's own variables put them. Not when they lead to Work's: a terminal where you signed in to Work has those.
            foreach (var x in Xdg) if (Elsewhere(x.Variable) is string moved) yield return Path.Combine(moved, "opencode");
            foreach (var name in new[] { "OPENCODE_DB", "OPENCODE_CONFIG", "OPENCODE_CONFIG_DIR" }) if (Elsewhere(name) is string own) yield return own;

            static string Elsewhere(string variable)
            {
                if (Environment.GetEnvironmentVariable(variable) is not string path || !Path.IsPathFullyQualified(path)) return null;
                var work = Path.GetFullPath(Platform.DataDirOf(Profile.Work)) + Path.DirectorySeparatorChar;
                return Path.GetFullPath(path).StartsWith(work, Platform.PathComparison) ? null : path;
            }
        }

        // The variables OpenCode has to start with for this profile: none for Personal.
        internal static List<(string Name, string Path)> OpenCodeFolders()
        {
            var list = new List<(string, string)>();
            if (Work) foreach (var x in Xdg) list.Add((x.Variable, Path.GetDirectoryName(OpenCodeFolder(x))));
            return list;
        }

        // Points one OpenCode launch at the profile's folders.
        internal static void UseOpenCode(ProcessStartInfo psi)
        {
            foreach (var x in Xdg) Profiles.CheckFolder(OpenCodeFolder(x));   // Personal started with a variable that leads into Work
            if (!Work)
            {
                foreach (var name in new[] { "OPENCODE_DB", "OPENCODE_CONFIG", "OPENCODE_CONFIG_DIR" })
                    if (psi.Environment.TryGetValue(name, out var path) && Path.IsPathFullyQualified(path ?? "")) Profiles.CheckFolder(path);
                return;
            }
            // Each of these could lead to another database, settings or server.
            foreach (var name in new List<string>(psi.Environment.Keys))
                if (name.StartsWith("OPENCODE_", StringComparison.OrdinalIgnoreCase)) psi.Environment.Remove(name);
            foreach (var (name, path) in OpenCodeFolders())
            {
                Directory.CreateDirectory(path);
                psi.Environment[name] = path;
            }
            // OpenCode also reads ~/.opencode (as a project's settings, from any folder below it) and ~/.claude: Personal's.
            psi.Environment["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1";
            psi.Environment["OPENCODE_DISABLE_CLAUDE_CODE"] = "1";
        }

        // Points this process, and so everything it starts, at the profile's accounts. Refuses when Personal was started
        // with a variable that leads into Work.
        internal static void Apply()
        {
            if (Work)
            {
                before ??= new();
                foreach (var (variable, folder) in Variables)
                {
                    before.TryAdd(variable, Environment.GetEnvironmentVariable(variable));
                    Environment.SetEnvironmentVariable(variable, Path.Combine(Root, folder));
                }
            }
            Check(Environment.GetEnvironmentVariable);
        }

        // Throws unless the account folders a program would start with are this profile's.
        internal static void Check(Func<string, string> variable)
        {
            foreach (var (name, folder) in Variables)
            {
                var value = variable(name);
                if (Work)
                {
                    if (!string.Equals(value, Path.Combine(Root, folder), Platform.PathComparison))
                        throw new ProfileException($"{name} doesn't point at Work's own account folder, so nothing was started.");
                }
                else if (!string.IsNullOrEmpty(value) && Profiles.Refusal(value) is string why)
                    throw new ProfileException($"{name} points into the other profile, so nothing was started. {why}");
            }
        }

        // Work's folders, just before they're needed: Codex won't start without its own.
        internal static void Create()
        {
            if (Work) foreach (var (_, folder) in Variables) Directory.CreateDirectory(Path.Combine(Root, folder));
        }

        internal static void Restore()
        {
            if (before != null) foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value);
            before = null;
        }
    }
}
