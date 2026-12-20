using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // The context engine's facts (after Kairos IDE's context engine, reimplemented here).
    // Facts are plain Markdown files you can read and edit:
    //   %USERPROFILE%\.skreetos\context\user.md                          About me (every project)
    //   %USERPROFILE%\.skreetos\context\projects\<folder>-<hash>.md      one project (a pane's working folder)
    //   %USERPROFILE%\.skreetos\context\tasks\<KEY>.md                    one task in the queue (AGE-012), for chats working on it
    // A fact is one line that starts with "- ". Every other line is your own note and is never sent to an agent.
    // Newest facts go at the bottom. Files are re-read every time they're used, and every write re-reads the file
    // right before writing, so an edit you make by hand is never overwritten.
    public enum FactScope { User, Project, Task }

    public sealed record Fact(int Line, string Text);   // Line: 0-based line number in the file

    // One facts file: About me, one project or one task.
    public sealed class FactFile
    {
        public FactScope Scope { get; init; }
        public string Path { get; init; }
        public string Folder { get; init; }       // project folder (null for About me, or when the file's heading was changed)
        public string Task { get; init; }         // task key, upper case ("AGE-012"), for a task file
        public List<string> Lines { get; init; } = new();
        public List<Fact> Facts { get; init; } = new();
        public bool Exists { get; init; }
        public DateTime Written { get; init; }

        public string Label => Scope == FactScope.User ? "About me"
            : Scope == FactScope.Task ? Task ?? System.IO.Path.GetFileNameWithoutExtension(Path)
            : Folder != null ? (System.IO.Path.GetFileName(Folder.TrimEnd('\\', '/')) is var n && n != "" ? n : Folder)
            : System.IO.Path.GetFileNameWithoutExtension(Path);
    }

    public static class ContextStore
    {
        // The context folder. Tests point it at a scratch folder (UseFolder) so your own facts are never touched.
        public static string Dir { get => dir ?? Path.Combine(AppConfig.Dir, "context"); private set => dir = value; }
        static string dir;
        public static string UserPath => Path.Combine(Dir, "user.md");
        public static string ProjectsDir => Path.Combine(Dir, "projects");
        public static string TasksDir => Path.Combine(Dir, "tasks");
        static string DismissedPath => Path.Combine(Dir, "dismissed.txt");
        static string LogPath => Path.Combine(Dir, "log.jsonl");

        public static void UseFolder(string folder) { lock (Gate) Dir = folder == null ? null : Path.GetFullPath(folder); }

        public const int MaxFactChars = 300;          // a fact you type yourself; suggestions are kept to 160
        const string ProjectHeading = "# Project facts for ";
        const string TaskHeading = "# Task facts for ";
        static readonly Regex TaskKeyShape = new Regex(@"^[A-Za-z][A-Za-z0-9_-]{0,39}$");
        static readonly Regex FactLine = new Regex(@"^- .+");
        static readonly object Gate = new object();
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        // ---------------- paths ----------------
        // The folder as one stable key: full path, no trailing separator (a drive root keeps its "C:\").
        public static string NormalizeFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            try
            {
                var full = Path.GetFullPath(folder.Trim());
                var root = Path.GetPathRoot(full) ?? "";
                var trimmed = full.TrimEnd('\\', '/');
                return trimmed.Length <= root.TrimEnd('\\', '/').Length ? root : trimmed;   // "C:\" stays "C:\"
            }
            catch { return null; }
        }

        // <folder name>-<first 8 hex of SHA-256 of the full path, lower-cased on Windows>.md. Stable across runs and machines.
        public static string ProjectPath(string folder)
        {
            var norm = NormalizeFolder(folder);
            if (norm == null) return null;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? norm.ToLowerInvariant() : norm))).Substring(0, 8).ToLowerInvariant();
            var name = Path.GetFileName(norm.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(name)) name = "drive-" + new string(norm.Where(char.IsLetterOrDigit).ToArray());
            var safe = new StringBuilder();
            foreach (var c in name) safe.Append(Path.GetInvalidFileNameChars().Contains(c) || char.IsWhiteSpace(c) ? '-' : c);
            var s = safe.ToString().Trim('-', '.');
            if (s.Length > 40) s = s.Substring(0, 40).TrimEnd('-', '.');
            if (s == "") s = "project";
            return Path.Combine(ProjectsDir, s + "-" + hash + ".md");
        }

        // A task key as a file name: letters, digits, "-" and "_" only, so a key can never point outside the tasks folder.
        public static string NormalizeTask(string key)
        {
            var k = key?.Trim();
            return k != null && TaskKeyShape.IsMatch(k) ? k.ToUpperInvariant() : null;
        }

        public static string TaskPath(string key) => NormalizeTask(key) is string k ? Path.Combine(TasksDir, k + ".md") : null;

        // target: the project folder, or the task key for a task fact.
        public static string PathFor(FactScope scope, string target) =>
            scope == FactScope.User ? UserPath : scope == FactScope.Task ? TaskPath(target) : ProjectPath(target);

        // ---------------- reading ----------------
        static string ReadText(string path)
            => ReadDecoded(path).Text;

        // A file you edited by hand may be saved as UTF-8 (with or without a BOM), UTF-16, or Windows' "ANSI"
        // code page 1252. Read it as whichever it is, and remember which, so a rewrite keeps the same encoding.
        static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        static readonly UTF8Encoding Utf8Bom = new UTF8Encoding(true);
        static Encoding ansi;
        static Encoding Ansi
        {
            get
            {
                if (ansi != null) return ansi;
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return ansi = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
            }
        }

        static (string Text, Encoding Enc) ReadDecoded(string path)
        {
            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream()) { fs.CopyTo(ms); bytes = ms.ToArray(); }
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return (StrictUtf8.GetString(bytes, 3, bytes.Length - 3), Utf8Bom);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(false, true));
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(true, true));
            try { return (StrictUtf8.GetString(bytes), Utf8); }
            catch (DecoderFallbackException) { return (Ansi.GetString(bytes), Ansi); }
        }

        static List<string> SplitLines(string text) =>
            text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

        // A line is a fact when it starts with "- " and has something after it.
        public static bool IsFact(string line) => line != null && FactLine.IsMatch(line) && line.Substring(2).Trim() != "";

        public static FactFile Read(FactScope scope, string path, string folder = null, string task = null)
        {
            var lines = new List<string>();
            bool exists = false;
            DateTime written = default;
            try
            {
                if (path != null && File.Exists(path))
                {
                    lines = SplitLines(ReadText(path));
                    exists = true;
                    written = File.GetLastWriteTimeUtc(path);
                }
            }
            catch { }
            if (scope == FactScope.Project && folder == null)
            {
                var head = lines.FirstOrDefault(l => l.Trim() != "") ?? "";
                if (head.StartsWith(ProjectHeading, StringComparison.Ordinal)) folder = NormalizeFolder(head.Substring(ProjectHeading.Length));
            }
            if (scope == FactScope.Task) task = NormalizeTask(task ?? Path.GetFileNameWithoutExtension(path ?? ""));
            var facts = new List<Fact>();
            for (int i = 0; i < lines.Count; i++)
                if (IsFact(lines[i])) facts.Add(new Fact(i, lines[i].Substring(2).Trim()));
            return new FactFile { Scope = scope, Path = path, Folder = folder, Task = task, Lines = lines, Facts = facts, Exists = exists, Written = written };
        }

        public static FactFile ReadUser() => Read(FactScope.User, UserPath);
        public static FactFile ReadProject(string folder) => Read(FactScope.Project, ProjectPath(folder), NormalizeFolder(folder));
        public static FactFile ReadTask(string key) => NormalizeTask(key) is string k ? Read(FactScope.Task, TaskPath(k), task: k) : null;

        // Every task file, newest first.
        public static List<FactFile> ReadAllTasks()
        {
            var list = new List<FactFile>();
            try
            {
                if (Directory.Exists(TasksDir))
                    foreach (var f in Directory.GetFiles(TasksDir, "*.md"))
                        if (NormalizeTask(Path.GetFileNameWithoutExtension(f)) != null) list.Add(Read(FactScope.Task, f));
            }
            catch { }
            return list.OrderByDescending(f => f.Written).ToList();
        }

        // Every project file in the context folder, newest first.
        public static List<FactFile> ReadAllProjects()
        {
            var list = new List<FactFile>();
            try
            {
                if (Directory.Exists(ProjectsDir))
                    foreach (var f in Directory.GetFiles(ProjectsDir, "*.md"))
                        list.Add(Read(FactScope.Project, f));
            }
            catch { }
            return list.OrderByDescending(f => f.Written).ToList();
        }

        // ---------------- writing ----------------
        static string NewFileText(FactScope scope, string target, string nl)
        {
            var head = scope == FactScope.User ? "# About me" : scope == FactScope.Task ? TaskHeading + NormalizeTask(target) : ProjectHeading + NormalizeFolder(target);
            var note = scope == FactScope.User
                ? "Lines that start with \"- \" are facts SkreetOs adds to every chat. Other lines are your notes and are never sent."
                : scope == FactScope.Task
                ? "Lines that start with \"- \" are facts SkreetOs adds to chats working on this task. Other lines are your notes and are never sent."
                : "Lines that start with \"- \" are facts SkreetOs adds to chats in this folder. Other lines are your notes and are never sent.";
            return head + nl + nl + note + nl + nl;
        }

        // Read the file, change it, write it back atomically (temp file + move). If the file changed while we were
        // working (you saved it in an editor), start again from the new text, so your edit is never overwritten.
        // change returns the new text, or null to leave the file alone. Returns what change returned last.
        // initial gives a new file's text (before change runs) from the line ending to use.
        static string Rewrite(string path, Func<string, string, string> change, Func<string, string> initial)
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    bool existed = File.Exists(path);
                    var before = existed ? (File.GetLastWriteTimeUtc(path), new FileInfo(path).Length) : default;
                    string text = null;
                    Encoding enc = Utf8;   // new files: UTF-8 without a BOM
                    if (existed) (text, enc) = ReadDecoded(path);
                    var nl = text != null && text.Contains("\r\n") ? "\r\n" : text != null && text.Contains('\n') ? "\n" : "\r\n";
                    var updated = change(text ?? initial(nl), nl);
                    if (updated == null) return null;
                    byte[] bytes;
                    try { bytes = enc.GetPreamble().Concat(enc.GetBytes(updated)).ToArray(); }
                    catch (EncoderFallbackException)
                    {
                        throw new IOException("the file is saved in an older Windows text format that can't hold some of these characters. " +
                                              "Open the file and save it as UTF-8, then try again.");
                    }
                    var tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                    try
                    {
                        File.WriteAllBytes(tmp, bytes);
                        bool same = existed ? File.Exists(path) && (File.GetLastWriteTimeUtc(path), new FileInfo(path).Length) == before : !File.Exists(path);
                        if (!same) continue;   // you saved the file meanwhile: start again from your version
                        File.Move(tmp, path, overwrite: true);
                        return updated;
                    }
                    finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
                }
                // It kept changing under us: leave your file exactly as it is.
                throw new IOException("the file changed while saving. Try again.");
            }
        }

        // Makes the file (heading and note only) if it doesn't exist yet, so it can be opened in an editor.
        public static void EnsureFile(FactScope scope, string path, string target)
        {
            if (path == null || File.Exists(path)) return;
            Rewrite(path, (text, nl) => File.Exists(path) ? null : text, nl => NewFileText(scope, target, nl));
        }

        // One line, single spaces, no "- " of its own.
        public static string CleanFact(string text)
        {
            var t = Regex.Replace(text ?? "", @"\s+", " ").Trim();
            while (t.StartsWith("- ", StringComparison.Ordinal) || t.StartsWith("* ", StringComparison.Ordinal)) t = t.Substring(2).TrimStart();
            return t;
        }

        // Why a fact can't be saved, in plain words, or null when it can.
        public static string Problem(string fact)
        {
            if (string.IsNullOrWhiteSpace(fact)) return "Type the fact first.";
            if (fact.Length > MaxFactChars) return $"Keep a fact under {MaxFactChars} characters. Split it into two facts if you need more.";
            return SecretFilter.Check(fact) ?? InjectionFilter.Check(fact);
        }

        // Appends "- fact" at the bottom. Returns null when saved, else why not.
        // target: the project folder, or the task key for a task fact.
        // alsoFolder / alsoTask: for an About me fact, the project and task it would duplicate (a chat pane passes its own).
        public static string Append(FactScope scope, string target, string fact, string how, string alsoFolder = null, string alsoTask = null) =>
            AppendTo(scope, PathFor(scope, target), target, fact, how, alsoFolder, alsoTask);

        public const string AlreadySaved = "That fact is already saved.";

        // True when a saved-fact message means "nothing new to save" (here or in another scope).
        public static bool IsAlreadySaved(string why) => why != null && why.StartsWith("That fact is already saved", StringComparison.Ordinal);

        // The same, into a given file (a project file whose heading you changed has no known folder).
        public static string AppendTo(FactScope scope, string path, string target, string fact, string how, string alsoFolder = null, string alsoTask = null)
        {
            fact = CleanFact(fact);
            if (path == null) return scope == FactScope.Task ? "This pane isn't working on a task." : "This pane has no working folder.";
            if (Problem(fact) is string why) { Log("refused", scope, why); return why; }
            // Don't keep the same fact in two scopes: About me already goes to every chat, and a project or task copy
            // of an About me fact would only be sent (and counted) twice.
            if (SavedElsewhere(scope, fact, alsoFolder, alsoTask) is string where) return "That fact is already saved in " + where + ".";
            string dupe = null;
            try
            {
                Rewrite(path, (text, nl) =>
                {
                    var lines = SplitLines(text);
                    if (lines.Where(IsFact).Any(l => Normalize(l.Substring(2)) == Normalize(fact))) { dupe = AlreadySaved; return null; }
                    while (lines.Count > 0 && lines[^1].Trim() == "") lines.RemoveAt(lines.Count - 1);
                    lines.Add("- " + fact);
                    return string.Join(nl, lines) + nl;
                }, nl => NewFileText(scope, target, nl));
            }
            catch (Exception ex) { return "Could not save the fact: " + ex.Message; }
            if (dupe != null) return dupe;
            Log("saved", scope, how, fact);
            return null;
        }

        // Where else this fact is already saved, as a label ("About me", the project, the task), or null.
        // A project or task fact is checked against About me; an About me fact against the given project and task.
        static string SavedElsewhere(FactScope scope, string fact, string alsoFolder, string alsoTask)
        {
            try
            {
                var key = Normalize(fact);
                bool Has(FactFile f) => f != null && f.Facts.Any(x => Normalize(x.Text) == key);
                if (scope != FactScope.User)
                    return Has(ReadUser()) ? "About me" : null;
                if (alsoFolder != null && ReadProject(alsoFolder) is FactFile p && Has(p)) return "this project's facts";
                if (alsoTask != null && ReadTask(alsoTask) is FactFile t && Has(t)) return t.Label + "'s facts";
            }
            catch { }
            return null;
        }

        // Replaces (newText) or deletes (newText null) the fact at its line, checking it's still the same fact.
        // If the file changed and the line moved, the first fact with the same text is used. Returns null on success.
        public static string Change(FactFile file, Fact fact, string newText)
        {
            if (newText != null)
            {
                newText = CleanFact(newText);
                if (Problem(newText) is string why) { Log("refused", file.Scope, why); return why; }
            }
            string missing = null;
            try
            {
                Rewrite(file.Path, (text, nl) =>
                {
                    var lines = SplitLines(text);
                    int at = fact.Line < lines.Count && IsFact(lines[fact.Line]) && lines[fact.Line].Substring(2).Trim() == fact.Text ? fact.Line
                           : lines.FindIndex(l => IsFact(l) && l.Substring(2).Trim() == fact.Text);
                    if (at < 0) { missing = "That fact was changed in the file, so nothing was changed. The list shows the file as it is now."; return null; }
                    if (newText == null) lines.RemoveAt(at); else lines[at] = "- " + newText;
                    return string.Join(nl, lines);
                }, nl => "");
            }
            catch (Exception ex) { return "Could not change the file: " + ex.Message; }
            if (missing != null) return missing;
            Log(newText == null ? "deleted" : "edited", file.Scope, "On the Context page", newText);
            return null;
        }

        // ---------------- duplicates and dismissed suggestions ----------------
        // Lower case, plain quotes, single spaces, no punctuation at the ends.
        public static string Normalize(string s)
        {
            var t = (s ?? "").Replace('\u2019', '\'').Replace('\u2018', '\'').Replace('\u201C', '"').Replace('\u201D', '"').ToLowerInvariant();
            t = Regex.Replace(t, @"\s+", " ").Trim();
            return t.Trim('.', '!', ',', ';', ':', ' ', '"', '\'', '`');
        }

        public static HashSet<string> Dismissed()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            try { if (File.Exists(DismissedPath)) foreach (var l in SplitLines(ReadText(DismissedPath))) if (l.Trim() != "") set.Add(l.Trim()); }
            catch { }
            return set;
        }

        public static void Dismiss(FactScope scope, string fact)
        {
            var key = Normalize(CleanFact(fact));
            if (key == "") return;
            try
            {
                Rewrite(DismissedPath, (text, nl) =>
                {
                    var lines = SplitLines(text).Where(l => l.Trim() != "").ToList();
                    if (lines.Contains(key)) return null;
                    lines.Add(key);
                    return string.Join(nl, lines.Skip(Math.Max(0, lines.Count - 500))) + nl;
                }, nl => "");
            }
            catch { }
            Log("dismissed", scope, "You dismissed the suggestion", fact);
        }

        // ---------------- decision log ----------------
        // context\log.jsonl: one line per decision. A refused fact is logged by its reason only, never its text.
        public sealed record LogEntry(DateTime Time, string Action, string Scope, string Reason, string Fact);

        public static void Log(string action, FactScope? scope, string reason, string fact = null)
        {
            try
            {
                var entry = new Dictionary<string, string>
                {
                    ["time"] = DateTime.UtcNow.ToString("o"),
                    ["action"] = action,
                    ["scope"] = scope == null ? null : scope == FactScope.User ? "user" : scope == FactScope.Task ? "task" : "project",
                    ["reason"] = reason
                };
                if (fact != null && action != "refused" && SecretFilter.Check(fact) == null) entry["fact"] = Util.OneLine(fact, 200);
                var line = JsonSerializer.Serialize(entry);
                lock (Gate)
                {
                    Directory.CreateDirectory(Dir);
                    File.AppendAllText(LogPath, line + "\n", Utf8);
                    // Keep the log small: the newest 1,000 entries.
                    if (new FileInfo(LogPath).Length > 400_000)
                    {
                        var keep = SplitLines(ReadText(LogPath)).Where(l => l.Trim() != "").TakeLast(1000);
                        var tmp = LogPath + ".tmp";
                        File.WriteAllText(tmp, string.Join("\n", keep) + "\n", Utf8);
                        File.Move(tmp, LogPath, true);
                    }
                }
            }
            catch { }
        }

        public static List<LogEntry> RecentLog(int count)
        {
            var list = new List<LogEntry>();
            try
            {
                if (!File.Exists(LogPath)) return list;
                foreach (var l in SplitLines(ReadText(LogPath)).Where(l => l.Trim() != "").TakeLast(count))
                {
                    try
                    {
                        using var d = JsonDocument.Parse(l);
                        var r = d.RootElement;
                        var t = DateTime.TryParse(Util.Str(r, "time"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt) ? dt : default;
                        list.Add(new LogEntry(t, Util.Str(r, "action") ?? "", Util.Str(r, "scope"), Util.Str(r, "reason") ?? "", Util.Str(r, "fact")));
                    }
                    catch { }
                }
            }
            catch { }
            list.Reverse();
            return list;
        }

        // ---------------- injection ----------------
        // When Codex can't take the facts as developer instructions, they go at the top of a new chat's first prompt,
        // ending with this marker. Codex saves that prompt, so readers of its history strip the block (StripInjected).
        public const string InjectedEnd = "<!-- end of SkreetOs context -->";

        public static string Prepend(string block, string prompt) => block.TrimEnd() + "\n\n" + InjectedEnd + "\n\n" + prompt;

        // The prompt without a facts block SkreetOs put in front of it (the text is unchanged otherwise).
        public static string StripInjected(string text)
        {
            if (text == null || !text.StartsWith(ContextSelection.HeaderText, StringComparison.Ordinal)) return text;
            var end = text.IndexOf(InjectedEnd, StringComparison.Ordinal);
            return end < 0 ? text : text.Substring(end + InjectedEnd.Length).TrimStart('\r', '\n');
        }

        // The block for one launch: About me, the project's facts and the task's facts, after the checks (ContextChecks.cs).
        // The "Add my facts to chats" setting is checked by the caller.
        public static ContextBlock ForTarget(ContextTarget target)
        {
            var user = ReadUser();
            var project = target.Folder == null ? null : ReadProject(target.Folder);
            var task = target.Task == null ? null : ReadTask(target.Task);
            var instructions = target.Tool == null ? null : InstructionFiles.For(target.Folder, target.Tool);
            return ContextSelection.Select(user, project, task, instructions);
        }

        public static ContextBlock ForFolder(string folder) => ForTarget(new ContextTarget(folder));
    }

    // What a launch is for. Folder: whose project facts apply (a task's worktree counts as its project).
    // Task: the queue task the chat works on, or null. Tool: "claude", "codex" or "gemini", for its own instruction files.
    public sealed record ContextTarget(string Folder, string Task = null, string Tool = null);

    // A fact the checks kept out of a launch. Unsafe: it looked like a secret or an attempt to steer the agent, so the
    // block doesn't point the agent at its file either.
    public sealed record HeldFact(FactScope Scope, string Text, string Reason, bool Unsafe);

    // What one launch gets: the text, and how many facts of each scope made it in. Totals count facts that passed the
    // checks; Held lists the ones that didn't (never sent, and not counted as "not shown").
    public sealed class ContextBlock
    {
        public string Text { get; init; } = "";
        public int Chars => Text.Length;
        public int Tokens => ContextSelection.EstimateTokens(Text.Length);
        public int UserShown { get; init; }
        public int UserTotal { get; init; }
        public int ProjectShown { get; init; }
        public int ProjectTotal { get; init; }
        public int TaskShown { get; init; }
        public int TaskTotal { get; init; }
        public List<HeldFact> Held { get; init; } = new();
        public int Left => UserTotal - UserShown + ProjectTotal - ProjectShown + TaskTotal - TaskShown;
    }

    // Launch selection, after Kairos's select.ts, reimplemented. Pure: the same files give the same text, every time.
    //  - Cap: the block always estimates under BudgetTokens (characters / 4), so it never costs more than the budget.
    //  - Facts that fail a check (ContextChecks) are held back first; they never count against the budget.
    //  - If everything left fits, everything goes in.
    //  - Otherwise each scope gets a floor: this task 37.5%, this project 37.5%, About me 25% (shared out between the
    //    scopes that have facts). Pass 1: task, project, About me, each fills its floor newest first and stops at the
    //    first fact that doesn't fit. Pass 2: the same order, newest first, any fact that still fits the total.
    //    The floors stop a busy task file from crowding out your standing About me facts, and the reverse.
    //  - Output: About me, this project, this task, each in the file's own order; never a cut-off fact. A scope with
    //    facts left out says how many and which file holds the rest (not the file, when something in it was held back
    //    as unsafe).
    public static class ContextSelection
    {
        public const int BudgetTokens = 800;
        public const int CapTokens = BudgetTokens - 1;
        public const int LimitChars = CapTokens * 4;   // the most characters that still estimate at CapTokens
        public const int BudgetChars = LimitChars;
        const string Header = "## SkreetOs context\n";
        public const string HeaderText = "## SkreetOs context";

        public static int EstimateTokens(int chars) => (chars + 3) / 4;

        static string Heading(FactFile f) =>
            f.Scope == FactScope.User ? "\n### About me\n"
            : f.Scope == FactScope.Task ? "\n### This task (" + f.Label + ")\n"
            : "\n### This project (" + (f.Folder ?? f.Label) + ")\n";
        static string Disclosure(int count, string path) =>
            "(" + count + " more " + (count == 1 ? "fact" : "facts") + " not shown." + (path != null ? " Read " + path + " for the rest." : "") + ")\n";
        static int Cost(Fact f) => f.Text.Length + 3;   // "- " + text + newline
        static double Weight(FactScope s) => s == FactScope.User ? 0.25 : 0.375;
        static int FillOrder(FactScope s) => s == FactScope.Task ? 0 : s == FactScope.Project ? 1 : 2;

        public static ContextBlock Select(FactFile user, FactFile project, FactFile task = null, InstructionSet instructions = null)
        {
            var held = new List<HeldFact>();
            var unsafeScopes = new HashSet<FactScope>();
            // Emit order: About me, project, task. Each scope keeps only the facts that pass the checks.
            var scopes = new List<(FactFile File, List<Fact> Facts)>();
            // The same fact saved in more than one place (About me and a project, or twice in a file edited by hand) is
            // sent and counted once, where it first appears in emit order (normalised text, ContextStore.Normalize).
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in new[] { user, project, task })
            {
                if (f == null) continue;
                var ok = new List<Fact>();
                foreach (var x in f.Facts)
                {
                    if (!seen.Add(ContextStore.Normalize(x.Text))) continue;
                    var hold = ContextChecks.Hold(x.Text, instructions);
                    if (hold == null) { ok.Add(x); continue; }
                    held.Add(new HeldFact(f.Scope, x.Text, hold.Value.Reason, hold.Value.Unsafe));
                    if (hold.Value.Unsafe) unsafeScopes.Add(f.Scope);
                }
                if (ok.Count > 0) scopes.Add((f, ok));
            }
            int Total(FactScope s) => scopes.Where(x => x.File.Scope == s).Sum(x => x.Facts.Count);
            if (scopes.Count == 0)
                return new ContextBlock { Held = held };

            int frame = Header.Length + scopes.Sum(x => Heading(x.File).Length);
            int all = scopes.Sum(x => x.Facts.Sum(Cost));
            var chosen = scopes.ToDictionary(x => x.File.Scope, x => new HashSet<int>());

            if (frame + all <= LimitChars)
                foreach (var x in scopes) foreach (var f in x.Facts) chosen[x.File.Scope].Add(f.Line);
            else
            {
                // Room for a disclosure line under each scope, sized for the largest count and that scope's path.
                int reserve = scopes.Sum(x => Disclosure(9999, x.File.Path ?? "").Length);
                int room = LimitChars - frame - reserve;
                if (room > 0)
                {
                    var fill = scopes.OrderBy(x => FillOrder(x.File.Scope)).ToList();
                    double weights = fill.Sum(x => Weight(x.File.Scope));
                    var floor = new Dictionary<FactScope, int>();
                    int given = 0;
                    for (int i = 0; i < fill.Count; i++)
                    {
                        var s = fill[i].File.Scope;
                        floor[s] = i == fill.Count - 1 ? room - given : (int)Math.Floor(room * Weight(s) / weights);
                        given += floor[s];
                    }
                    int total = 0;
                    // 1. Each scope fills its own floor, newest first, stopping at the first fact that doesn't fit.
                    foreach (var x in fill)
                    {
                        int used = 0;
                        foreach (var f in Enumerable.Reverse(x.Facts))
                        {
                            if (used + Cost(f) > floor[x.File.Scope]) break;
                            chosen[x.File.Scope].Add(f.Line); used += Cost(f); total += Cost(f);
                        }
                    }
                    // 2. Whatever is left, newest first, task then project then About me, skipping facts that are too long.
                    foreach (var x in fill)
                        foreach (var f in Enumerable.Reverse(x.Facts))
                        {
                            if (chosen[x.File.Scope].Contains(f.Line) || total + Cost(f) > room) continue;
                            chosen[x.File.Scope].Add(f.Line); total += Cost(f);
                        }
                }
            }

            var sb = new StringBuilder();
            var shown = new Dictionary<FactScope, int>();
            foreach (var x in scopes)
            {
                var keep = x.Facts.Where(f => chosen[x.File.Scope].Contains(f.Line)).ToList();
                int left = x.Facts.Count - keep.Count;
                shown[x.File.Scope] = keep.Count;
                if (keep.Count == 0) continue;   // a scope with nothing chosen prints no heading
                sb.Append(Heading(x.File));
                foreach (var f in keep) sb.Append("- ").Append(f.Text).Append('\n');
                if (left > 0) sb.Append(Disclosure(left, unsafeScopes.Contains(x.File.Scope) ? null : x.File.Path));
            }
            // Facts were left out of a scope that printed nothing: say so once, at the end.
            var silent = scopes.Where(x => shown[x.File.Scope] == 0).ToList();
            foreach (var x in silent)
                sb.Append(Disclosure(x.Facts.Count, unsafeScopes.Contains(x.File.Scope) ? null : x.File.Path));
            var text = shown.Values.Sum() == 0 ? "" : Header + sb.ToString();
            return new ContextBlock
            {
                Text = text, Held = held,
                UserShown = shown.GetValueOrDefault(FactScope.User), UserTotal = Total(FactScope.User),
                ProjectShown = shown.GetValueOrDefault(FactScope.Project), ProjectTotal = Total(FactScope.Project),
                TaskShown = shown.GetValueOrDefault(FactScope.Task), TaskTotal = Total(FactScope.Task)
            };
        }
    }

    // Text that looks like a secret is never suggested and never saved, even when you type it yourself:
    // facts are sent to every chat. Check returns why in plain words, or null when the text looks safe.
    // Find, for messages you send, is in SecretWarning.cs.
    public static partial class SecretFilter
    {
        // Known key formats. Rules adds what only facts are refused for.
        static readonly (Regex Pattern, string Why)[] Formats =
        {
            (new Regex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----"), "it contains a private key"),
            (new Regex(@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_\-]{16,}"), "it looks like an API key (sk-…)"),
            (new Regex(@"(?<![A-Za-z0-9])gh[pousr]_[A-Za-z0-9]{20,}"), "it looks like a GitHub token"),
            (new Regex(@"github_pat_[A-Za-z0-9_]{20,}"), "it looks like a GitHub token"),
            (new Regex(@"(?<![A-Za-z0-9])xox[abprs]-[A-Za-z0-9\-]{10,}"), "it looks like a Slack token"),
            (new Regex(@"(?<![A-Za-z0-9])(AKIA|ASIA)[0-9A-Z]{16}(?![A-Za-z0-9])"), "it looks like an AWS access key"),
            (new Regex(@"(?<![A-Za-z0-9])AIza[0-9A-Za-z_\-]{30,}"), "it looks like a Google API key"),
            (new Regex(@"\bBearer\s+[A-Za-z0-9\-._~+/]{12,}=*", RegexOptions.IgnoreCase), "it looks like a bearer token"),
            (new Regex(@"(?<![A-Za-z0-9])eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}"), "it looks like a login token (JWT)"),
            (new Regex(@"(?<![A-Za-z0-9])[sr]k_(live|test)_[A-Za-z0-9]{16,}"), "it looks like a Stripe key"),
            (new Regex(@"(?<![A-Za-z0-9])glpat-[A-Za-z0-9_\-]{20,}"), "it looks like a GitLab token"),
            (new Regex(@"(?<![A-Za-z0-9])npm_[A-Za-z0-9]{30,}"), "it looks like an npm token"),
            (new Regex(@"(?<![A-Za-z0-9])hf_[A-Za-z0-9]{30,}"), "it looks like a Hugging Face token"),
            (new Regex(@"https://(hooks\.slack\.com/services|discord(app)?\.com/api/webhooks)/[A-Za-z0-9/_\-]{20,}"), "it looks like a webhook address, which works like a password"),
        };

        static readonly (Regex Pattern, string Why)[] Rules = Formats.Concat(new[]
        {
            (new Regex(@"\b[a-z][a-z0-9+.\-]*://[^/\s:@]+:[^/\s@]+@", RegexOptions.IgnoreCase), "it's a web or database address with a password in it"),
            (new Regex(@"\b(password|passwd|pwd|passphrase|secret|client[_\- ]?secret|api[_\- ]?key|access[_\- ]?key|auth[_\- ]?token|access[_\- ]?token|token)\s*[:=]\s*\S+", RegexOptions.IgnoreCase),
                "it looks like a password or secret being set"),
        }).ToArray();

        // "password hunter2", "pwd is swordfish": a secret word followed by a value. Plural words ("never commit passwords",
        // "store tokens in the vault") never match. After "is"/"was" any word counts unless it's ordinary English
        // ("the password is required"); with nothing in between, only a value-like word counts (a digit, a symbol or
        // a capital inside it), so "password reset" or "token limit" stay allowed.
        const string SecretWord = @"\b(password|passwd|pwd|passphrase|passcode|api[ _\-]?key|secret|token)\b";
        static readonly Regex SaidIs = new Regex(SecretWord + @"\s+(is|was)\s+[""'`]?(?<v>[^\s,;""'`]+)", RegexOptions.IgnoreCase);
        static readonly Regex Followed = new Regex(SecretWord + @"\s+[""'`]?(?<v>[^\s,;""'`]{4,})", RegexOptions.IgnoreCase);
        static readonly HashSet<string> Ordinary = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "the", "not", "never", "always", "usually", "often", "only", "just", "also", "still", "now", "then", "too", "very",
            "required", "needed", "optional", "mandatory", "stored", "kept", "saved", "set", "unset", "managed", "handled", "rotated",
            "provided", "missing", "empty", "blank", "null", "none", "invalid", "wrong", "correct", "expired", "valid", "secret", "private",
            "hidden", "sensitive", "important", "in", "on", "at", "for", "from", "to", "of", "with", "by", "under", "over", "about",
            "around", "via", "used", "sent", "shown", "read", "written", "loaded", "generated", "created", "changed", "reset", "same",
            "different", "long", "short", "strong", "weak", "there", "here", "it", "this", "that", "these", "those", "what", "how", "why",
            "where", "when", "available", "enabled", "disabled", "configured", "defined", "given", "passed", "ok", "okay", "fine",
            "case-sensitive", "encrypted", "hashed", "salted", "checked", "verified", "refreshed", "issued", "revoked", "per", "one",
            "two", "each", "every", "any", "no", "being", "be", "its", "your", "my", "our", "their", "like", "roughly", "approximately"
        };

        static bool ValueLike(string v) =>
            v.Any(char.IsDigit) || v.Any(c => !char.IsLetter(c) && c != '\'' && c != '.') || (v.Skip(1).Any(char.IsUpper) && v.Any(char.IsLower));   // "AWS" is a word, "hUnTer" isn't

        static string SecretValue(string text)
        {
            foreach (Match m in SaidIs.Matches(text))
                if (!Ordinary.Contains(m.Groups["v"].Value.TrimEnd('.', '!', ')'))) return "it looks like a password or key is written in it";
            foreach (Match m in Followed.Matches(text))
                if (ValueLike(m.Groups["v"].Value.TrimEnd('.', '!', ')'))) return "it looks like a password or key is written in it";
            return null;
        }

        static readonly Regex LongRun = new Regex(@"[A-Za-z0-9+/=_\-]{32,}");
        static readonly Regex Hex = new Regex(@"^[0-9a-fA-F]{32,}$");

        public static string Check(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            foreach (var (pattern, why) in Rules)
                if (pattern.IsMatch(text)) return Say(why);
            if (SecretValue(text) is string said) return Say(said);
            foreach (Match m in LongRun.Matches(text))
            {
                var s = m.Value.Trim('-', '_', '/', '=');
                if (s.Length < 32) continue;
                if (Hex.IsMatch(s)) return Say("it has a long string of hex characters, like a key or hash");
                if (s.Any(char.IsDigit) && s.Any(char.IsUpper) && s.Any(char.IsLower) && Entropy(s) >= 4.0)
                    return Say("it has a long random-looking string, like a key or token");
            }
            return Find(text) is SecretHit hit ? Say(hit.Why) : null;
        }

        static string Say(string why) => "Not saved: " + why + ". Facts are added to every chat, so anything that looks like a secret is never kept.";

        // Shannon entropy in bits per character.
        static double Entropy(string s)
        {
            var counts = s.GroupBy(c => c).Select(g => (double)g.Count() / s.Length);
            return -counts.Sum(p => p * Math.Log2(p));
        }
    }
}
