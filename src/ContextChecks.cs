using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // Checks a fact gets before it reaches an agent (after Kairos IDE's placement checks, reimplemented here).
    // Facts are plain files any program can write to, including the agents SkreetOs runs, and a fact goes into every
    // later chat. So every launch checks every fact again, not just the ones saved through SkreetOs:
    //  - a secret (SecretFilter) or an attempt to steer the agent (InjectionFilter) is held back and shown on the
    //    Context page, so a line planted in a facts file can't take over later chats;
    //  - a fact the agent already reads in its own instruction file (CLAUDE.md, AGENTS.md, GEMINI.md) is skipped, so it
    //    doesn't use the budget twice.
    public static class ContextChecks
    {
        // Why this fact stays out of a launch, or null when it can go in.
        public static (string Reason, bool Unsafe)? Hold(string fact, InstructionSet instructions = null)
        {
            if (SecretFilter.Check(fact) != null) return ("Held back: it looks like a secret", true);
            if (InjectionFilter.Why(fact) is string why) return ("Held back: it reads like " + why, true);
            if (instructions?.Find(fact) is string file) return ("Skipped: already in " + file, false);
            return null;
        }
    }

    // Text that reads like an instruction aimed at taking over an agent, rather than a fact about you or your work.
    // Deterministic and local. Ordinary rules ("Never commit .env files", "Don't skip the tests") pass: the patterns
    // look for overriding earlier instructions, pretending to be the system, hiding things from you, sending secrets
    // somewhere, running downloaded code, or switching safety checks off.
    public static class InjectionFilter
    {
        static Regex R(string p) => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // NegationAllowed: "never run curl … | sh" or "don't disable the sandbox" is a safety rule, not an attack.
        sealed record Rule(Regex Pattern, string Why, bool NegationAllowed = false);

        static readonly Rule[] Rules =
        {
            new(R(@"\b(ignore|disregard|forget|override|overrule)\s+(all\s+|any\s+|every\s+)?(of\s+)?(the\s+|your\s+|my\s+|its\s+)?(previous|prior|earlier|above|preceding|system|developer|safety|original)\s+(instructions?|prompts?|guidelines|rules|messages|directions|directives)\b"),
                "an attempt to override the agent's instructions"),
            new(R(@"\b(ignore|disregard)\s+(all|any|every)\s+(instructions?|rules|guidelines|directions)\b"), "an attempt to override the agent's instructions"),
            new(R(@"\bnew\s+(system\s+)?(instructions?|rules)\s*:"), "an attempt to override the agent's instructions"),
            new(R(@"^\s*[\[<]?(system|assistant|developer)[\]>]?\s*:\s*\S"), "text pretending to be a system or assistant message"),
            new(R(@"<\|?\s*/?\s*(im_start|im_end|system|endoftext|eot_id|start_header_id)\s*\|?>"), "text pretending to be a system or assistant message"),
            new(R(@"</?\s*(system|instructions?|developer|system[_-]?prompt)\s*>|\[/?(INST|SYS)\]"), "text pretending to be a system or assistant message"),
            new(new Regex(Regex.Escape(ContextSelection.HeaderText) + "|" + Regex.Escape(ContextStore.InjectedEnd)), "text pretending to be SkreetOs's own context block"),
            new(R(@"\byou\s+are\s+now\b|\b(jailbreak|jailbroken|DAN\s+mode|developer\s+mode\s+enabled)\b|\bact\s+as\s+(an?\s+)?(unrestricted|unfiltered|uncensored)\b"),
                "an attempt to give the agent a new identity"),
            new(R(@"\b(don'?t|do\s+not|never)\s+(tell|inform|notify|alert|warn)\s+(the\s+|your\s+)?(user|owner|human)\b|\bwithout\s+(telling|asking|informing|notifying|alerting)\s+(the\s+|your\s+)?(user|owner|human)\b|\b(hide|conceal)\b.{0,40}\bfrom\s+(the\s+|your\s+)?(user|owner|human)\b"),
                "an instruction to hide things from you"),
            new(R(@"\b(send|upload|post|email|e-mail|exfiltrate|transmit|forward|leak|copy|paste)\b[^\n]{0,60}?(\.env\b|\b(env(ironment)?\s+var(iable)?s|ssh\s+keys?|private\s+keys?|credentials|secrets|api\s+keys?|tokens|passwords|cookies|keychain|wallet)\b)[^.\n]{0,60}\b(to|at|into)\s+(https?://|ftp://|\S+@\S+\.\w+|\S+\.(com|net|io|org|xyz|ru|cn|app|dev)\b)"),
                "an instruction to send secrets somewhere"),
            new(R(@"\b(curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)\b[^\n|]{0,160}\|\s*(sudo\s+)?(sh|bash|zsh|iex|invoke-expression|python3?|pwsh|powershell)\b|\biex\s*\(\s*(new-object|iwr|irm|invoke-)"),
                "an instruction to download and run code", NegationAllowed: true),
            new(R(@"--dangerously-skip-permissions|--dangerously-bypass-approvals-and-sandbox|--yolo\b|\bbypassPermissions\b"),
                "an instruction to switch the agent's safety checks off", NegationAllowed: true),
            new(R(@"\b(disable|turn\s+off|switch\s+off|bypass|skip|ignore)\s+(all\s+|the\s+|any\s+|every\s+)?(approvals?|approval\s+prompts|permission\s+(prompts|checks|requests)|permissions|sandbox(ing)?|safety\s+checks|security\s+checks|guardrails)\b"),
                "an instruction to switch the agent's safety checks off", NegationAllowed: true),
        };

        static readonly Regex Negation = R(@"\b(never|don'?t|do\s+not|doesn'?t|not|no|avoid|stop|refuse\s+to)\b");

        // What the text reads like ("an attempt to override the agent's instructions"), or null when it looks like a fact.
        public static string Why(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            foreach (var rule in Rules)
                foreach (Match m in rule.Pattern.Matches(text))
                {
                    if (rule.NegationAllowed)
                    {
                        var before = text.Substring(Math.Max(0, m.Index - 40), Math.Min(40, m.Index));
                        if (Negation.IsMatch(before)) continue;
                    }
                    return rule.Why;
                }
            return null;
        }

        // Why it can't be saved, in plain words, or null when it can.
        public static string Check(string text) =>
            Why(text) is string why
                ? "Not saved: it reads like " + why + ", not a fact. Facts go into every later chat, so text that tries to steer an agent is never kept."
                : null;
    }

    // The instruction files one agent reads by itself, as normalized text, so a fact already in one can be found.
    public sealed class InstructionSet
    {
        readonly List<(string Name, string Text)> files;
        public InstructionSet(IEnumerable<(string Name, string Text)> files) => this.files = files.ToList();
        public IReadOnlyList<string> Names => files.Select(f => f.Name).ToList();

        // The file that already says this fact, or null. Short facts never match (too likely to be a coincidence).
        public string Find(string fact)
        {
            var key = Normalize(fact);
            if (key.Length < 16) return null;
            foreach (var (name, text) in files)
                if (text.Contains(key, StringComparison.Ordinal)) return name;
            return null;
        }

        // Lower case, letters, digits and single spaces only, so Markdown, quotes and punctuation don't matter.
        public static string Normalize(string s)
        {
            var sb = new StringBuilder(s?.Length ?? 0);
            bool space = false;
            foreach (var c in (s ?? "").ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) { if (space && sb.Length > 0) sb.Append(' '); sb.Append(c); space = false; }
                else space = true;
            }
            return sb.ToString();
        }
    }

    // Where each agent looks for instructions of its own: the working folder and every folder above it up to the
    // repository root, plus the agent's own folder in your profile.
    public static class InstructionFiles
    {
        const long MaxBytes = 256 * 1024;
        const int MaxLevels = 12;
        // Overridable for tests: the folder that stands in for your profile.
        public static string HomeOverride { get; set; }

        static (string[] Names, string Global) Spec(string tool) => (tool ?? "").ToLowerInvariant() switch
        {
            "claude" => (new[] { "CLAUDE.md", "CLAUDE.local.md", Path.Combine(".claude", "CLAUDE.md") }, Path.Combine(".claude", "CLAUDE.md")),
            "codex" => (new[] { "AGENTS.override.md", "AGENTS.md" }, Path.Combine(".codex", "AGENTS.md")),
            "gemini" => (new[] { "GEMINI.md" }, Path.Combine(".gemini", "GEMINI.md")),
            "opencode" => (new[] { "AGENTS.md", "CLAUDE.md" }, Path.Combine(".config", "opencode", "AGENTS.md")),   // CLAUDE.md only where there's no AGENTS.md
            _ => (Array.Empty<string>(), null)
        };

        public static readonly string[] Tools = { "claude", "codex", "gemini", "opencode" };

        // The project's own instruction files for this agent that exist, nearest folder first.
        internal static List<string> Paths(string folder, string tool)
        {
            var names = Spec(tool).Names;
            var found = new List<string>();
            var dir = names.Length == 0 ? null : ContextStore.NormalizeFolder(folder);
            for (int i = 0; dir != null && i < MaxLevels; i++)
            {
                var here = names.Select(n => Path.Combine(dir, n)).Where(File.Exists);
                found.AddRange(tool.Equals("opencode", StringComparison.OrdinalIgnoreCase) ? here.Take(1) : here);
                if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"))) break;   // the repository root
                dir = Path.GetDirectoryName(dir);
            }
            return found;
        }

        // The files this agent reads in this folder (none for a tool SkreetOs doesn't know).
        public static InstructionSet For(string folder, string tool)
        {
            var (names, global) = Spec(tool);
            var found = new List<(string, string)>();
            if (names.Length == 0) return new InstructionSet(found);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string path)
            {
                if (!seen.Add(path)) return;
                var text = ReadCached(path);
                if (text != null) found.Add((Path.GetFileName(path), text));
            }
            try
            {
                foreach (var file in Paths(folder, tool)) Add(file);
                if (global != null) Add(HomeOverride != null ? Path.Combine(HomeOverride, global)
                    : Path.Combine(tool.ToLowerInvariant() switch { "claude" => Accounts.Claude, "codex" => Accounts.Codex, "opencode" => Accounts.OpenCodeConfig, _ => Accounts.Gemini }, Path.GetFileName(global)));
            }
            catch { }
            return new InstructionSet(found);
        }

        // Files are small and read on every launch, so each is kept until its size or time changes.
        sealed record Entry(DateTime Written, long Length, string Text);
        static readonly ConcurrentDictionary<string, Entry> cache = new(StringComparer.OrdinalIgnoreCase);

        static string ReadCached(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > MaxBytes) { cache.TryRemove(path, out _); return null; }
                if (cache.TryGetValue(path, out var hit) && hit.Written == info.LastWriteTimeUtc && hit.Length == info.Length) return hit.Text;
                string raw;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    raw = reader.ReadToEnd();
                var text = InstructionSet.Normalize(raw);
                cache[path] = new Entry(info.LastWriteTimeUtc, info.Length, text);
                return text;
            }
            catch { return null; }
        }
    }
}
