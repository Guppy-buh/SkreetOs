using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SkreetOs
{
    // One conversation with one CLI. Each message runs the CLI once in "print" mode;
    // follow-up messages resume the same CLI session by its id, so the CLI keeps the context.
    public class ChatSession
    {
        public string Tool { get; set; }                 // a provider id (Providers.cs): "claude", "codex", "gemini", "opencode"
        public string AgentName { get; set; }            // Claude agent name or Codex delegation target
        public string SessionId { get; set; }            // set after the first reply
        public ObservableCollection<ChatMessage> Messages { get; } = new ObservableCollection<ChatMessage>();
        public double CostUsd { get; set; }
        public long TokensIn { get; set; }
        public long TokensOut { get; set; }
        public long ContextTokens { get; set; }          // context held at the latest model call this run (Claude, OpenCode; 0 = unknown)
        internal Action<string> PendingAlert;            // where permission refusals are reported during a turn
        // The latest turn's refusals: Rule is a Claude --allowedTools rule for exactly that call, What says what it wanted.
        internal List<(string Rule, string What)> Denials = new();
        internal StringBuilder PendingText = new();      // streamed reply text not yet shown (Gemini sends it in pieces)
        internal string PendingModel;                    // the model the CLI said it is using this turn

        // Live progress for the status bar. Written from the CLI reader thread; lists are replaced, never changed in place.
        public string Activity { get; set; }             // what it is doing now, e.g. "Reading App.xaml" (null = not working)
        public DateTime? TurnStarted { get; set; }       // when the current turn began (null = idle)
        public List<PlanStep> Plan { get; set; } = new(); // the agent's own to-do list for the latest turn
    }

    public record PlanStep(string Text, string Status);  // Status: pending · in_progress · completed

    public class TurnOptions
    {
        public string Folder { get; set; }
        public string Permission { get; set; }   // Claude: manual/plan/acceptEdits/auto · Codex: read-only/workspace-write · OpenCode: read-only/edit/full
        public string Model { get; set; }        // null or "" = the CLI's default
        public bool Fork { get; set; }           // continue a copy of SessionId instead of the original
        public string Effort { get; set; }       // null = the CLI's default · Claude --effort · Codex model_reasoning_effort
        public List<string> AddDirs { get; set; } = new();  // more folders the agent may use (--add-dir, both CLIs)
        public List<string> Images { get; set; } = new();   // images attached to this prompt (Codex -i, OpenCode --file)
        public string Context { get; set; }      // your saved facts (ContextStore.cs); null or "" = none
        public bool Unattended { get; set; }
        public List<string> AllowTools { get; set; } = new();  // Claude: calls you approved from an alert (--allowedTools)
        public string HookToken { get; set; }    // Claude: this turn's status-hook token (StatusPipe.cs); null = no hooks
    }

    public static class ChatRunner
    {
        public const string DefaultCodexModel = "gpt-6.3-astra";
        public const string DefaultCodexEffort = "medium";
        public const string DefaultClaudeModel = "claude-opus-5-5";   // Personal's; Work leaves Claude to Claude Code's own default
        public const string DefaultClaudeEffort = "medium";
        static readonly Regex SafeModel = new Regex(@"^[A-Za-z0-9._:\-\[\]/]{1,80}$");

        static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static readonly Regex SafeId = new Regex(@"^[0-9a-zA-Z][0-9a-zA-Z_-]{7,79}$");
        static readonly Regex SafeEffort = new Regex(@"^[a-z]{2,16}$");
        static readonly Regex SafeAgent = new Regex(@"\A[A-Za-z0-9_][A-Za-z0-9._:-]{0,159}\z");

        static string OnPath(string exe)
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try { var p = Path.Combine(dir.Trim().Trim('"'), exe); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }

        // Claude Code's CLI: the native claude.exe (~/.local/bin, then PATH), else npm's claude.cmd (PATH, then
        // %APPDATA%\npm). A .cmd is started through CliLauncher.Prepare, which runs its target directly. Linux: claude.
        public static string ClaudeExe()
        {
            if (!OperatingSystem.IsWindows()) return CliLauncher.Find("claude");
            var local = Path.Combine(Home, ".local", "bin", "claude.exe");
            return File.Exists(local) ? local : OnPath("claude.exe") ?? CliLauncher.Find("claude");
        }

        // The npm-installed Codex CLI is a node script; run it with node.exe directly (no cmd.exe shim). Found in
        // %APPDATA%\npm, else through a codex.cmd shim on PATH (another npm prefix).
        public static string CodexScript()
        {
            if (!OperatingSystem.IsWindows()) return CliLauncher.UnixCommand(CliLauncher.Find("codex")).Script;   // null when it's a native program
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "@openai", "codex", "bin", "codex.js");
            return File.Exists(p) ? p : CliLauncher.NpmScript("codex");
        }

        // True when a Codex config.toml that applies here sets developer_instructions anywhere (top level or a profile):
        // ~/.codex/config.toml, or a project's .codex/config.toml in the working folder or any folder above it.
        internal static bool CodexHasOwnDeveloperInstructions(string folder)
        {
            try
            {
                var files = new List<string> { Path.Combine(Accounts.Codex, "config.toml") };
                for (var d = string.IsNullOrEmpty(folder) ? null : new DirectoryInfo(folder); d != null; d = d.Parent)
                    if (Profiles.Current != Profile.Work || !string.Equals(Platform.TrimEnd(d.FullName), Platform.TrimEnd(Platform.Home), Platform.PathComparison))   // Work: ~/.codex is Personal's
                        files.Add(Path.Combine(d.FullName, ".codex", "config.toml"));
                return files.Distinct(StringComparer.OrdinalIgnoreCase)
                            .Any(toml => File.Exists(toml) && File.ReadLines(toml).Any(l => Regex.IsMatch(l, @"^\s*developer_instructions\s*=")));
            }
            catch { return true; } // can't tell: don't risk replacing yours
        }

        // A TOML basic string: quotes, backslashes and control characters escaped, so -c parses it as text.
        internal static string TomlString(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == 0x7F) sb.Append("\\u").Append(((int)c).ToString("X4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        // null = ready to run; otherwise what's missing.
        public static string Availability(string tool) =>
            Providers.Get(tool) is ChatProvider p ? p.Availability() : "Unknown framework: " + tool;

        internal static bool IsSessionId(string id) => !string.IsNullOrEmpty(id) && SafeId.IsMatch(id);
        internal static bool IsAgentId(string id) => !string.IsNullOrEmpty(id) && SafeAgent.IsMatch(id);
        internal static bool IsModelId(string id) => !string.IsNullOrEmpty(id) && SafeModel.IsMatch(id);

        internal static (ProcessStartInfo StartInfo, string Prompt, string Speaker) PrepareTurn(ChatSession chat, string prompt, TurnOptions o)
        {
            var provider = Providers.Get(chat.Tool) ?? throw new ArgumentException("Unknown framework: " + chat.Tool);
            Profiles.Required();
            foreach (var dir in (o.AddDirs ?? new List<string>()).Append(o.Folder)) Profiles.CheckAgentFolder(dir);
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = Util.Utf8NoBom,
                WorkingDirectory = Directory.Exists(o.Folder ?? "") ? o.Folder : Platform.StartFolder
            };
            psi.Environment["NO_COLOR"] = "1";
            var plan = new TurnPlan
            {
                Chat = chat, Options = o, Prompt = prompt, Speaker = provider.Speaker,
                Resume = IsSessionId(chat.SessionId) ? chat.SessionId : null,
                Model = !string.IsNullOrWhiteSpace(o.Model) && provider.AcceptsModel(o.Model.Trim()) ? o.Model.Trim() : null,
                Effort = !string.IsNullOrWhiteSpace(o.Effort) && SafeEffort.IsMatch(o.Effort.Trim()) ? o.Effort.Trim() : null,
                Dirs = (o.AddDirs ?? new List<string>()).Where(d => Path.IsPathFullyQualified(d ?? "") && Directory.Exists(d)).ToList(),
                Context = AgentRules.With(o.Context)   // SecretWarning.cs: every agent gets the rule about secrets
            };
            provider.Build(psi, plan);
            return (psi, plan.Prompt, plan.Speaker);
        }

        // Runs one turn. Calls onMessage for each message as it arrives (on a background thread).
        public static async Task<int> RunTurn(ChatSession chat, string prompt, TurnOptions o,
                                              Action<ChatMessage> onMessage, Action<string, string> onActivity, Action<string> onAlert, Action<Process> registerProcess,
                                              Func<bool> wasStopped = null, Action onLine = null)
        {
            var provider = Providers.Get(chat.Tool) ?? throw new ArgumentException("Unknown framework: " + chat.Tool);
            var prepared = PrepareTurn(chat, prompt, o);
            // SkreetOs's hook failed its integrity check (HookGuard.cs): this turn runs without it, so say why.
            if (o.HookToken != null && chat.Tool == "claude" && HookGuard.Problem is string hookProblem)
                onMessage(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = hookProblem + " Without it, Claude refuses actions that need your permission.", Ts = DateTime.UtcNow });
            prompt = prepared.Prompt;
            var speaker = prepared.Speaker;
            chat.PendingAlert = onAlert;
            chat.Denials = new();

            var stderr = new StringBuilder();
            var commands = new TurnActivity(onActivity);
            bool gotReply = false;
            CliLauncher.Prepare(prepared.StartInfo);   // an npm .cmd shim (claude.cmd) runs its target directly
            using var p = new Process { StartInfo = prepared.StartInfo, EnableRaisingEvents = true };

            void Emit(ChatMessage m) { m.Speaker ??= speaker; gotReply = true; onMessage(m); }

            p.OutputDataReceived += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(e.Data); } catch { return; } // warnings and other non-JSON lines
                using (doc)
                {
                    try
                    {
                        provider.Handle(doc.RootElement, chat, Emit, commands);
                        onLine?.Invoke();   // a status reading: the CLI is alive and talking (RunTracker)
                    }
                    catch { }
                }
            };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };

            chat.Plan = new List<PlanStep>();
            chat.Activity = "Starting";
            chat.TurnStarted = DateTime.UtcNow;
            p.Exited += (_, _) => { chat.Activity = null; chat.TurnStarted = null; };
            p.Start();
            registerProcess(p);
            if (chat.Tool == "codex" && !o.Unattended)
            {
                p.BeginErrorReadLine();
                try
                {
                    return await Task.Run(() => new CodexServer(chat, o, Emit, commands, onLine)
                        .Run(p.StandardOutput, p.StandardInput, prompt, p.StartInfo.WorkingDirectory));
                }
                catch (Exception ex)
                {
                    if (wasStopped?.Invoke() != true)
                    {
                        string diagnostic;
                        lock (stderr) diagnostic = string.Join("\n", stderr.ToString().Split('\n').TakeLast(4));
                        Emit(new ChatMessage { Speaker = "SkreetOs", Role = "assistant", Text = "Codex App Server: " + ex.Message + "\n" + diagnostic, CopyAs = "Codex App Server stopped with an error." });
                    }
                    return 1;
                }
                finally
                {
                    try { p.StandardInput.Close(); } catch { }
                    await Task.WhenAny(p.WaitForExitAsync(), Task.Delay(2500));
                    if (!p.HasExited)
                        try { p.Kill(true); } catch (InvalidOperationException) { }
                    await p.WaitForExitAsync();
                    commands.Clear();
                    chat.Activity = null; chat.TurnStarted = null;
                }
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            // The prompt goes in on stdin, so nothing you type is ever parsed as a command-line argument.
            try
            {
                using var input = p.StandardInput;
                await input.WriteAsync(prompt);
            }
            catch (IOException) when (wasStopped?.Invoke() == true) { }
            finally
            {
                // Even an interrupt during input must finish before the next turn resumes this session.
                await p.WaitForExitAsync();
                try { provider.Finish(chat, Emit); } catch { }
                commands.Clear();
                chat.Activity = null; chat.TurnStarted = null;
            }

            if (p.ExitCode != 0 && !gotReply && wasStopped?.Invoke() != true)
            {
                string err; lock (stderr) err = stderr.ToString();
                var lines = err.Split('\n').Select(l => l.TrimEnd()).Where(l => l != "" && !l.Contains(" WARN ") && !l.StartsWith("Reading prompt")).TakeLast(12);
                onMessage(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = $"{speaker} stopped (exit code {p.ExitCode}).\n" + string.Join("\n", lines), CopyAs = $"{speaker} stopped (exit code {p.ExitCode})." });
            }
            return p.ExitCode;
        }

        // Active tools take precedence. Keep the last detail readable between short operations.
        internal sealed class TurnActivity(Action<string, string> changed)
        {
            readonly List<(string Id, string Detail)> active = new();
            (string Label, string Detail) latest;

            public void Report(string label, string detail)
            {
                if (string.IsNullOrWhiteSpace(detail)) return;
                latest = (label, detail);
                Refresh();
            }

            public void Start(string id, string detail)
            {
                if (string.IsNullOrWhiteSpace(detail)) return;
                active.RemoveAll(a => a.Id == id);
                active.Add((id, detail));
                Refresh();
            }

            public void Finish(string id, string detail = null, string label = "Last tool")
            {
                var index = active.FindIndex(a => a.Id == id);
                if (index >= 0)
                {
                    if (string.IsNullOrWhiteSpace(detail)) detail = active[index].Detail;
                    active.RemoveAt(index);
                }
                if (!string.IsNullOrWhiteSpace(detail)) Report(label, detail);
            }

            public void Clear()
            {
                active.Clear();
                latest = default;
                Refresh();
            }

            void Refresh()
            {
                if (active.Count == 0) changed(latest.Label, latest.Detail);
                else changed("Running", string.Join("\n\n", active.Select(a => a.Detail)));
            }
        }

        static string ToolDetail(string name, JsonElement input)
        {
            string Field(string key) => Util.Str(input, key);
            var command = Field("command") ?? Field("cmd");
            if (command != null)
                return (Field("description") is string desc ? desc + "\n" : "") + command;
            var target = Field("file_path") ?? Field("notebook_path") ?? Field("path") ?? Field("url");
            var action = Field("pattern") ?? Field("query") ?? Field("description") ?? Field("skill") ?? Field("spreadsheetId");
            return string.Join(" · ", new[] { name, action, target, Field("range") }.Where(v => !string.IsNullOrWhiteSpace(v)));
        }

        internal static void HandleClaude(JsonElement r, ChatSession chat, Action<ChatMessage> emit, TurnActivity commands)
        {
            var type = Util.Str(r, "type");
            if (type == "rate_limit_event" && Util.Has(r, "rate_limit_info", out var rate))
                PlanUsage.Claude(rate, DateTime.UtcNow);
            if (Util.Str(r, "session_id") is string sid && SafeId.IsMatch(sid)) chat.SessionId = sid;
            if (type == "assistant" && Util.Has(r, "message", out var msg))
            {
                var model = Util.Str(msg, "model") ?? "";
                // Only the main conversation's calls count; subagent calls carry a parent_tool_use_id.
                if (Util.Str(r, "parent_tool_use_id") == null && Util.Has(msg, "usage", out var mu) && Util.ClaudeContext(mu) is var ctx && ctx > 0)
                    chat.ContextTokens = ctx;
                var texts = new List<string>(); var tools = new List<ToolCall>();
                if (Util.Has(msg, "content", out var content) && content.ValueKind == JsonValueKind.Array)
                    foreach (var c in content.EnumerateArray())
                    {
                        var ct = Util.Str(c, "type");
                        if (ct == "text" && Util.Str(c, "text") is string t && t.Trim() != "") texts.Add(t);
                        else if (ct == "tool_use")
                        {
                            var name = Util.Str(c, "name") ?? "";
                            var hasInput = Util.Has(c, "input", out var i);
                            tools.Add(new ToolCall { Name = name, Input = hasInput ? Util.Brief(i) : "" });
                            if (hasInput) TrackClaudePlan(chat, name, i);
                            commands.Start(Util.Str(c, "id"), ToolDetail(name, i));
                            // Subagent calls describe the subagent's work; the main agent's describe the turn.
                            if (Util.Str(r, "parent_tool_use_id") == null) chat.Activity = Describe(name, hasInput ? i : default);
                        }
                    }
                if (texts.Count > 0 || tools.Count > 0)
                    emit(new ChatMessage { Role = "assistant", Text = string.Join("\n\n", texts), Tools = tools, Ts = DateTime.UtcNow, Model = model });
                if (tools.Count == 0 && texts.Count > 0 && Util.Str(r, "parent_tool_use_id") == null) chat.Activity = "Writing";
                if (texts.Count > 0) commands.Report("Update", string.Join("\n\n", texts));
            }
            else if (type == "user" && Util.Has(r, "message", out var userMessage) &&
                     Util.Has(userMessage, "content", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var result in results.EnumerateArray())
                    if (Util.Str(result, "type") == "tool_result") commands.Finish(Util.Str(result, "tool_use_id"), label: Util.Bool(result, "is_error") ? "Tool failed" : "Last tool");
            }
            else if (type == "result" || Util.Has(r, "total_cost_usd", out _))
            {
                commands.Clear();
                if (Util.Has(r, "total_cost_usd", out var cost) && cost.TryGetDouble(out var usd)) chat.CostUsd += usd;
                if (Util.Has(r, "usage", out var u))
                {
                    chat.TokensIn += Util.Num(u, "input_tokens") + Util.Num(u, "cache_creation_input_tokens") + Util.Num(u, "cache_read_input_tokens");
                    chat.TokensOut += Util.Num(u, "output_tokens");
                }
                if (Util.Has(r, "permission_denials", out var denials) && denials.ValueKind == JsonValueKind.Array && denials.GetArrayLength() > 0)
                {
                    chat.Denials = denials.EnumerateArray().Select(d =>
                    {
                        var name = Util.Str(d, "tool_name") ?? "";
                        var input = Util.Has(d, "tool_input", out var ti) ? ti : default;
                        var command = input.ValueKind == JsonValueKind.Object ? Util.Str(input, "command") : null;
                        // A shell call is approved for that exact command only; anything else for that tool.
                        var rule = (name == "Bash" || name == "PowerShell") && !string.IsNullOrWhiteSpace(command) && !command.Contains('\n')
                            ? $"{name}({command.Trim()})" : name;
                        var what = (name == "Bash" || name == "PowerShell") && command != null
                            ? "Run: " + Util.OneLine(command, 160) : Describe(name, input);
                        return (rule, what);
                    }).Where(x => x.rule != "").Distinct().ToList();
                    chat.PendingAlert?.Invoke("Claude wants permission to: " + string.Join(" · ", chat.Denials.Select(x => x.What)));
                }
                if (Util.Bool(r, "is_error") && Util.Str(r, "result") is string err)
                    emit(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Claude reported an error: " + err });
            }
        }

        // A short "what it's doing" line for a Claude tool call, e.g. "Reading App.xaml".
        static string Describe(string name, JsonElement input)
        {
            string S(string key) => input.ValueKind == JsonValueKind.Object ? Util.Str(input, key) : null;
            string File(string key) => S(key) is string p && p != "" ? Path.GetFileName(p.TrimEnd('\\', '/')) : "a file";
            string Short(string s, int n = 40) => Util.OneLine(s ?? "", n);
            return name switch
            {
                "Read" => "Reading " + File("file_path"),
                "Edit" or "MultiEdit" => "Editing " + File("file_path"),
                "NotebookEdit" => "Editing " + File("notebook_path"),
                "Write" => "Writing " + File("file_path"),
                "Bash" or "PowerShell" => "Running " + Short(S("description") ?? S("command")),
                "Grep" => "Searching for " + Short(S("pattern"), 30),
                "Glob" => "Finding " + Short(S("pattern"), 30),
                "WebFetch" => Uri.TryCreate(S("url") ?? "", UriKind.Absolute, out var u) ? "Reading " + u.Host : "Reading a web page",
                "WebSearch" => "Searching the web: " + Short(S("query"), 30),
                "Task" or "Agent" => "Running agent: " + Short(S("description"), 36),
                "TodoWrite" or "TaskCreate" or "TaskUpdate" => "Updating the plan",
                "Skill" => "Using skill " + Short(S("skill") ?? S("name"), 30),
                _ when name.StartsWith("mcp__", StringComparison.Ordinal) => "Using " + name.Split("__").Last(),
                _ => "Using " + name
            };
        }

        // Claude's own plan: TodoWrite sends the whole list; TaskCreate / TaskUpdate add and change steps one at a time.
        static void TrackClaudePlan(ChatSession chat, string name, JsonElement input)
        {
            if (input.ValueKind != JsonValueKind.Object) return;
            if (name == "TodoWrite" && Util.Has(input, "todos", out var todos) && todos.ValueKind == JsonValueKind.Array)
            {
                chat.Plan = todos.EnumerateArray()
                    .Select(t => new PlanStep(Util.Str(t, "content") ?? Util.Str(t, "activeForm") ?? "", Util.Str(t, "status") ?? "pending"))
                    .Where(s => s.Text != "").ToList();
            }
            else if (name == "TaskCreate" && (Util.Str(input, "subject") ?? Util.Str(input, "description")) is string subject)
            {
                chat.Plan = chat.Plan.Append(new PlanStep(Util.OneLine(subject, 120), "pending")).ToList();
            }
            else if (name == "TaskUpdate" && int.TryParse(Util.Str(input, "taskId") ?? "", out var id) && id >= 1 && id <= chat.Plan.Count)
            {
                var plan = chat.Plan.ToList();
                var old = plan[id - 1];
                plan[id - 1] = new PlanStep(Util.Str(input, "subject") ?? old.Text, Util.Str(input, "status") ?? old.Status);
                chat.Plan = plan;
            }
        }

        internal static void HandleCodex(JsonElement r, ChatSession chat, Action<ChatMessage> emit, TurnActivity commands)
        {
            var type = Util.Str(r, "type");
            if (type == "thread.started" && Util.Str(r, "thread_id") is string tid && SafeId.IsMatch(tid)) chat.SessionId = tid;
            else if (type == "turn.started") chat.Activity = "Thinking";
            else if ((type == "item.completed" || type == "item.started" || type == "item.updated") && Util.Has(r, "item", out var item))
            {
                var it = Util.Str(item, "type");
                var detail = it switch
                {
                    "command_execution" => Util.Str(item, "command"),
                    "mcp_tool_call" when Util.Str(item, "tool") != null => ToolDetail(Util.Str(item, "server") + " · " + Util.Str(item, "tool"),
                        Util.Has(item, "arguments", out var args) ? args : default),
                    "web_search" => "Web search · " + Util.Str(item, "query"),
                    "file_change" => Util.Has(item, "changes", out var changes) && changes.ValueKind == JsonValueKind.Array
                        ? string.Join("\n", changes.EnumerateArray().Select(x => Util.Str(x, "kind") + " " + Util.Str(x, "path"))) : "Editing files",
                    "collab_tool_call" => "Agent · " + Util.Str(item, "tool"),
                    _ => null
                };
                if (it is "command_execution" or "mcp_tool_call" or "web_search" or "file_change" or "collab_tool_call")
                {
                    var id = Util.Str(item, "id") ?? it;
                    if (type == "item.completed")
                    {
                        var label = Util.Str(item, "status") == "failed" ? "Tool failed" : "Last tool";
                        if (it == "command_execution" && Util.Has(item, "exit_code", out var code))
                            label = "Last command · exit " + code;
                        commands.Finish(id, detail, label);
                    }
                    else commands.Start(id, detail);
                }
                if (it == "agent_message") commands.Report("Update", Util.Str(item, "text"));
                // Codex's own plan: a todo_list item, re-sent whole each time it changes.
                if (it == "todo_list" && Util.Has(item, "items", out var steps) && steps.ValueKind == JsonValueKind.Array)
                {
                    var plan = steps.EnumerateArray().Select(s => Util.Str(s, "text")).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                    var done = steps.EnumerateArray().Select(s => Util.Bool(s, "completed")).ToList();
                    var firstOpen = done.IndexOf(false);
                    chat.Plan = plan.Select((s, n) => new PlanStep(s, done.ElementAtOrDefault(n) ? "completed" : n == firstOpen ? "in_progress" : "pending")).ToList();
                    if (firstOpen >= 0) commands.Report("Current step", plan.ElementAtOrDefault(firstOpen));
                    return;
                }
                if (type != "item.completed")
                {
                    if (type == "item.started")
                    {
                        chat.Activity = it switch
                        {
                            "command_execution" => "Running " + Util.OneLine(Util.Str(item, "command"), 40),
                            "file_change" => "Editing files",
                            "web_search" => "Searching the web",
                            "mcp_tool_call" => "Using " + (Util.Str(item, "tool") ?? "a tool"),
                            "reasoning" => "Thinking",
                            _ => chat.Activity
                        };
                    }
                    return;
                }
                if (it == "agent_message") chat.Activity = "Writing";
                switch (it)
                {
                    case "agent_message":
                        emit(new ChatMessage { Role = "assistant", Text = Util.Str(item, "text") ?? "", Ts = DateTime.UtcNow });
                        break;
                    case "command_execution":
                        var outText = Util.Str(item, "aggregated_output") ?? "";
                        var exit = Util.Has(item, "exit_code", out var ec) && ec.ValueKind == JsonValueKind.Number ? " (exit " + ec.GetRawText() + ")" : "";
                        emit(new ChatMessage
                        {
                            Role = "assistant", Ts = DateTime.UtcNow, CopyAs = "",
                            Tools = new List<ToolCall> { new ToolCall { Name = "shell" + exit, Input = Util.OneLine(Util.Str(item, "command"), 200) } },
                            Text = outText.Trim() == "" ? "" : Util.Clip(outText.TrimEnd(), 1500)
                        });
                        break;
                    case "file_change":
                        var files = Util.Has(item, "changes", out var ch) && ch.ValueKind == JsonValueKind.Array
                            ? string.Join(", ", ch.EnumerateArray().Select(x => (Util.Str(x, "kind") ?? "") + " " + Util.Str(x, "path")))
                            : "";
                        emit(new ChatMessage { Role = "assistant", Ts = DateTime.UtcNow, Tools = new List<ToolCall> { new ToolCall { Name = "file change", Input = files } } });
                        break;
                    case "mcp_tool_call":
                    case "web_search":
                        emit(new ChatMessage { Role = "assistant", Ts = DateTime.UtcNow, Tools = new List<ToolCall> { new ToolCall { Name = it, Input = Util.OneLine(Util.Str(item, "tool") ?? Util.Str(item, "query") ?? "", 160) } } });
                        break;
                    case "error":
                        emit(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Codex error: " + Util.Str(item, "message") });
                        break;
                }
            }
            else if (type == "turn.completed")
            {
                commands.Clear();
                if (Util.Has(r, "usage", out var u))
                {
                    chat.TokensIn += Util.Num(u, "input_tokens");
                    chat.TokensOut += Util.Num(u, "output_tokens");
                }
            }
            else if (type == "turn.failed" || type == "error")
            {
                commands.Clear();
                var m = Util.Str(r, "message") ?? (Util.Has(r, "error", out var e) ? Util.Str(e, "message") : null) ?? "unknown error";
                emit(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Codex error: " + m });
            }
        }
    }
}
