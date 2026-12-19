using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // A fact SkreetOs thinks is worth keeping. It is only ever shown as a suggestion: nothing is saved until you click Save.
    public sealed class FactSuggestion
    {
        public string Text { get; set; }        // what will be saved (you can edit it first)
        public string Original { get; init; }   // as suggested; what Dismiss remembers
        public FactScope Scope { get; set; }
        public string Folder { get; init; }     // the folder whose project facts apply when it was suggested
        public string Task { get; init; }       // the task the pane works on, or null
        public string Trigger { get; init; }    // the words that made it look durable, for the decision log
    }

    // Capture, after Kairos IDE's context engine: picks durable statements (rules, preferences, decisions) out of
    // the prompt YOU typed. Only your own words are read, never agent replies, tool output or file contents, so
    // instructions hidden in a file can't plant facts that steer later agents. Local, fast and deterministic.
    public static class ContextCapture
    {
        public const int MaxSuggestions = 2;
        public const int MaxChars = 160;

        // Words that mark a statement as lasting. Strong ones are enough by themselves.
        static readonly (Regex Pattern, string Name)[] Strong =
        {
            (R(@"\bfrom now on\b"), "from now on"),
            (R(@"\bgoing forward\b"), "going forward"),
            (R(@"\balways\b"), "always"),
            (R(@"\bnever\b"), "never"),
            (R(@"\bremember\b"), "remember"),
            (R(@"\bprefer(s|red)?\b"), "prefer"),
            (R(@"\bI (really |also )?like\b"), "I like"),
            (R(@"\bdefault to\b"), "default to"),
            (R(@"\bwe use\b|\bwe('re|’re| are) using\b"), "we use"),
            (R(@"\buse\b.{1,60}\binstead of\b"), "use … instead of …"),
        };

        // Weaker ones: often a one-off instruction, so they need more evidence (see Durable).
        static readonly (Regex Pattern, string Name)[] Weak =
        {
            (R(@"\b(don'?t|don’t|do not)\b"), "don't"),
            (R(@"\bI (really |also )?want\b"), "I want"),
            (R(@"\bmake sure\b"), "make sure"),
        };

        // Words that make a weak statement general rather than about the task at hand.
        static readonly Regex General = R(@"\b(all|every|each|any|anything|whenever|by default|in general|generally|consistently|everywhere|across)\b");
        // Words that tie a statement to this moment or this one thing.
        static readonly Regex OneOff = R(@"\b(this|that|these|those|it|yet|now|today|tonight|tomorrow|anymore|again|here|for now|right now|this time|last time|above|below)\b");
        // For strong words, a narrower list: "that" and "it" are too common in lasting rules ("Remember that we…").
        static readonly Regex StrongOneOff = R(@"\b(this|these|those|yet|now|today|tonight|tomorrow|anymore|again|here|above|below)\b");
        // Phrases with one-off words in them that still describe something lasting.
        static readonly Regex NotOneOff = R(@"\bfrom now on\b|\b(this|these)\s+(project|projects|repo|repos|repository|codebase|code base|app|application|solution|folder|workspace|team)\b");
        // Not a rule: chat filler and reports about something going wrong.
        static readonly Regex NotARule = R(@"\bnever ?mind\b|\b(don'?t|don’t|do not)\s+(worry|know|think|understand|care|see|get it|mind|remember)\b|" +
                                           @"\b(it|this|that|which|everything|nothing)\s+(\w+\s+)?(always|never)\b|" +
                                           @"\b(crash|crashes|crashed|crashing|broken|breaks|fails|failed|failing|stack ?trace|doesn'?t work|isn'?t working|not working)\b");
        static readonly Regex QuestionStart = R(@"^(what|why|how|where|who|whom|which|whose|is|are|was|were|am|does|did)\b");
        static readonly Regex Fluff = R(@"^(please|pls|plz|kindly|also|and|but|so|ok|okay|hey|hi|btw|oh|just|now|then|actually|honestly|basically|alright|right|well)\b[\s,:;\-–—]*");
        static readonly Regex AskFluff = R(@"^(can|could|would|will) you( please)?\s+");
        static readonly Regex LeadIn = R(@"^(from now on|going forward|remember that|remember:|note that|fyi|for the record|for future reference)\b[\s,:;\-–—]*");
        static readonly Regex Bullet = new Regex(@"^\s*([-*•>]|\d+[.)])\s+");

        static Regex R(string p) => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Suggestions for one prompt: at most two, none that are already saved, dismissed or look like secrets.
        public static List<FactSuggestion> Suggest(string typed, string folder, string task = null)
        {
            var result = new List<FactSuggestion>();
            if (string.IsNullOrWhiteSpace(typed)) return result;
            var text = typed.Trim();
            // A slash command ("/skill …", "$skill …") is a tool call, not a statement about you.
            if (Regex.IsMatch(text, @"^[/$][A-Za-z]")) return result;

            var existing = new HashSet<string>(StringComparer.Ordinal);
            var user = ContextStore.ReadUser();
            var project = folder == null ? null : ContextStore.ReadProject(folder);
            var taskFile = task == null ? null : ContextStore.ReadTask(task);
            foreach (var f in user.Facts.Concat(project?.Facts ?? new List<Fact>()).Concat(taskFile?.Facts ?? new List<Fact>()))
                existing.Add(ContextStore.Normalize(f.Text));
            var dismissed = ContextStore.Dismissed();
            List<string> tech = null;   // read only once a sentence qualifies

            foreach (var sentence in Sentences(text))
            {
                if (result.Count >= MaxSuggestions) break;
                var candidate = Candidate(sentence, out var trigger);
                if (candidate == null) continue;
                var scope = LooksLikeProject(candidate, folder, () => tech ??= ProjectWords(folder)) ? FactScope.Project : FactScope.User;   // never waits on the disk
                if ((SecretFilter.Check(candidate) ?? InjectionFilter.Check(candidate)) is string why)
                {
                    ContextStore.Log("refused", scope, "Not suggested: " + why.Replace("Not saved: ", ""));
                    continue;
                }
                var key = ContextStore.Normalize(candidate);
                if (existing.Contains(key) || dismissed.Contains(key) || result.Any(r => ContextStore.Normalize(r.Text) == key)) continue;
                result.Add(new FactSuggestion { Text = candidate, Original = candidate, Scope = scope, Folder = folder, Task = ContextStore.NormalizeTask(task), Trigger = trigger });
            }
            return result;
        }

        // The prompt split into sentences: code blocks, quoted lines and pasted output are left out.
        static IEnumerable<string> Sentences(string text)
        {
            text = Regex.Replace(text, @"```.*?(```|$)", "\n", RegexOptions.Singleline);
            text = text.Replace("\r\n", "\n");
            var cut = text.IndexOf("\n\nAttached files:", StringComparison.Ordinal);
            if (cut >= 0) text = text.Substring(0, cut);
            foreach (var rawLine in text.Split('\n'))
            {
                if (rawLine.StartsWith("    ") || rawLine.StartsWith("\t") || rawLine.TrimStart().StartsWith(">")) continue;
                var line = Bullet.Replace(rawLine, "").Trim();
                if (line == "") continue;
                // Split after . ! ? ; but not after "e.g.", "i.e.", "etc.", "vs." or "cf.".
                foreach (var s in Regex.Split(line, @"(?<=[.!?;])(?<!\b(?:e\.g|i\.e|etc|vs|cf)\.)\s+(?=\S)", RegexOptions.IgnoreCase))
                    if (s.Trim() != "") yield return s.Trim();
            }
        }

        // The sentence as a fact, or null when it doesn't look like a lasting rule, preference or decision.
        static string Candidate(string sentence, out string trigger)
        {
            trigger = null;
            var s = sentence.Trim();
            if (s.EndsWith("?") || s.Contains("?")) return null;              // a question
            for (int i = 0; i < 4; i++)                                          // "please", "can you", "ok so" …
            {
                var before = s;
                s = AskFluff.Replace(Fluff.Replace(s, ""), "");
                if (s == before) break;
            }
            if (QuestionStart.IsMatch(s)) return null;                         // a question without its "?"
            if (NotARule.IsMatch(s)) return null;

            var strong = Strong.FirstOrDefault(r => r.Pattern.IsMatch(s));
            if (strong.Pattern != null)
            {
                // "Always show me the diff this time" or "use X instead of Y here" is about the task at hand, unless
                // a general word says otherwise. "From now on" and "this project/repo" don't count as one-off.
                var rest = NotOneOff.Replace(s, " ");
                if (StrongOneOff.IsMatch(rest) && !General.IsMatch(rest)) return null;
                trigger = strong.Name;
            }
            else
            {
                var weak = Weak.FirstOrDefault(r => r.Pattern.IsMatch(s));
                if (weak.Pattern == null) return null;
                // "Don't use emojis" is a rule; "don't change this file yet" is about the task at hand.
                var rest = NotOneOff.Replace(s, " ");
                bool ok = weak.Name == "don't" ? !OneOff.IsMatch(rest) : General.IsMatch(rest) && !OneOff.IsMatch(rest);
                if (!ok) return null;
                trigger = weak.Name;
            }

            // "From now on, use tabs." -> "Use tabs." The lead-in only says it lasts; a saved fact always does.
            var core = LeadIn.Replace(s, "").Trim();
            if (CountWords(core) < 3) core = s;
            core = Regex.Replace(core, @"\s+", " ").Trim().TrimEnd(';', ',', ':', ' ');
            if (core.Length < 15 || CountWords(core) < 4) return null;          // too short to mean much on its own
            if (core.Length > MaxChars) return null;                            // not one concise fact
            if (char.IsLower(core[0])) core = char.ToUpperInvariant(core[0]) + core.Substring(1);
            if (char.IsLetterOrDigit(core[^1]) || core[^1] == ')' || core[^1] == '`' || core[^1] == '"') core += ".";
            return core.Length > MaxChars ? null : core;
        }

        static int CountWords(string s) => s.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;

        // About this project: names this codebase, a file or path, the folder itself, or a tool the folder uses.
        static readonly Regex ProjectRef = R(@"\b(this|the|our)\s+(project|repo|repository|codebase|code base|code|app|application|solution|folder|workspace|module|package|build|tests?)\b|" +
                                             @"\bin (here|this folder|this repo)\b|\bwe use\b|\bwe('re|’re| are) using\b|" +
                                             @"\b[\w\-]+\.(cs|xaml|csproj|sln|ts|tsx|js|jsx|mjs|json|md|py|go|rs|java|kt|swift|rb|php|toml|ya?ml|html|css|scss|cpp|hpp|c|h|sql|sh|ps1)\b|" +
                                             @"\b[A-Za-z]:[\\/]|(?<!\S)\.{1,2}[\\/]");   // a drive path or ./ ../ (not "and/or")

        static bool LooksLikeProject(string fact, string folder, Func<List<string>> tech)
        {
            var norm = ContextStore.NormalizeFolder(folder);
            var home = ContextStore.NormalizeFolder(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            // A pane in your home folder or a drive root has no real project, so the fact is about you.
            if (norm == null || string.Equals(norm, home, StringComparison.OrdinalIgnoreCase) || norm == Path.GetPathRoot(norm)) return false;
            if (ProjectRef.IsMatch(fact)) return true;
            var name = Path.GetFileName(norm);
            if (name.Length >= 3 && fact.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;
            return tech().Any(t => Regex.IsMatch(fact, @"(?<![\w.#+])" + Regex.Escape(t) + @"(?![\w#+])", RegexOptions.IgnoreCase));
        }

        // Tools this folder clearly uses. Looking means listing files, which can be slow on a big or network folder, so it
        // never happens during Send: the first call for a folder starts the look in the background and returns nothing
        // yet (the fact is then suggested as About me, which you can switch); later calls use the result for 10 minutes.
        sealed record WordsEntry(List<string> Words, DateTime At);
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WordsEntry> wordsCache = new(StringComparer.OrdinalIgnoreCase);
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> wordsPending = new(StringComparer.OrdinalIgnoreCase);

        // Starts looking at a folder ahead of time (ChatPane calls this when a turn starts).
        public static void Warm(string folder) => ProjectWords(folder);

        static List<string> ProjectWords(string folder)
        {
            var key = ContextStore.NormalizeFolder(folder);
            if (key == null) return new List<string>();
            bool fresh = wordsCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(10);
            if (!fresh && wordsPending.TryAdd(key, true))
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { wordsCache[key] = new WordsEntry(LookAtFolder(key), DateTime.UtcNow); }
                    finally { wordsPending.TryRemove(key, out _); }
                });
            return hit?.Words ?? new List<string>();
        }

        // From the files at the folder's top level (and up to 30 subfolders for .csproj). Runs in the background.
        static List<string> LookAtFolder(string folder)
        {
            var words = new List<string>();
            try
            {
                if (!Directory.Exists(folder)) return words;
                bool Has(string pattern) { try { return pattern.Contains('*') ? Directory.EnumerateFiles(folder, pattern).Any() : File.Exists(Path.Combine(folder, pattern)); } catch { return false; } }
                bool SubCsproj()
                {
                    try
                    {
                        return Directory.EnumerateDirectories(folder).Take(30).Any(d =>
                        {
                            try { return Directory.EnumerateFiles(d, "*.csproj").Any(); } catch { return false; }
                        });
                    }
                    catch { return false; }
                }
                if (Has("*.csproj") || Has("*.sln") || Has("*.slnx") || SubCsproj())
                    words.AddRange(new[] { "C#", "csharp", ".NET", "dotnet", "WPF", "XAML", "NuGet", "MSBuild" });
                if (Has("package.json")) words.AddRange(new[] { "npm", "pnpm", "yarn", "bun", "node", "Node.js", "React", "TypeScript", "JavaScript", "Vite", "Next.js", "ESLint", "Prettier", "Jest", "Vitest" });
                if (Has("Cargo.toml")) words.AddRange(new[] { "Rust", "cargo", "clippy" });
                if (Has("go.mod")) words.AddRange(new[] { "golang", "gofmt" });
                if (Has("pyproject.toml") || Has("requirements.txt") || Has("setup.py")) words.AddRange(new[] { "Python", "pip", "pytest", "poetry", "uv", "ruff", "mypy" });
                if (Has("Gemfile")) words.AddRange(new[] { "Ruby", "Rails", "bundler", "RSpec" });
                if (Has("pom.xml") || Has("build.gradle") || Has("build.gradle.kts")) words.AddRange(new[] { "Java", "Kotlin", "Gradle", "Maven" });
            }
            catch { }
            return words;
        }
    }

    // The capture queue, after Kairos IDE's: reading a prompt for facts never holds up Send. Prompts wait here and one
    // background thread at low priority reads them in order. The queue is bounded: when it's full the oldest prompt
    // waiting is dropped, and each drop is written to the decision log and counted, so nothing is lost silently.
    public static class CaptureQueue
    {
        public const int Capacity = 200;

        sealed record Item(string Typed, string Folder, string Task, Action<List<FactSuggestion>> Done);
        static readonly LinkedList<Item> items = new();
        static readonly object gate = new();
        static readonly System.Threading.AutoResetEvent signal = new(false);
        static System.Threading.Thread worker;
        static int busy;
        static long processed, dropped;

        public static long Processed => System.Threading.Interlocked.Read(ref processed);
        public static long Dropped => System.Threading.Interlocked.Read(ref dropped);
        public static int Pending { get { lock (gate) return items.Count + busy; } }

        // Queues a prompt you typed. done runs on the worker thread with the suggestions (possibly none): hand it to
        // your own thread. Never throws and never waits.
        public static void Enqueue(string typed, string folder, string task, Action<List<FactSuggestion>> done)
        {
            if (string.IsNullOrWhiteSpace(typed) || done == null) return;
            Item lost = null;
            lock (gate)
            {
                if (items.Count >= Capacity) { lost = items.First.Value; items.RemoveFirst(); }
                items.AddLast(new Item(typed, folder, task, done));
                if (worker == null)
                {
                    worker = new System.Threading.Thread(Run) { IsBackground = true, Name = "SkreetOs fact capture", Priority = System.Threading.ThreadPriority.BelowNormal };
                    worker.Start();
                }
            }
            if (lost != null)
            {
                System.Threading.Interlocked.Increment(ref dropped);
                ContextStore.Log("dropped", null, "Fact capture fell behind, so the oldest prompt waiting to be read was skipped");
            }
            signal.Set();
        }

        static void Run()
        {
            while (true)
            {
                Item next = null;
                lock (gate)
                {
                    if (items.Count > 0) { next = items.First.Value; items.RemoveFirst(); busy = 1; }
                }
                if (next == null) { signal.WaitOne(); continue; }
                List<FactSuggestion> found;
                try { found = ContextCapture.Suggest(next.Typed, next.Folder, next.Task); }
                catch { found = new List<FactSuggestion>(); }
                try { next.Done(found); } catch { }
                System.Threading.Interlocked.Increment(ref processed);
                lock (gate) busy = 0;
            }
        }

        // Waits until every queued prompt has been read (tests). False if it took longer than the timeout.
        public static bool Drain(TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (Pending > 0)
            {
                if (DateTime.UtcNow > until) return false;
                System.Threading.Thread.Sleep(5);
            }
            return true;
        }
    }
}
