using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    public abstract class Source
    {
        public abstract string Id { get; }
        public abstract string Name { get; }
        public abstract string Vendor { get; }
        public abstract string Note { get; }
        public abstract string DefaultPath { get; }
        public virtual bool Detect(string root) => Directory.Exists(root);
        public abstract List<SessionInfo> List(string root);
        public abstract List<ChatMessage> Get(string root, SessionInfo s);

        // Summaries are cached by file path + modified time + size, so refreshes only re-read changed files.
        readonly Dictionary<string, (DateTime m, long len, SessionInfo v)> cache = new Dictionary<string, (DateTime, long, SessionInfo)>();
        protected SessionInfo Cached(string file, Func<FileInfo, SessionInfo> parse)
        {
            var fi = new FileInfo(file);
            lock (cache)
            {
                if (cache.TryGetValue(file, out var hit) && hit.m == fi.LastWriteTimeUtc && hit.len == fi.Length) return hit.v;
            }
            var v = parse(fi);
            lock (cache) cache[file] = (fi.LastWriteTimeUtc, fi.Length, v);
            return v;
        }

        protected SessionInfo NewSession(string file) => new SessionInfo { Source = Id, SourceName = Name, FilePath = file };
    }

    // ---------------- Claude Code ----------------
    public class ClaudeSource : Source
    {
        public override string Id => "claude";
        public override string Name => "Claude Code";
        public override string Vendor => "Anthropic";
        public override string Note => "Claude Code sessions, including the Code tab of the Claude desktop app, and their subagents.";
        public override string DefaultPath => Path.Combine(Accounts.Claude, "projects");

        class Parsed
        {
            public List<ChatMessage> Msgs = new List<ChatMessage>();
            public string Title = "", CustomTitle = "", Model = "", Cwd = "", Branch = "", Entry = "";
            public DateTime? Started; public long Tokens, Context;
        }

        Parsed Parse(string file)
        {
            var p = new Parsed();
            Util.ForEachJsonLine(file, r =>
            {
                var type = Util.Str(r, "type");
                if (type == "rate_limit_event" && Util.Has(r, "rate_limit_info", out var rate)
                    && Util.Date(Util.Str(r, "timestamp")) is DateTime seen) PlanUsage.Claude(rate, seen);
                if (type == "custom-title" && Util.Str(r, "customTitle") is string ct) p.CustomTitle = ct;
                if (type == "summary" && p.CustomTitle == "" && Util.Str(r, "summary") is string sm) p.CustomTitle = sm;
                if (type != "user" && type != "assistant") return;
                if (Util.Bool(r, "isMeta") || !Util.Has(r, "message", out var msg)) return;
                var ts = Util.Date(Util.Str(r, "timestamp"));
                p.Started ??= ts;
                if (p.Cwd == "" && Util.Str(r, "cwd") is string cwd) p.Cwd = cwd;
                if (Util.Str(r, "gitBranch") is string br && br != "") p.Branch = br;
                if (p.Entry == "" && Util.Str(r, "entrypoint") is string ep) p.Entry = ep;

                var model = Util.Str(msg, "model") ?? "";
                if (model == "<synthetic>") model = "";
                if (type == "assistant")
                {
                    if (model != "") p.Model = model;
                    if (Util.Has(msg, "usage", out var u))
                    {
                        p.Tokens += Util.Num(u, "input_tokens") + Util.Num(u, "output_tokens") + Util.Num(u, "cache_creation_input_tokens");
                        if (!Util.Bool(r, "isSidechain") && model != "") p.Context = Util.ClaudeContext(u);
                    }
                }

                var texts = new List<string>(); var tools = new List<ToolCall>(); bool onlyResults = false;
                if (Util.Has(msg, "content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String) texts.Add(content.GetString());
                    else if (content.ValueKind == JsonValueKind.Array)
                    {
                        int nonResult = 0, total = 0;
                        foreach (var c in content.EnumerateArray())
                        {
                            total++;
                            var ctype = Util.Str(c, "type");
                            if (ctype != "tool_result") nonResult++;
                            if (ctype == "text" && Util.Str(c, "text") is string t) texts.Add(t);
                            else if (ctype == "tool_use")
                                tools.Add(new ToolCall { Name = Util.Str(c, "name"), Input = Util.Has(c, "input", out var inp) ? Util.Brief(inp) : "" });
                        }
                        onlyResults = total > 0 && nonResult == 0;
                    }
                }
                if (onlyResults) return;
                var text = string.Join("\n\n", texts);
                if (type == "user") text = Util.StripTags(text);
                if (text == "" && tools.Count == 0) return;
                bool result = type == "user" && Util.HoldsResult(text);
                if (type == "user" && p.Title == "" && text != "" && !result) p.Title = text;
                p.Msgs.Add(new ChatMessage { Role = type, Text = text, CopyAs = result ? ChatMessage.ResultStays : null, Tools = tools, Ts = ts, Model = model, Speaker = "Claude" });
            });
            return p;
        }

        public override List<SessionInfo> List(string root)
        {
            var list = new List<SessionInfo>();
            foreach (var f in Util.Files(root, "*.jsonl", 4))
            {
                try
                {
                    list.Add(Cached(f, fi =>
                    {
                        var rel = Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar);
                        int subIdx = Array.IndexOf(rel, "subagents");
                        bool isSub = subIdx > 0;
                        var p = Parse(f);
                        string agentType = null, desc = null, metaModel = null;
                        if (isSub)
                        {
                            try
                            {
                                using var d = JsonDocument.Parse(Util.ReadShared(Path.ChangeExtension(f, ".meta.json")));
                                agentType = Util.Str(d.RootElement, "agentType");
                                desc = Util.Str(d.RootElement, "description");
                                metaModel = Util.Str(d.RootElement, "model");
                            }
                            catch { }
                        }
                        var s = NewSession(f);
                        s.Id = Path.GetFileNameWithoutExtension(f);
                        s.Kind = isSub ? "subagent" : "chat";
                        s.ParentId = isSub ? rel[subIdx - 1] : null;
                        s.AgentType = isSub ? (agentType ?? "subagent") : null;
                        s.Title = isSub ? (desc ?? Util.OneLine(p.Title)) : (p.CustomTitle != "" ? p.CustomTitle : Util.OneLine(p.Title));
                        if (string.IsNullOrEmpty(s.Title)) s.Title = "(no messages yet)";
                        s.Project = p.Cwd != "" ? p.Cwd : rel[0];
                        s.Branch = p.Branch;
                        s.Model = p.Model != "" ? p.Model : (metaModel ?? "");
                        s.Started = p.Started;
                        s.Updated = fi.LastWriteTimeUtc;
                        s.Messages = p.Msgs.Count;
                        s.Tokens = p.Tokens;
                        s.ContextTokens = p.Context;
                        s.Origin = p.Entry;
                        return s;
                    }));
                }
                catch { /* unreadable file */ }
            }
            return list;
        }

        public override List<ChatMessage> Get(string root, SessionInfo s)
        {
            var msgs = Parse(s.FilePath).Msgs;
            foreach (var m in msgs) m.Text = Util.Clip(m.Text);
            return msgs;
        }
    }

    // ---------------- OpenAI Codex ----------------
    public class CodexSource : Source
    {
        public override string Id => "codex";
        public override string Name => "Codex";
        public override string Vendor => "OpenAI";
        public override string Note => "OpenAI Codex sessions (CLI, IDE extension and desktop app).";
        public override string DefaultPath => Path.Combine(Accounts.Codex, "sessions");

        static readonly Regex Uuid = new Regex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase);

        static bool Boilerplate(string t)
        {
            var s = (t ?? "").Trim();
            return s == "" || Regex.IsMatch(s, "^<(environment_context|user_instructions|permissions|turn_aborted)") || s.StartsWith("# AGENTS.md instructions");
        }

        static string ContentText(JsonElement c)
        {
            if (c.ValueKind == JsonValueKind.String) return c.GetString();
            if (c.ValueKind != JsonValueKind.Array) return "";
            return string.Join("\n\n", c.EnumerateArray().Select(x => Util.Str(x, "text")).Where(x => !string.IsNullOrEmpty(x)));
        }

        class Parsed
        {
            public List<ChatMessage> Msgs = new List<ChatMessage>();
            public string Id = "", Cwd = "", Origin = "", Model = "", Title = "";
            public string Parent, Agent, Nickname;
            public long Tokens, Context, Window; public DateTime? Started;
        }

        Parsed Parse(string file)
        {
            var p = new Parsed();
            long ordinal = -1, historyStart = 0;
            bool metadataSeen = false;
            Util.ForEachJsonLine(file, r =>
            {
                if (++ordinal < historyStart) return;
                var type = Util.Str(r, "type");
                var ts = Util.Date(Util.Str(r, "timestamp"));
                p.Started ??= ts;
                if (!Util.Has(r, "payload", out var pl)) return;
                var ptype = Util.Str(pl, "type");
                if (type == "event_msg" && ptype == "token_count" && ts.HasValue && Util.Has(pl, "rate_limits", out var limits))
                    PlanUsage.Codex(limits, ts.Value);
                if (type == "session_meta")
                {
                    // Spawned threads can contain a copy of the parent's entire rollout.
                    if (metadataSeen) return;
                    metadataSeen = true;
                    p.Id = Util.Str(pl, "id") ?? p.Id;
                    Util.Has(pl, "source", out var source);
                    bool child = Util.Has(source, "subagent", out var sub);
                    Util.Has(sub, "thread_spawn", out var spawn);
                    string Field(string key) => Util.Str(pl, key) ?? Util.Str(spawn, key);
                    p.Parent = Field("parent_thread_id");
                    if (child || !string.IsNullOrWhiteSpace(p.Parent))
                    {
                        historyStart = Util.Num(pl, "subagent_history_start_ordinal");
                        p.Nickname = Field("agent_nickname");
                        p.Agent = Field("agent_role") ?? Util.Str(sub, "other") ?? Field("agent_path")?.Split('/').LastOrDefault()
                            ?? (sub.ValueKind == JsonValueKind.String ? sub.GetString() : null) ?? "subagent";
                    }
                    p.Cwd = Util.Str(pl, "cwd") ?? p.Cwd;
                    p.Origin = Util.Str(pl, "originator") ?? Util.Str(pl, "source") ?? p.Origin;
                }
                else if (type == "turn_context" && Util.Str(pl, "model") is string m) p.Model = m;
                else if (type == "event_msg" && ptype == "token_count" && Util.Has(pl, "info", out var info) && Util.Has(info, "total_token_usage", out var tot))
                {
                    p.Tokens = Math.Max(p.Tokens, Util.Num(tot, "total_tokens"));
                    if (Util.Has(info, "last_token_usage", out var last)) p.Context = Util.Num(last, "input_tokens") + Util.Num(last, "output_tokens");
                    if (Util.Num(info, "model_context_window") is var w && w > 0) p.Window = w;
                }
                else if (type == "token_usage_record")
                {
                    if (Util.Has(pl, "thread_token_usage", out var total))
                        p.Tokens = Math.Max(p.Tokens, Util.Num(total, "total_tokens"));
                    if (Util.Has(pl, "usage", out var usage))
                        p.Context = Util.Num(usage, "input_tokens") + Util.Num(usage, "output_tokens");
                }
                else if (type == "response_item")
                {
                    var role = Util.Str(pl, "role");
                    if (ptype == "agent_message" && p.Agent != null && Util.Has(pl, "content", out var body))
                    {
                        var task = ContentText(body);
                        if (task.Length == 0) return;
                        if (p.Title == "") p.Title = task;
                        p.Msgs.Add(new ChatMessage { Role = "user", Text = task, Ts = ts, Speaker = Util.Str(pl, "author") });
                    }
                    else if (ptype == "message" && (role == "user" || role == "assistant"))
                    {
                        var text = Util.Has(pl, "content", out var c) ? ContentText(c) : "";
                        if (role == "user") text = ContextStore.StripInjected(text);   // facts SkreetOs put in front of a first prompt
                        if (role == "user" && Boilerplate(text)) return;
                        bool result = role == "user" && Util.HoldsResult(text);
                        if (role == "user" && p.Title == "" && !result) p.Title = text;
                        p.Msgs.Add(new ChatMessage { Role = role, Text = text, CopyAs = result ? ChatMessage.ResultStays : null, Ts = ts, Model = p.Model, Speaker = "Codex" });
                    }
                    else if (ptype == "function_call" || ptype == "custom_tool_call" || ptype == "local_shell_call")
                    {
                        string input = "";
                        if (Util.Has(pl, "arguments", out var a)) input = Util.Brief(a);
                        else if (Util.Has(pl, "input", out var i)) input = Util.Brief(i);
                        else if (Util.Has(pl, "action", out var act)) input = Util.Brief(act);
                        var tool = new ToolCall { Name = Util.Str(pl, "name") ?? ptype, Input = input };
                        var last = p.Msgs.LastOrDefault();
                        if (last != null && last.Role == "assistant") last.Tools.Add(tool);
                        else p.Msgs.Add(new ChatMessage { Role = "assistant", Text = "", Tools = new List<ToolCall> { tool }, Ts = ts, Model = p.Model, Speaker = "Codex" });
                    }
                }
                else if (type == "realtime_item" && ptype == "transcript_segment" && Util.Str(pl, "text") is string vt && vt != "")
                {
                    var role = Util.Str(pl, "role") == "user" ? "user" : "assistant";
                    if (role == "user" && p.Title == "") p.Title = vt;
                    p.Msgs.Add(new ChatMessage { Role = role, Text = vt, Ts = ts, Model = p.Model, Speaker = "Codex (voice)" });
                }
            });
            return p;
        }

        Dictionary<string, string> Index(string root)
        {
            var idx = new Dictionary<string, string>();
            var file = Path.Combine(Path.GetDirectoryName(root.TrimEnd('\\', '/')) ?? root, "session_index.jsonl");
            if (!File.Exists(file)) return idx;
            try
            {
                Util.ForEachJsonLine(file, r =>
                {
                    if (Util.Str(r, "id") is string id && Util.Str(r, "thread_name") is string n && n != "") idx[id] = n;
                });
            }
            catch { }
            return idx;
        }

        public override List<SessionInfo> List(string root)
        {
            var idx = Index(root);
            var list = new List<SessionInfo>();
            foreach (var f in Util.Files(root, "*.jsonl", 5))
            {
                try
                {
                    var s = Cached(f, fi =>
                    {
                        var p = Parse(f);
                        var s2 = NewSession(f);
                        s2.Id = p.Id != "" ? p.Id : (Uuid.Match(Path.GetFileName(f)) is var mm && mm.Success ? mm.Value : Path.GetFileNameWithoutExtension(f));
                        s2.Title = Util.OneLine(p.Title);
                        if (p.Agent != null)
                        {
                            s2.Kind = "subagent";
                            s2.ParentId = p.Parent;
                            s2.AgentType = p.Agent;
                            s2.AgentNickname = p.Nickname;
                        }
                        s2.Project = p.Cwd; s2.Model = p.Model; s2.Started = p.Started;
                        s2.Updated = fi.LastWriteTimeUtc; s2.Messages = p.Msgs.Count; s2.Tokens = p.Tokens; s2.Origin = p.Origin;
                        s2.ContextTokens = p.Context; s2.ContextWindow = p.Window;
                        return s2;
                    });
                    if (idx.TryGetValue(s.Id, out var name)) s.Title = name;
                    if (string.IsNullOrEmpty(s.Title)) s.Title = "(no messages yet)";
                    list.Add(s);
                }
                catch { }
            }
            return list;
        }

        public override List<ChatMessage> Get(string root, SessionInfo s)
        {
            var msgs = Parse(s.FilePath).Msgs;
            foreach (var m in msgs) m.Text = Util.Clip(m.Text);
            return msgs;
        }
    }

    // ---------------- OpenCode ----------------
    // OpenCode 2 keeps its chats in opencode.db (SQLite), read here and never written. Versions before that kept JSON files
    // under storage/. Both are shown; a chat in both comes from the database. The folder is the one holding opencode.db, but
    // its storage folder (what SkreetOs asked for before) or the database itself work as well.
    public class OpenCodeSource : Source
    {
        public override string Id => "opencode";
        public override string Name => "OpenCode";
        public override string Vendor => "Any provider";
        public override string Note => "OpenCode sessions. Uses whichever AI providers you log into inside OpenCode.";
        public override string DefaultPath => Accounts.OpenCodeData;
        public override bool Detect(string root) => Where(root) is var (db, json) && (File.Exists(db) || Directory.Exists(Path.Combine(json, "session")));

        static (string Db, string Json) Where(string root)
        {
            root = Platform.TrimEnd(root);
            var data = root.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(root).Equals("storage", StringComparison.OrdinalIgnoreCase)
                       || Directory.Exists(Path.Combine(root, "session")) ? Path.GetDirectoryName(root) ?? root : root;
            var json = data != root && Directory.Exists(root) ? root : Path.Combine(data, "storage");
            return (root.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ? root : Path.Combine(data, "opencode.db"), json);
        }

        // ---------------- opencode.db: session_v2, session_message and session_part (as of OpenCode 2.6.4) ----------------
        readonly Dictionary<string, List<SessionInfo>> lastRead = new();

        List<SessionInfo> ListDb(string db)
        {
            // The database can sit beside the folder that was checked, so it's checked itself.
            if (!File.Exists(db) || Profiles.Refusal(db) != null) return new List<SessionInfo>();
            try
            {
                if (WinSqlite.QueryForeign(db, "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('session_v2', 'session_message', 'session_part')").Count < 3)
                    throw new Exception("This version of OpenCode keeps its chats in a way SkreetOs can't read yet.");
                var list = WinSqlite.QueryForeign(db, """
                    SELECT s.id, s.parent_id, s.directory, s.title, s.model, s.tokens_input + s.tokens_output AS tokens, s.time_created, s.time_updated,
                           (SELECT count(*) FROM session_message m WHERE m.session_id = s.id AND m.type IN ('user', 'assistant')) AS messages
                    FROM session_v2 s
                    """).Select(r =>
                {
                    var s = NewSession(db);
                    s.Id = r["id"]; s.ParentId = r["parent_id"]; s.Kind = s.ParentId != null ? "subagent" : "chat"; s.AgentType = s.ParentId != null ? "subagent" : null;
                    s.Title = Titled(r["title"]); s.Project = r["directory"]?.Replace('/', Path.DirectorySeparatorChar) ?? "";
                    s.Model = Parsed(r["model"], ModelOf) ?? "";
                    s.Started = Util.FromMs(Long(r["time_created"])); s.Updated = Util.FromMs(Long(r["time_updated"])) ?? default;
                    s.Messages = (int)Long(r["messages"]); s.Tokens = Long(r["tokens"]);
                    return s;
                }).ToList();
                lock (lastRead) lastRead[db] = list;
                return list;
            }
            catch (Exception ex) when (ex.Message.Contains("locked", StringComparison.OrdinalIgnoreCase))
            {
                // OpenCode is busy writing: what was there a moment ago, until the next look.
                lock (lastRead) if (lastRead.TryGetValue(db, out var before)) return before;
                throw new Exception("OpenCode is using its database right now. SkreetOs tries again by itself.");
            }
        }

        static List<ChatMessage> GetDb(string db, string id)
        {
            if (Profiles.Refusal(db) is string why) throw new ProfileException(why);
            var session = WinSqlite.Quote(id);
            var parts = WinSqlite.QueryForeign(db, "SELECT message_id, data FROM session_part WHERE session_id = " + session + " ORDER BY message_id, ordinal").ToLookup(r => r["message_id"], r => r["data"]);
            var list = new List<ChatMessage>();
            foreach (var row in WinSqlite.QueryForeign(db, "SELECT id, type, time_created, data FROM session_message WHERE session_id = " + session + " AND type IN ('user', 'assistant') ORDER BY seq"))
            {
                var user = row["type"] == "user";
                var texts = new List<string>(); var tools = new List<ToolCall>();
                void Part(JsonElement p)
                {
                    if (Util.Str(p, "type") == "text" && !Util.Bool(p, "synthetic") && !string.IsNullOrWhiteSpace(Util.Str(p, "text"))) texts.Add(Util.Str(p, "text"));
                    else if (Util.Str(p, "type") == "tool")
                        tools.Add(new ToolCall { Name = Util.Str(p, "name") ?? "", Input = Util.Has(p, "state", out var st) && Util.Has(st, "input", out var i) ? Util.Brief(i) : "" });
                }
                var model = Parsed(row["data"], m =>
                {
                    if (!string.IsNullOrWhiteSpace(Util.Str(m, "text"))) texts.Add(Util.Str(m, "text"));
                    if (!parts.Contains(row["id"]) && Util.Has(m, "content", out var content) && content.ValueKind == JsonValueKind.Array)
                        foreach (var p in content.EnumerateArray()) Part(p);
                    if (Util.Has(m, "error", out var e) && Util.Str(e, "message") is string failed) texts.Add("OpenCode reported an error: " + failed);
                    return Util.Has(m, "model", out var used) ? ModelOf(used) : null;
                });
                foreach (var data in parts[row["id"]]) Parsed(data, p => { Part(p); return ""; });
                var text = string.Join("\n\n", texts);
                if (user) text = ContextStore.StripInjected(text);
                if (text == "" && tools.Count == 0) continue;
                list.Add(new ChatMessage { Role = user ? "user" : "assistant", Text = Util.Clip(text), Tools = tools, Ts = Util.FromMs(Long(row["time_created"])), Model = model ?? "", Speaker = "OpenCode" });
            }
            return list;
        }

        static long Long(string s) => long.TryParse(s, out var n) ? n : 0;
        static string ModelOf(JsonElement m) => Util.Str(m, "providerID") is string provider && Util.Str(m, "id") is string model ? provider + "/" + model : null;
        static string Titled(string title) => ContextStore.StripInjected(title) is string t && t.Trim() != "" ? t : "(untitled)";

        // One damaged row doesn't take the rest of the chat with it.
        static string Parsed(string json, Func<JsonElement, string> read)
        {
            try { using var d = JsonDocument.Parse(json ?? ""); return read(d.RootElement); }
            catch (JsonException) { return null; }
        }

        public override List<SessionInfo> List(string root)
        {
            var (db, json) = Where(root);
            var list = ListDb(db);
            var have = list.Select(s => s.Id).ToHashSet();
            if (Directory.Exists(json) && Profiles.Refusal(json) == null) list = list.Concat(ListJson(json).Where(s => !have.Contains(s.Id))).ToList();
            return list;
        }

        public override List<ChatMessage> Get(string root, SessionInfo s) =>
            (s.FilePath ?? "").EndsWith(".db", StringComparison.OrdinalIgnoreCase) ? GetDb(s.FilePath, s.Id) : GetJson(Where(root).Json, s);

        // ---------------- the JSON files ----------------

        static List<JsonElement> ReadDir(string dir)
        {
            var list = new List<JsonElement>();
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
            {
                try { using var d = JsonDocument.Parse(Util.ReadShared(f)); list.Add(d.RootElement.Clone()); } catch { }
            }
            return list;
        }

        static long TimeOf(JsonElement e, string which) => Util.Has(e, "time", out var t) ? Util.Num(t, which) : 0;

        List<SessionInfo> ListJson(string root)
        {
            var list = new List<SessionInfo>();
            foreach (var f in Util.Files(Path.Combine(root, "session"), "*.json", 2))
            {
                try
                {
                    list.Add(Cached(f, fi =>
                    {
                        using var d = JsonDocument.Parse(Util.ReadShared(f));
                        var e = d.RootElement;
                        var id = Util.Str(e, "id") ?? Path.GetFileNameWithoutExtension(f);
                        var msgs = ReadDir(Path.Combine(root, "message", id));
                        var last = msgs.LastOrDefault(m => Util.Str(m, "modelID") != null);
                        long tokens = 0;
                        foreach (var m in msgs) if (Util.Has(m, "tokens", out var t)) tokens += Util.Num(t, "input") + Util.Num(t, "output");
                        var parent = Util.Str(e, "parentID");
                        var s = NewSession(f);
                        s.Id = id; s.Kind = parent != null ? "subagent" : "chat"; s.ParentId = parent; s.AgentType = parent != null ? "subagent" : null;
                        s.Title = Titled(Util.Str(e, "title")); s.Project = Util.Str(e, "directory") ?? "";
                        s.Model = last.ValueKind == JsonValueKind.Object ? (Util.Str(last, "providerID") + "/" + Util.Str(last, "modelID")) : "";
                        s.Started = Util.FromMs(TimeOf(e, "created"));
                        s.Updated = Util.FromMs(TimeOf(e, "updated")) ?? fi.LastWriteTimeUtc;
                        s.Messages = msgs.Count; s.Tokens = tokens;
                        return s;
                    }));
                }
                catch { }
            }
            return list;
        }

        static List<ChatMessage> GetJson(string root, SessionInfo s)
        {
            var outList = new List<ChatMessage>();
            foreach (var m in ReadDir(Path.Combine(root, "message", s.Id)).OrderBy(m => TimeOf(m, "created")))
            {
                var parts = ReadDir(Path.Combine(root, "part", Util.Str(m, "id") ?? "_"));
                var text = string.Join("\n\n", parts.Where(p => Util.Str(p, "type") == "text" && !Util.Bool(p, "synthetic")).Select(p => Util.Str(p, "text")));
                var tools = parts.Where(p => Util.Str(p, "type") == "tool").Select(p => new ToolCall
                {
                    Name = Util.Str(p, "tool"),
                    Input = Util.Has(p, "state", out var st) && Util.Has(st, "input", out var inp) ? Util.Brief(inp) : ""
                }).ToList();
                if (Util.Str(m, "role") == "user") text = ContextStore.StripInjected(text);
                if (text == "" && tools.Count == 0) continue;
                outList.Add(new ChatMessage
                {
                    Role = Util.Str(m, "role") == "user" ? "user" : "assistant", Text = Util.Clip(text), Tools = tools,
                    Ts = Util.FromMs(TimeOf(m, "created")), Model = Util.Str(m, "modelID") ?? "", Speaker = "OpenCode"
                });
            }
            return outList;
        }
    }

    // ---------------- Gemini CLI ----------------
    public class GeminiSource : Source
    {
        public override string Id => "gemini";
        public override string Name => "Gemini CLI";
        public override string Vendor => "Google";
        public override string Note => "Gemini CLI chat sessions saved under .gemini\\tmp.";
        public override string DefaultPath => Path.Combine(Accounts.Gemini, "tmp");

        static string Text(JsonElement c)
        {
            if (c.ValueKind == JsonValueKind.String) return c.GetString();
            if (c.ValueKind == JsonValueKind.Array) return string.Concat(c.EnumerateArray().Select(x => Util.Str(x, "text") ?? ""));
            return "";
        }

        static IEnumerable<JsonElement> Messages(JsonElement root) =>
            Util.Has(root, "messages", out var ms) && ms.ValueKind == JsonValueKind.Array ? ms.EnumerateArray() : Enumerable.Empty<JsonElement>();

        public override List<SessionInfo> List(string root)
        {
            var list = new List<SessionInfo>();
            foreach (var f in Util.Files(root, "*.json", 3).Where(f => f.Contains(Path.DirectorySeparatorChar + "chats" + Path.DirectorySeparatorChar)))
            {
                try
                {
                    list.Add(Cached(f, fi =>
                    {
                        using var d = JsonDocument.Parse(Util.ReadShared(f));
                        var e = d.RootElement;
                        var ms = Messages(e).ToList();
                        var firstUser = ms.FirstOrDefault(m => Util.Str(m, "type") == "user");
                        var lastModel = ms.LastOrDefault(m => Util.Str(m, "model") != null);
                        long tokens = 0;
                        foreach (var m in ms) if (Util.Has(m, "tokens", out var t)) tokens += Util.Num(t, "total");
                        var s = NewSession(f);
                        s.Id = Util.Str(e, "sessionId") ?? Path.GetFileNameWithoutExtension(f);
                        s.Title = firstUser.ValueKind == JsonValueKind.Object && Util.Has(firstUser, "content", out var c) ? Util.OneLine(ContextStore.StripInjected(Text(c))) : "";
                        if (s.Title == "") s.Title = "(no messages yet)";
                        var ph = Util.Str(e, "projectHash");
                        s.Project = ph != null ? "project " + ph.Substring(0, Math.Min(8, ph.Length)) : "";
                        s.Model = lastModel.ValueKind == JsonValueKind.Object ? Util.Str(lastModel, "model") : "";
                        s.Started = Util.Date(Util.Str(e, "startTime"));
                        s.Updated = Util.Date(Util.Str(e, "lastUpdated")) ?? fi.LastWriteTimeUtc;
                        s.Messages = ms.Count(m => Util.Str(m, "type") == "user" || Util.Str(m, "type") == "gemini");
                        s.Tokens = tokens;
                        return s;
                    }));
                }
                catch { }
            }
            return list;
        }

        public override List<ChatMessage> Get(string root, SessionInfo s)
        {
            using var d = JsonDocument.Parse(Util.ReadShared(s.FilePath));
            var outList = new List<ChatMessage>();
            foreach (var m in Messages(d.RootElement))
            {
                var t = Util.Str(m, "type");
                if (t != "user" && t != "gemini") continue;
                var tools = new List<ToolCall>();
                if (Util.Has(m, "toolCalls", out var tc) && tc.ValueKind == JsonValueKind.Array)
                    foreach (var x in tc.EnumerateArray())
                        tools.Add(new ToolCall { Name = Util.Str(x, "name"), Input = Util.Has(x, "args", out var a) ? Util.Brief(a) : "" });
                outList.Add(new ChatMessage
                {
                    Role = t == "user" ? "user" : "assistant", Text = Util.Clip(Util.Has(m, "content", out var c) ? ContextStore.StripInjected(Text(c)) : ""),
                    Tools = tools, Ts = Util.Date(Util.Str(m, "timestamp")), Model = Util.Str(m, "model") ?? "", Speaker = "Gemini"
                });
            }
            return outList;
        }
    }

    // ---------------- ECC databases ----------------
    public class EccSource : Source
    {
        public override string Id => "ecc";
        public override string Name => "ECC";
        public override string Vendor => "Everything Claude Code";
        public override string Note => "Sessions and work items from ECC's own databases, if you install ECC or ECC2 later.";
        public override string DefaultPath => Accounts.Claude;

        public static (string name, string path)[] Dbs(string root) => new[]
        {
            ("ECC2 sessions (ecc2.db)", Path.Combine(root, "ecc2.db")),
            ("ECC state store (ecc\\state.db)", Path.Combine(root, "ecc", "state.db"))
        };

        public override bool Detect(string root) => Dbs(root).Any(d => File.Exists(d.path));

        static string Pick(Dictionary<string, string> r, params string[] keys)
        {
            foreach (var k in keys) if (r.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v)) return v;
            return null;
        }

        public override List<SessionInfo> List(string root)
        {
            var file = Dbs(root)[0].path;
            var list = new List<SessionInfo>();
            if (!File.Exists(file)) return list;
            List<Dictionary<string, string>> rows;
            try { rows = WinSqlite.Query(file, "SELECT * FROM sessions ORDER BY rowid DESC LIMIT 300"); } catch { return list; }
            foreach (var r in rows)
            {
                var s = NewSession(file);
                s.Id = Pick(r, "id") ?? "";
                s.AgentType = Pick(r, "agent_type", "agent");
                s.Title = Util.OneLine(Pick(r, "task", "title", "name", "id") ?? "(session)");
                s.Project = Pick(r, "working_dir", "worktree_path", "repo_root") ?? "";
                s.Branch = Pick(r, "branch", "worktree_branch") ?? "";
                s.Model = Pick(r, "model", "agent_type") ?? "";
                s.Started = Util.Date(Pick(r, "created_at", "started_at"));
                s.Updated = Util.Date(Pick(r, "updated_at", "created_at")) ?? File.GetLastWriteTimeUtc(file);
                s.Tokens = long.TryParse(Pick(r, "tokens_used", "total_tokens"), out var t) ? t : 0;
                s.Origin = Pick(r, "state", "status") ?? "";
                list.Add(s);
            }
            return list;
        }

        public override List<ChatMessage> Get(string root, SessionInfo s)
        {
            var outList = new List<ChatMessage>();
            try
            {
                var row = WinSqlite.Query(s.FilePath, "SELECT * FROM sessions WHERE id = " + WinSqlite.Quote(s.Id)).FirstOrDefault();
                if (row != null)
                    outList.Add(new ChatMessage { Role = "assistant", Speaker = "ECC", Text = "Session record\n\n" + string.Join("\n", row.Select(kv => kv.Key + ": " + kv.Value)) });
                var lines = WinSqlite.Query(s.FilePath, "SELECT * FROM session_output WHERE session_id = " + WinSqlite.Quote(s.Id) + " ORDER BY rowid LIMIT 2000");
                if (lines.Count > 0)
                    outList.Add(new ChatMessage { Role = "assistant", Speaker = "ECC output", Text = Util.Clip(string.Join("\n", lines.Select(l => Pick(l, "line", "content") ?? string.Join(" | ", l.Values)))) });
            }
            catch (Exception e) { outList.Add(new ChatMessage { Role = "assistant", Speaker = "ECC", Text = "Could not read: " + e.Message }); }
            return outList;
        }

        public List<EccDatabase> Overview(string root)
        {
            var result = new List<EccDatabase>();
            foreach (var (name, path) in Dbs(root))
            {
                var db = new EccDatabase { Name = name, Path = path, Exists = File.Exists(path) };
                result.Add(db);
                if (!db.Exists) continue;
                try
                {
                    foreach (var t in WinSqlite.Query(path, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name"))
                    {
                        var tn = t["name"];
                        var count = int.TryParse(WinSqlite.Query(path, "SELECT COUNT(*) AS n FROM " + WinSqlite.QuoteName(tn))[0]["n"], out var n) ? n : 0;
                        var rows = WinSqlite.Query(path, "SELECT * FROM " + WinSqlite.QuoteName(tn) + " ORDER BY rowid DESC LIMIT 50");
                        var dt = new System.Data.DataTable(tn);
                        if (rows.Count > 0)
                        {
                            foreach (var col in rows[0].Keys) dt.Columns.Add(col);
                            foreach (var r in rows) dt.Rows.Add(r.Values.Select(v => (object)Util.OneLine(v ?? "", 200)).ToArray());
                        }
                        db.Tables.Add(new EccTable { Name = tn, Count = count, Rows = dt });
                    }
                }
                catch (Exception e) { db.Error = e.Message; }
            }
            return result;
        }
    }

    // ---------------- scanning ----------------
    public static class Scanner
    {
        public static readonly List<Source> Sources = new List<Source>
        {
            new ClaudeSource(), new CodexSource(), new OpenCodeSource(), new GeminiSource(), new EccSource()
        };

        public static Source ById(string id) => Sources.FirstOrDefault(s => s.Id == id);

        public static string RootOf(AppConfig cfg, Source s)
        {
            var custom = cfg.For(s.Id).Path;
            return string.IsNullOrWhiteSpace(custom) ? s.DefaultPath : Environment.ExpandEnvironmentVariables(custom.Trim());
        }

        public static ScanResult Scan(AppConfig cfg)
        {
            var result = new ScanResult { At = DateTime.Now };
            foreach (var s in Sources)
            {
                var root = RootOf(cfg, s);
                var st = new SourceStatus { Id = s.Id, Name = s.Name, Vendor = s.Vendor, Note = s.Note, Enabled = cfg.For(s.Id).Enabled, Path = root };
                // A folder you set yourself may lead into the other profile: say so and read nothing.
                st.Error = Profiles.Refusal(root, orAbove: true);
                if (st.Error == null) try { st.Detected = s.Detect(root); } catch { }
                if (st.Enabled && st.Detected)
                {
                    try
                    {
                        var mine = s.List(root);
                        result.Sessions.AddRange(mine);
                        st.Chats = mine.Count(x => x.Kind == "chat");
                        st.Subagents = mine.Count(x => x.Kind == "subagent");
                        st.ActiveCount = mine.Count(x => x.Active);
                        st.Tokens = mine.Sum(x => x.Tokens);
                        st.LastActivity = mine.Count > 0 ? mine.Max(x => x.Updated) : (DateTime?)null;
                    }
                    catch (Exception e) { st.Error = e.Message; }
                }
                result.Statuses.Add(st);
            }
            result.Sessions = result.Sessions.OrderByDescending(x => x.Updated).ToList();
            return result;
        }

        internal static Dictionary<string, string> FrontMatter(string text)
        {
            var d = new Dictionary<string, string>();
            var m = Regex.Match(text, @"^---\r?\n([\s\S]*?)\r?\n---");
            if (!m.Success) return d;
            foreach (var line in m.Groups[1].Value.Split('\n'))
            {
                var mm = Regex.Match(line.TrimEnd('\r'), @"^([A-Za-z_-]+):\s*(.*)$");
                if (!mm.Success) continue;
                var key = mm.Groups[1].Value;
                var value = mm.Groups[2].Value;
                d[key] = value.Trim('"', '\'');
                // The agent editor uses JSON strings as YAML double-quoted scalars.
                if (key == "description" && value.StartsWith('"') && value.EndsWith('"'))
                {
                    try { d[key] = JsonSerializer.Deserialize<string>(value); }
                    catch (JsonException) { /* Keep the plain value for YAML-only escapes. */ }
                }
            }
            return d;
        }

        public static List<AgentDefinition> AgentDefinitions(AppConfig cfg, string home = null)
        {
            var defs = new List<AgentDefinition>();
            // Personal agent files can be created before connecting session discovery.
            foreach (var p in InstalledPlugins.Claude(home == null ? Accounts.Claude : Path.Combine(home, ".claude"), "agents"))
            {
                if (p.where != "Claude Code (yours)" && !cfg.For("claude").Enabled) continue;
                foreach (var f in Util.Files(p.dir, "*.md", p.depth))
                {
                    try
                    {
                        var fm = FrontMatter(Util.ReadShared(f));
                        if (!fm.ContainsKey("name") && !fm.ContainsKey("description")) continue;
                        defs.Add(new AgentDefinition
                        {
                            Name = fm.TryGetValue("name", out var n) ? n : Path.GetFileNameWithoutExtension(f),
                            Description = Util.OneLine(fm.TryGetValue("description", out var ds) ? ds : "", 220),
                            Model = fm.TryGetValue("model", out var mo) ? mo : "",
                            Where = p.where, FilePath = f
                        });
                    }
                    catch { }
                }
            }
            foreach (var f in Util.Files(home == null ? AgentProfiles.Folder("codex") : AgentProfiles.Folder(home, "codex"), "*.*", 2))
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".md" or ".toml")) continue;
                try
                {
                    var fields = ext == ".toml" ? AgentProfiles.CodexMetadata(Util.ReadShared(f)) : new();
                    defs.Add(new AgentDefinition
                    {
                        Name = fields.GetValueOrDefault("name", Path.GetFileNameWithoutExtension(f)),
                        Description = fields.GetValueOrDefault("description", ""),
                        Model = fields.GetValueOrDefault("model", ""),
                        Where = "Codex", FilePath = f
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return defs.GroupBy(d => d.Where + "|" + d.Name).Select(g => g.First()).OrderBy(d => d.Where).ThenBy(d => d.Name).ToList();
        }

        public static List<AgentDefinition> SkillDefinitions(AppConfig cfg)
        {
            var defs = new List<AgentDefinition>();
            void Add(string root, int depth, Func<string, string> where)
            {
                foreach (var f in Util.Files(root, "SKILL.md", depth))
                {
                    try
                    {
                        var fm = FrontMatter(Util.ReadShared(f));
                        defs.Add(new AgentDefinition
                        {
                            Name = fm.TryGetValue("name", out var n) ? n : Path.GetFileName(Path.GetDirectoryName(f)),
                            Description = Util.OneLine(fm.TryGetValue("description", out var ds) ? ds : "", 220),
                            Model = "", Where = where(f), FilePath = f
                        });
                    }
                    catch { }
                }
            }
            if (cfg.For("claude").Enabled)
            {
                foreach (var p in InstalledPlugins.Claude(Accounts.Claude, "skills")) Add(p.dir, p.depth, _ => p.where);
            }
            if (cfg.For("codex").Enabled) Add(Path.Combine(Accounts.Codex, "skills"), 3, f => "Codex");
            return defs.GroupBy(d => d.Where + "|" + d.Name).Select(g => g.First()).OrderBy(d => d.Where).ThenBy(d => d.Name).ToList();
        }
    }
}
