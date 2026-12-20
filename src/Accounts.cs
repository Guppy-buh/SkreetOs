using System;
using System.Collections.Generic;
using System.IO;

namespace SkreetOs
{
    // The folders where the agent CLIs keep their sign-ins, settings and chats, per profile.
    //   Personal: the CLIs' own, ~/.claude, ~/.codex and ~/.gemini (or wherever their variables already point).
    //   Work:     <Work data folder>/accounts/{claude,codex,gemini}.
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
        // OpenCode is only read, never started, so Work just gets folders of its own to look in.
        public static string OpenCodeData => Work ? Path.Combine(Root, "opencode", "data") : Path.Combine(Platform.Home, ".local", "share", "opencode");
        public static string OpenCodeConfig => Work ? Path.Combine(Root, "opencode", "config") : Path.Combine(Platform.Home, ".config", "opencode");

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
