using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SkreetOs;

// OpenCode: its history (opencode.db and the older JSON files) and its chats (src/OpenCode.cs). This test program itself
// stands in for the CLI, so nothing is installed, signed in to or paid for, and your own OpenCode data isn't touched.
// OpenCodeLive.cs runs the installed OpenCode instead.
static class OpenCodeTests
{
    const string FakeVariable = "SKREETOS_FAKE_OPENCODE";

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("OpenCode: " + message);
    }

    // ---------------- the stand-in CLI ----------------
    public static bool IsFakeCli => Environment.GetEnvironmentVariable(FakeVariable) != null;

    public static int FakeCli(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        void Line(object o) { Console.Out.WriteLine(JsonSerializer.Serialize(o)); Console.Out.Flush(); }
        if (args.Contains("models")) { Console.WriteLine("openrouter/anthropic/claude-sonnet-5.5\nopenrouter/~x/latest\nopencode/free\nsome warning: not a model"); return 0; }
        if (args.Contains("auth")) { Console.WriteLine("""[{"id":"openrouter","name":"OpenRouter","connections":[{"type":"env","name":"sk-secret123"}]}]"""); return 0; }
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var prompt = stdin.ReadToEnd();
        File.WriteAllText(Environment.GetEnvironmentVariable(FakeVariable), JsonSerializer.Serialize(new { args, prompt }));
        const string id = "ses_d5a3aec1effeBeICJdlkiinVNU";
        Line(new { type = "step_start", sessionID = id, part = new { type = "step-start" } });
        if (prompt.Contains("FAIL"))
        {
            Line(new { type = "error", sessionID = id, error = new { type = "provider.auth", message = "no credit", response = new { body = "sk-secret123" } } });
            return 1;
        }
        if (prompt.Contains("CRASH")) { Console.Error.WriteLine("it fell over"); return 3; }
        Line(new { type = "text", sessionID = id, part = new { type = "text", text = "First ✓" } });
        if (prompt.Contains("SLOW")) Thread.Sleep(60_000);
        Line(new { type = "step_finish", sessionID = id, part = new { type = "step-finish", cost = 0.25, tokens = new { input = 100, output = 7, reasoning = 3, cache = new { read = 40, write = 0 } } } });
        return 0;
    }

    static string Self => Path.Combine(AppContext.BaseDirectory, AppDomain.CurrentDomain.FriendlyName + (OperatingSystem.IsWindows() ? ".exe" : ""));

    // ---------------- all of it ----------------
    // whileFake: more checks to do while the stand-in is the CLI.
    public static async Task Run(string temp, Func<Task> whileFake = null)
    {
        temp = Directory.CreateDirectory(Path.Combine(temp, "opencode tests")).FullName;
        Database(temp);
        OldFiles(temp);
        Stream();
        Rules(temp);
        await Turns(temp, whileFake);
    }

    // ---------------- history ----------------
    // The tables as OpenCode 2.6.4 makes them, with the columns SkreetOs reads.
    static SqliteDb MakeDb(string file)
    {
        var db = new SqliteDb(file);
        db.Exec("PRAGMA journal_mode = WAL");
        db.Exec("""
            CREATE TABLE session_v2 (id text PRIMARY KEY, project_id text NOT NULL, parent_id text, slug text NOT NULL, directory text NOT NULL, title text, version text NOT NULL,
              cost real DEFAULT 0 NOT NULL, tokens_input integer DEFAULT 0 NOT NULL, tokens_output integer DEFAULT 0 NOT NULL, model text, time_created integer NOT NULL, time_updated integer NOT NULL)
            """);
        db.Exec("CREATE TABLE session_message (id text PRIMARY KEY, session_id text NOT NULL, type text NOT NULL, seq integer NOT NULL, time_created integer NOT NULL, time_updated integer NOT NULL, data text NOT NULL)");
        db.Exec("CREATE TABLE session_part (message_id text NOT NULL, session_id text NOT NULL, ordinal integer NOT NULL, type text NOT NULL, call_id text, time_created integer NOT NULL, time_updated integer NOT NULL, data text NOT NULL, PRIMARY KEY(message_id, ordinal))");
        return db;
    }

    static void Session(SqliteDb db, string id, string title, string parent = null) =>
        db.Exec("INSERT INTO session_v2 VALUES (?, 'p', ?, 's', 'C:/work/app', ?, '2.6.4', 0, 200, 14, '{\"id\":\"claude-sonnet-5.5\",\"providerID\":\"openrouter\"}', 1798077486075, 1798077487623)", id, parent, title);
    static void Message(SqliteDb db, string session, string id, string type, int seq, string data) =>
        db.Exec("INSERT INTO session_message VALUES (?, ?, ?, ?, 1798077486075, 1798077486075, ?)", id, session, type, seq, data);
    static void Part(SqliteDb db, string session, string message, int ordinal, string type, string data) =>
        db.Exec("INSERT INTO session_part VALUES (?, ?, ?, ?, null, 1, 1, ?)", message, session, ordinal, type, data);

    static string Problem(Action act)
    {
        try { act(); return null; } catch (Exception ex) { return ex.Message; }
    }

    static void Database(string temp)
    {
        var folder = Directory.CreateDirectory(Path.Combine(temp, "data #1", "opencode")).FullName;   // "#" matters in a file: address
        var file = Path.Combine(folder, "opencode.db");
        var source = new OpenCodeSource();
        Check(!source.Detect(folder), "nothing there yet");
        using (var db = MakeDb(file))
        {
            var facts = AgentRules.With("- Use pnpm");
            Session(db, "ses_one", "Fix the login");
            Session(db, "ses_child", "Look around", parent: "ses_one");
            Session(db, "ses_facts", ContextStore.Prepend(facts, "Real title"));
            Message(db, "ses_one", "m1", "user", 1, JsonSerializer.Serialize(new { text = ContextStore.Prepend(facts, "Fix it, it's broken"), files = Array.Empty<object>() }));
            Message(db, "ses_one", "m2", "assistant", 2, """{"model":{"id":"claude-sonnet-5.5","providerID":"openrouter"},"content":[]}""");
            Part(db, "ses_one", "m2", 1, "tool", """{"type":"tool","name":"read","state":{"status":"completed","input":{"path":"a.txt"}}}""");
            Part(db, "ses_one", "m2", 0, "text", """{"type":"text","text":"Reading."}""");
            Part(db, "ses_one", "m2", 2, "text", "{damaged");
            Message(db, "ses_one", "m3", "idle", 3, """{"outcome":"succeeded"}""");
            Message(db, "ses_one", "m4", "assistant", 4, """{"content":[{"type":"text","text":"Inline."}]}""");
            Message(db, "ses_one", "m5", "assistant", 5, """{"content":[],"error":{"type":"provider.auth","message":"no credit","response":{"body":"sk-secret123"}}}""");

            // OpenCode still has it open: what's only in the -wal file is there too.
            var list = source.List(folder);
            var one = list.Single(s => s.Id == "ses_one");
            Check(source.Detect(folder) && list.Count == 3 && one.Title == "Fix the login" && one.Model == "openrouter/claude-sonnet-5.5" && one.Tokens == 214 && one.Messages == 4 && one.Kind == "chat", "a chat in the list");
            Check(one.Project == "C:/work/app".Replace('/', Path.DirectorySeparatorChar) && one.Started?.Year == 2026 && one.FilePath == file, "its folder, time and file");
            Check(list.Single(s => s.Id == "ses_child") is { Kind: "subagent", ParentId: "ses_one" }, "a subagent");
            Check(list.Single(s => s.Id == "ses_facts").Title == "Real title", "saved facts aren't the title");
            var chat = source.Get(folder, one);
            Check(chat.Count == 4 && chat[0].IsUser && chat[0].Text == "Fix it, it's broken", "the prompt, without the saved facts");
            Check(chat[1].Text == "Reading." && chat[1].Tools.Single().Name == "read" && chat[1].Model == "openrouter/claude-sonnet-5.5", "the answer and its tool; a damaged part is left out");
            Check(chat[2].Text == "Inline." && chat[3].Text.Contains("no credit") && !chat[3].Text.Contains("secret"), "text kept in the message, and an error's message only");
            Check(source.List(Path.Combine(folder, "storage")).Count == 3 && source.List(file).Count == 3 && source.Detect(file), "the folder set in older versions, or the database itself, works too");
            Check(source.Get(folder, new SessionInfo { Id = "x' OR '1'='1", FilePath = file }).Count == 0, "an id is never part of the query");

            // Locked for longer than SkreetOs waits: the list from before, not half of one.
            db.Exec("PRAGMA journal_mode = DELETE");
            db.Exec("BEGIN EXCLUSIVE");
            Check(!File.Exists(file + "-wal") && Problem(() => new OpenCodeSource().List(folder))?.Contains("tries again") == true, "without a -wal file its locks count too");
            File.WriteAllText(file + "-wal", "");   // in use, as far as anyone can see
            Check(source.List(folder).Count == 3, "locked: what was there before");
            Check(Problem(() => new OpenCodeSource().List(folder))?.Contains("tries again") == true, "locked from the start: says so");
            db.Exec("COMMIT");
        }
        foreach (var side in new[] { "-wal", "-shm", "-journal" }) File.Delete(file + side);
        using (var db = new SqliteDb(file)) db.Exec("PRAGMA journal_mode = WAL");
        foreach (var side in new[] { "-wal", "-shm" }) File.Delete(file + side);

        // Closed: not one byte changes and no file appears beside it.
        var before = File.ReadAllBytes(file);
        var written = File.GetLastWriteTimeUtc(file);
        Check(source.List(folder).Count == 3 && source.Get(folder, source.List(folder).Single(s => s.Id == "ses_one")).Count == 4, "read while OpenCode is closed");
        Check(File.ReadAllBytes(file).SequenceEqual(before) && File.GetLastWriteTimeUtc(file) == written && Directory.GetFiles(folder).Length == 1, "reading leaves no trace");

        // OpenCode starts and writes just while the file is read without locks: read again, with them.
        SqliteDb started = null;
        WinSqlite.ReadAsFile = () => { if (started != null) return; started = new SqliteDb(file); Session(started, "ses_late", "Just now"); };
        try { Check(WinSqlite.QueryForeign(file, "SELECT id FROM session_v2").Count == 4, "a chat that begins during the read is there"); }
        finally { WinSqlite.ReadAsFile = null; started?.Dispose(); }

#if WINDOWS   // the alerts about chats outside SkreetOs are only in the window
        // Its database isn't a log: lines in it that look like Claude's don't make a chat "working".
        var log = Path.Combine(folder, "looks-like-a-log.db");
        File.WriteAllText(log, "{\"type\":\"user\",\"message\":{\"content\":\"hi\"}}\n");
        Check(TurnProbe.Read(new SessionInfo { Source = "claude", FilePath = log }) == TurnState.Working && TurnProbe.Read(new SessionInfo { Source = "opencode", FilePath = log }) == TurnState.Unknown, "no turn state from a database");
#endif

        var other = Directory.CreateDirectory(Path.Combine(temp, "newer")).FullName;
        using (var db = new SqliteDb(Path.Combine(other, "opencode.db"))) db.Exec("CREATE TABLE session_v3 (id text)");
        Check(Problem(() => source.List(other))?.Contains("can't read yet") == true, "a layout SkreetOs doesn't know is said, not shown as empty");
    }

    static void OldFiles(string temp)
    {
        var data = Path.Combine(temp, "old", "opencode");
        void Json(string path, object value)
        {
            var full = Path.Combine(data, "storage", path);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, JsonSerializer.Serialize(value));
        }
        foreach (var id in new[] { "ses_old", "ses_both" })
            Json($"session/p/{id}.json", new { id, title = "Old " + id, directory = temp, time = new { created = 1798077486075, updated = 1798077486075 } });
        Json("message/ses_old/m1.json", new { id = "m1", role = "user", time = new { created = 1 } });
        Json("part/m1/p1.json", new { type = "text", text = "hello" });
        var source = new OpenCodeSource();
        foreach (var root in new[] { data, Path.Combine(data, "storage") })
        {
            var list = source.List(root);
            Check(source.Detect(root) && list.Count == 2 && source.Get(root, list.Single(s => s.Id == "ses_old")).Single().Text == "hello", "the older JSON files, from " + root);
        }
        using (var db = MakeDb(Path.Combine(data, "opencode.db"))) Session(db, "ses_both", "New title");
        var merged = source.List(data);
        Check(merged.Count == 2 && merged.Single(s => s.Id == "ses_both").Title == "New title", "both kinds together, each chat once");
        Check(merged.Single(s => s.Id == "ses_both").CanContinue && !merged.Single(s => s.Id == "ses_old").CanContinue, "only a chat OpenCode still knows can be continued");
    }

    // ---------------- the stream ----------------
    static void Stream()
    {
        var provider = Providers.Get("opencode");
        var chat = new ChatSession { Tool = "opencode", PendingModel = "fake/one" };
        var seen = new List<ChatMessage>();
        string label = null, detail = null;
        var activity = new ChatRunner.TurnActivity((l, d) => (label, detail) = (l, d));
        void Feed(string json) { using var d = JsonDocument.Parse(json); provider.Handle(d.RootElement, chat, seen.Add, activity); }
        Feed("""{"type":"step_start","sessionID":"ses_d5a3aec1effeBeICJdlkiinVNU","part":{}}""");
        Check(chat.SessionId == "ses_d5a3aec1effeBeICJdlkiinVNU" && chat.Activity == "Thinking", "its session id is kept");
        Check(!ChatRunner.IsSessionId("--continue") && !ChatRunner.IsSessionId("ses_x y zzzz"), "an id can't be an option");
        Feed("""{"type":"text","part":{"type":"text","text":"Working."}}""");
        Feed("""{"type":"tool_use","part":{"type":"tool","tool":"read","state":{"status":"completed","input":{"path":"a.txt"},"output":"x"}}}""");
        Check(seen.Count == 2 && seen[0].Text == "Working." && seen[0].Model == "fake/one" && seen[1].Tools.Single().Name == "read" && label == "Last tool" && detail.Contains("a.txt"), "text, then a tool");
        Feed("""{"type":"tool_use","part":{"type":"tool","tool":"write","state":{"status":"error","input":{"path":"b.txt"},"error":"Permission denied: edit"}}}""");
        Check(label == "Tool failed" && detail.Contains("Permission denied"), "a refused tool says why");
        Feed("""{"type":"step_finish","part":{"cost":0.5,"tokens":{"input":100,"output":7,"reasoning":3,"cache":{"read":40,"write":10}}}}""");
        Feed("""{"type":"step_finish","part":{"cost":0,"tokens":{"input":200,"output":5}}}""");
        Check(chat.TokensIn == 350 && chat.TokensOut == 15 && chat.CostUsd == 0.5 && chat.ContextTokens == 205, "tokens and cost of every step; the context is the last one's");
        Feed("""{"type":"error","error":{"type":"unknown","message":"Agent not found"}}""");
        Feed("""{"type":"error"}""");
        Feed("""{"type":"something_new","part":[1]}""");
        Check(seen.Count == 5 && seen[3].Text.Contains("Agent not found") && seen[4].Text.Contains("unknown error"), "errors are shown, unknown events aren't");
    }

    // ---------------- permissions and arguments ----------------
    static JsonElement ConfigOf(ProcessStartInfo psi) => JsonDocument.Parse(psi.Environment["OPENCODE_CONFIG_CONTENT"]).RootElement;
    static string After(ProcessStartInfo psi, string option) => psi.ArgumentList.SkipWhile(a => a != option).Skip(1).FirstOrDefault();

    static void Rules(string temp)
    {
        var folder = Directory.CreateDirectory(Path.Combine(temp, "repo", "app")).FullName;
        Directory.CreateDirectory(Path.Combine(temp, "repo", ".git"));
        var extra = Directory.CreateDirectory(Path.Combine(temp, "extra")).FullName;
        File.WriteAllText(Path.Combine(temp, "repo", "CLAUDE.md"), "x");
        foreach (var name in new[] { "AGENTS.md", "CLAUDE.md" }) File.WriteAllText(Path.Combine(folder, name), "x");
        ProcessStartInfo Turn(TurnOptions o, string session = null)
        {
            o.Folder = folder;
            return ChatRunner.PrepareTurn(new ChatSession { Tool = "opencode", SessionId = session }, "hi", o).StartInfo;
        }
        OpenCodeProvider.ExeForTests = Self;
        try
        {
            foreach (var (o, edits) in new[]
            {
                (new TurnOptions { Permission = "read-only" }, false), (new TurnOptions { Permission = "edit" }, true), (new TurnOptions { Permission = "yolo" }, false),
                (new TurnOptions { Permission = null }, false), (new TurnOptions { Permission = "full", Unattended = true }, false)
            })
            {
                var psi = Turn(o);
                var agent = After(psi, "--agent");
                var rules = ConfigOf(psi).GetProperty("agents").GetProperty(agent).GetProperty("permissions").EnumerateArray()
                    .Select(r => (Action: Util.Str(r, "action"), Resource: Util.Str(r, "resource"), Effect: Util.Str(r, "effect"))).ToList();
                var allowed = rules.Where(r => r.Effect == "allow").Select(r => r.Action).Distinct().Order();
                Check(rules[0] == ("*", "*", "deny") && allowed.SequenceEqual(edits ? new[] { "edit", "glob", "grep", "read" } : new[] { "glob", "grep", "read" }) && rules.All(r => r.Effect is "allow" or "deny"),
                      $"{o.Permission}: everything is refused but what the mode names");
                Check(psi.Environment["OPENCODE_DISABLE_PROJECT_CONFIG"] == "1" && psi.ArgumentList.Contains("--standalone") && !psi.ArgumentList.Contains("--auto"), "no project settings, a server of its own, nothing approved by itself");
                Check(ConfigOf(psi).GetProperty("formatter").ValueKind == JsonValueKind.False, "no formatter commands after an edit");
            }
            Check(After(Turn(new() { Permission = "edit" }), "--agent") != After(Turn(new() { Permission = "edit" }), "--agent"), "a project can't know the agent's name");
            var full = Turn(new() { Permission = "full" });
            var saved = Providers.Get("opencode");
            Check(saved.SavedPermission("yolo") == "read-only" && saved.SavedPermission(null) == "edit" && saved.SavedPermission("full") == "full", "a saved mode it doesn't know is read-only in the window too");
            Check(Providers.Get("codex").SavedPermission("yolo") == Providers.Get("codex").DefaultPermission, "the other agents as before");
            Check(saved.InstallHint.Contains("@opencode/cli") || saved.InstallHint.Contains("/v2/"), "the hint is for OpenCode 2");
            Check(After(full, "--agent") == "build" && !full.ArgumentList.Contains("--auto"), "Allow all is OpenCode's own agent, without --auto");

            var instructions = ConfigOf(Turn(new() { Permission = "edit" })).GetProperty("instructions").EnumerateArray().Select(i => i.GetString()).ToList();
            Check(instructions.Count == 2 && instructions[0].EndsWith("app/AGENTS.md") && instructions[1].EndsWith("repo/CLAUDE.md"), "the project's instructions still count: " + string.Join(", ", instructions));

            var secret = Path.Combine(temp, "secret.txt");
            File.WriteAllText(secret, "x");
            var agents = Path.Combine(folder, "AGENTS.md");
            File.Delete(agents);
            try
            {
                File.CreateSymbolicLink(agents, secret);
                Check(OpenCodeProvider.Instructions(folder).All(i => !i.Contains("AGENTS.md")), "an AGENTS.md that leads out of the project isn't handed over");
                File.Delete(agents);
                File.CreateSymbolicLink(agents, Path.Combine(temp, "repo", "CLAUDE.md"));
                Check(OpenCodeProvider.Instructions(folder).Count == 2, "one that leads elsewhere in the repository is");
            }
            catch (IOException ex) when (OperatingSystem.IsWindows()) { Console.WriteLine("  (links weren't checked: Windows doesn't let this account make them: " + ex.Message.Trim() + ")"); }
            File.Delete(agents);

            var limits = OpenCodeProvider.Rules(true, folder, new[] { extra, "/odd*name" });
            var at = limits.FindIndex(r => r["action"] == "edit" && r["resource"] == "../*" && r["effect"] == "deny");
            Check(at > 0 && limits.FindIndex(r => r["action"] == "edit" && r["resource"] == "../../extra/*" && r["effect"] == "allow") > at, "edits stay in the folder and the extra folders");
            Check(!limits.Any(r => r["resource"].Contains("odd")) && limits.Last()["resource"].Contains(".git"), "a folder that would be a pattern stays closed; .git too");

            var go = Turn(new() { Permission = "edit", Model = "openrouter/~anthropic/claude-opus-latest#high", Fork = true, AddDirs = new() { extra } }, "ses_d5a3aec1effeBeICJdlkiinVNU");
            Check(After(go, "--model") == "openrouter/~anthropic/claude-opus-latest#high" && After(go, "--session") == "ses_d5a3aec1effeBeICJdlkiinVNU" && go.ArgumentList.Contains("--fork"), "model, resume and copy");
            foreach (var bad in new[] { "opus", "--auto", "a/b c", "x/$(id)" })
                Check(Problem(() => Turn(new() { Model = bad }))?.Contains("provider/model") == true, "not a model name, and not another one instead: " + bad);
            Check(OpenCodeProvider.SignInCommand().EndsWith("--standalone auth login") && OpenCodeProvider.SignInCommand().Contains(Self), "the sign-in command");
        }
        finally { OpenCodeProvider.ExeForTests = null; }
    }

    // ---------------- whole turns, with this program as the CLI ----------------
    static async Task Turns(string temp, Func<Task> whileFake)
    {
        var folder = Directory.CreateDirectory(Path.Combine(temp, "turns")).FullName;
        var said = Path.Combine(temp, "said.json");
        Environment.SetEnvironmentVariable(FakeVariable, said);
        OpenCodeProvider.ExeForTests = Self;
        try
        {
            var chat = new ChatSession { Tool = "opencode" };
            var seen = new List<ChatMessage>();
            Process running = null;
            Task<int> Say(string prompt, Func<bool> stopped = null) => ChatRunner.RunTurn(chat, prompt,
                new TurnOptions { Folder = folder, Permission = "edit", Model = "openrouter/anthropic/claude-sonnet-5.5", Context = "- Use pnpm" },
                m => { lock (seen) seen.Add(m); }, (_, _) => { }, _ => { }, p => running = p, stopped);
            (List<string> Args, string Prompt) Said()
            {
                using var d = JsonDocument.Parse(File.ReadAllText(said));
                return (d.RootElement.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToList(), Util.Str(d.RootElement, "prompt"));
            }

            const string nasty = "Say \"hi\" & del *.* | $(id) `x` %PATH% ü ✓\n--auto";
            Check(await Say(nasty) == 0, "a turn");
            Check(ContextStore.StripInjected(Said().Prompt) == nasty && Said().Prompt.Contains("Use pnpm"), "the prompt arrives as typed, after the saved facts");
            Check(!Said().Args.Any(a => a.Contains("del *") || a == "--auto"), "and never as an argument");
            Check(seen.Single().Text == "First ✓" && seen[0].Speaker == "OpenCode" && chat.TokensIn == 140 && chat.TokensOut == 10 && chat.CostUsd == 0.25, "its answer and usage");

            Check(await Say("again") == 0 && Said().Prompt == "again", "saved facts only at the start of a chat");
            Check(Said().Args.SkipWhile(a => a != "--session").Skip(1).First() == chat.SessionId, "the next message continues the chat");

            seen.Clear();
            Check(await Say("FAIL") == 1 && seen.Single().Text is var error && error.Contains("no credit") && error.Contains("sign-in") && !error.Contains("secret"), "a refusal by the provider, once, without its raw answer");
            seen.Clear();
            Check(await Say("CRASH") == 3 && seen.Single().Text.Contains("it fell over"), "a crash says what it printed");

            seen.Clear();
            var stopping = false;
            var slow = Say("SLOW", () => stopping);
            for (var i = 0; i < 200 && seen.Count == 0; i++) await Task.Delay(100);
            Check(seen.Count == 1 && !slow.IsCompleted, "text shows while the turn is still going");
            stopping = true;
            running.Kill(true);
            await slow.WaitAsync(TimeSpan.FromSeconds(20));
            Check(seen.Count == 1 && chat.Activity == null, "Stop ends it, without an error");

            OpenCodeProvider.ForgetModels();
            Check((await OpenCodeProvider.Models()).SequenceEqual(new[] { "openrouter/anthropic/claude-sonnet-5.5", "openrouter/~x/latest", "opencode/free" }) && OpenCodeProvider.KnownModels.Count == 3, "the models it lists");
            OpenCodeProvider.ForgetModels();
            OpenCodeProvider.ExeForTests = Path.Combine(temp, "gone");
            Check((await OpenCodeProvider.Models()).Count == 0 && OpenCodeProvider.Models().IsCompletedSuccessfully, "no answer: an empty list, and not asked again at once");
            OpenCodeProvider.ForgetModels();
            OpenCodeProvider.ExeForTests = Self;
            Check((await OpenCodeProvider.Models()).Count == 3, "and it can be asked again");
            if (whileFake != null) await whileFake();
        }
        finally
        {
            OpenCodeProvider.ExeForTests = null;
            OpenCodeProvider.ForgetModels();
            Environment.SetEnvironmentVariable(FakeVariable, null);
        }
    }

    // Called by ProfileTests while the profile is Work.
    public static void Work(string home, string project)
    {
        OpenCodeProvider.ExeForTests = Self;
        Environment.SetEnvironmentVariable("OPENCODE_DB", Path.Combine(home, "personal.db"));
        try
        {
            foreach (var mode in new[] { "read-only", "full" })
            {
                var env = ChatRunner.PrepareTurn(new ChatSession { Tool = "opencode" }, "hi", new TurnOptions { Folder = project, Permission = mode }).StartInfo.Environment;
                Check(Path.Combine(env["XDG_DATA_HOME"], "opencode") == Accounts.OpenCodeData && Path.Combine(env["XDG_CONFIG_HOME"], "opencode") == Accounts.OpenCodeConfig
                      && env["XDG_STATE_HOME"].Contains("accounts") && env["XDG_CACHE_HOME"].Contains("accounts"), "Work's OpenCode has folders of its own");
                Check(!env.ContainsKey("OPENCODE_DB") && env["OPENCODE_DISABLE_PROJECT_CONFIG"] == "1" && env["OPENCODE_DISABLE_CLAUDE_CODE"] == "1", "and none of Personal's settings");
            }
            var full = ChatRunner.PrepareTurn(new ChatSession { Tool = "opencode" }, "hi", new TurnOptions { Folder = project, Permission = "full" }).StartInfo;
            Check(ConfigOf(full).GetProperty("agents").GetProperty("build").GetProperty("permissions").EnumerateArray().Single() is var skill && Util.Str(skill, "action") == "skill" && Util.Str(skill, "effect") == "deny", "nor Personal's shared skills");
            Check(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is not string x || !x.Contains("accounts"), "git and terminals don't get OpenCode's folders");
            Check(OpenCodeProvider.SignInCommand().Contains(Path.GetDirectoryName(Accounts.OpenCodeData)), "signing in goes to Work's folder");
            foreach (var folder in new[] { ".local/share/opencode", ".config/opencode", ".local/state/opencode", ".opencode" })
                Check(Profiles.Refusal(Path.Combine(home, folder)) != null, "Work refuses Personal's " + folder);
            // Personal's folders moved elsewhere by its variables; and Work's own, in a terminal where you signed in to Work.
            var usual = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            try
            {
                var moved = Path.Combine(home, "moved");
                Check(Profiles.Refusal(Path.Combine(moved, "opencode")) == null, "an ordinary folder");
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", moved);
                Check(Profiles.Refusal(Path.Combine(moved, "opencode", "opencode.db")) != null && Profiles.Refusal(Path.Combine(moved, "project")) == null, "Work refuses Personal's moved OpenCode folder, and only that");
                Check(Profiles.Refusal(Path.Combine(home, "personal.db")) != null, "and its database set by OPENCODE_DB");
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.GetDirectoryName(Accounts.OpenCodeData));
                Check(Profiles.Refusal(Accounts.OpenCodeData) == null, "but never its own");
            }
            finally { Environment.SetEnvironmentVariable("XDG_DATA_HOME", usual); }
        }
        finally { Environment.SetEnvironmentVariable("OPENCODE_DB", null); OpenCodeProvider.ExeForTests = null; }
    }
}
