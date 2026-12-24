using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SkreetOs
{
    // One agent CLI that a chat pane can drive (Claude Code, Codex, Gemini CLI, OpenCode). Each turn runs the CLI once with the
    // prompt on stdin and parses its JSON-lines output. To add another CLI: subclass ChatProvider and list it in
    // Providers.All; the pane's menus, permissions, models and history pick it up from here.
    public abstract class ChatProvider
    {
        public abstract string Id { get; }            // "claude" · matches the Source id of its session history
        public abstract string Name { get; }          // "Claude Code"
        public virtual string MenuName => Name;       // the framework menu
        public abstract string Speaker { get; }       // who replies in the chat, e.g. "Claude"
        public abstract (string Id, string Label, string Short)[] Permissions { get; }
        public abstract string DefaultPermission { get; }
        internal virtual string UnknownPermission => DefaultPermission;   // for a saved mode that it doesn't have (any more)
        internal string SavedPermission(string id) => string.IsNullOrEmpty(id) ? DefaultPermission : Permissions.Any(p => p.Id == id) ? id : UnknownPermission;
        public abstract string UnattendedPermission { get; }   // automations and helper runs never get more than this
        public virtual string[] QuickModels => Array.Empty<string>();  // model menu shortcuts (besides models seen in history)
        public virtual string FixedDefaultModel => null;   // SkreetOs's own default; null = the CLI's
        public virtual string FixedDefaultEffort => null;
        public virtual string[] Efforts => Array.Empty<string>();      // empty = no effort setting
        public virtual string SlashPrefix => "/";
        public virtual bool AttachesImages => false;   // images go in as real attachments (else by path)
        public virtual bool ChatsPerFolder => false;   // the CLI keeps chats per folder: a new folder means a new chat
        public virtual bool NeedsFileFolders => false; // attached files' folders must be added as extra folders
        public virtual bool HasAgents => false;        // custom agents / delegation in the + menu
        public virtual bool HasPlugins => false;
        public virtual long ContextWindow(string model, long used) => 200_000;
        public virtual string InstallHint => null;

        public abstract string Availability();          // null = ready, else what's missing
        internal virtual bool AcceptsModel(string model) => ChatRunner.IsModelId(model);

        // Fills in psi.FileName and its arguments. May rewrite t.Prompt and t.Speaker.
        internal abstract void Build(ProcessStartInfo psi, TurnPlan t);

        // One JSON line of the CLI's output.
        internal abstract void Handle(JsonElement line, ChatSession chat, Action<ChatMessage> emit, ChatRunner.TurnActivity commands);

        // The process exited: emit anything still buffered.
        internal virtual void Finish(ChatSession chat, Action<ChatMessage> emit) { }
    }

    // What one turn needs, already validated by ChatRunner.PrepareTurn.
    internal sealed class TurnPlan
    {
        public ChatSession Chat;
        public TurnOptions Options;
        public string Prompt;
        public string Speaker;
        public string Resume;        // session id to continue, or null
        public string Model;         // validated, or null
        public string Effort;        // validated, or null
        public List<string> Dirs;    // existing extra folders
        public string Context;       // saved facts, or null
    }

    public static class Providers
    {
        public static readonly ChatProvider[] All = { new ClaudeProvider(), new CodexProvider(), new GeminiProvider(), new OpenCodeProvider() };
        public static ChatProvider Get(string id) => All.FirstOrDefault(p => p.Id == id);
        public static string DefaultChat(Profile profile) => profile == Profile.Work ? "codex" : "claude";
        public static bool IsChat(string id) => Get(id) != null;
        public static ChatProvider Or(string id) => Get(id) ?? All[0];
    }

    // ---------------- Claude Code ----------------
    public sealed class ClaudeProvider : ChatProvider
    {
        public override string Id => "claude";
        public override string Name => "Claude Code";
        public override string Speaker => "Claude";
        public override (string Id, string Label, string Short)[] Permissions { get; } =
        {
            ("manual", "Ask first", "Ask first"), ("plan", "Plan only", "Plan"),
            ("acceptEdits", "Accept file edits", "Accept edits"), ("auto", "Auto (safety check decides)", "Auto")
        };
        public override string DefaultPermission => "auto";
        public override string UnattendedPermission => "plan";
        public override string[] QuickModels { get; } = { "opus", "sonnet", "haiku", "fable" };
        public override string[] Efforts { get; } = { "low", "medium", "high", "xhigh", "max" };
        // Personal: Opus 5.5 at medium effort when nothing else was chosen. Work: Claude Code's own default.
        public override string FixedDefaultModel => Personal ? ChatRunner.DefaultClaudeModel : null;
        public override string FixedDefaultEffort => Personal ? ChatRunner.DefaultClaudeEffort : null;
        static bool Personal { get { try { return Profiles.Current == Profile.Personal; } catch (ProfileException) { return false; } } }
        public override bool ChatsPerFolder => true;
        public override bool NeedsFileFolders => true;
        public override bool HasAgents => true;
        public override bool HasPlugins => true;
        public override long ContextWindow(string model, long used) =>
            (model ?? "").Contains("[1m]", StringComparison.OrdinalIgnoreCase) || used > 200_000 ? 1_000_000 : 200_000;

        public override string Availability() =>
            !OperatingSystem.IsWindows() ? CliLauncher.UnixProblem("claude", "Claude Code's CLI", "curl -fsSL https://claude.ai/install.sh | bash") :
            ChatRunner.ClaudeExe() != null ? null : "Claude Code's CLI (claude.exe or npm's claude.cmd) was not found. Install Claude Code first.";

        internal override void Build(ProcessStartInfo psi, TurnPlan t)
        {
            var o = t.Options;
            if (!o.Unattended) Plugin.Prepare("claude", ref t.Prompt);
            psi.FileName = ChatRunner.ClaudeExe();
            foreach (var a in new[] { "-p", "--output-format", "stream-json", "--verbose" }) psi.ArgumentList.Add(a);
            // --add-dir takes several values; a "--" option always follows it, which ends the list.
            foreach (var d in t.Dirs) { psi.ArgumentList.Add("--add-dir"); psi.ArgumentList.Add(d); }
            var effort = t.Effort ?? FixedDefaultEffort;
            if (effort != null) { psi.ArgumentList.Add("--effort"); psi.ArgumentList.Add(effort); }
            var agent = t.Chat.AgentName;
            if (!string.IsNullOrEmpty(agent))
            {
                if (!ChatRunner.IsAgentId(agent)) throw new ArgumentException("Invalid Claude agent name.");
                psi.ArgumentList.Add("--agent");
                psi.ArgumentList.Add(agent);
                t.Speaker += " · " + agent;
            }
            // In print mode the PermissionRequest hook handles interactive decisions.
            var perm = o.Unattended ? UnattendedPermission : Permissions.Any(p => p.Id == o.Permission) ? o.Permission : "manual";
            psi.ArgumentList.Add("--permission-mode"); psi.ArgumentList.Add(perm);
            // --allowedTools takes several values; the next "--" option ends the list.
            var allow = (o.AllowTools ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x) && !x.StartsWith("-")).ToList();
            if (allow.Count > 0) { psi.ArgumentList.Add("--allowedTools"); foreach (var x in allow) psi.ArgumentList.Add(x); }
            var model = t.Model ?? FixedDefaultModel;
            if (model != null) { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(model); }
            // Your saved facts go after Claude Code's own system prompt, on every turn. Per `claude --help`,
            // --system-prompt-snapshot is on by default: the system prompt (--append-system-prompt included) is recorded
            // on a conversation's first request and that record is sent on later requests and resumes, even when a later
            // launch passes different text, until the conversation is compacted.
            if (t.Context != null) { psi.ArgumentList.Add("--append-system-prompt"); psi.ArgumentList.Add(t.Context); }
            // Status hooks (StatusPipe.cs): Claude Code reports tool calls, permission requests and subagents to SkreetOs
            // as they happen. They add to your own hooks (they never replace them) and only report; they never decide.
            if (o.HookToken != null && StatusPipe.ClaudeHookSettings() is string hooks)
            {
                psi.ArgumentList.Add("--settings"); psi.ArgumentList.Add(hooks);
                psi.Environment[StatusPipe.PipeVariable] = StatusPipe.PipeName;
                psi.Environment[StatusPipe.TokenVariable] = o.HookToken;
            }
            if (t.Resume != null)
            {
                psi.ArgumentList.Add("--resume"); psi.ArgumentList.Add(t.Resume);
                if (o.Fork) psi.ArgumentList.Add("--fork-session");
            }
        }

        internal override void Handle(JsonElement line, ChatSession chat, Action<ChatMessage> emit, ChatRunner.TurnActivity commands) =>
            ChatRunner.HandleClaude(line, chat, emit, commands);
    }

    // ---------------- Codex ----------------
    public sealed class CodexProvider : ChatProvider
    {
        public override string Id => "codex";
        public override string Name => "Codex";
        public override string MenuName => "Codex (ChatGPT)";
        public override string Speaker => "Codex";
        public override (string Id, string Label, string Short)[] Permissions { get; } =
        {
            ("read-only", "Read-only", "Read-only"), ("workspace-write", "Can edit in folder (no prompts)", "Can edit")
        };
        public override string DefaultPermission => "workspace-write";
        public override string UnattendedPermission => "read-only";
        public override string FixedDefaultModel => ChatRunner.DefaultCodexModel;
        public override string FixedDefaultEffort => ChatRunner.DefaultCodexEffort;
        public override string[] Efforts { get; } = { "low", "medium", "high", "xhigh" };   // used when the model list doesn't say
        public override string SlashPrefix => "$";
        public override bool AttachesImages => true;
        public override bool HasAgents => true;
        public override bool HasPlugins => true;
        public override long ContextWindow(string model, long used) => 272_000;

        public override string Availability()
        {
            if (!OperatingSystem.IsWindows()) return CliLauncher.UnixProblem("codex", "the Codex CLI", "npm install -g @openai/codex");
            if (CliLauncher.FindNode() == null) return "Node.js was not found, and the Codex CLI needs it.";
            return ChatRunner.CodexScript() != null ? null : "The Codex CLI was not found. Install it with: npm install -g @openai/codex";
        }

        internal override void Build(ProcessStartInfo psi, TurnPlan t)
        {
            var o = t.Options;
            var model = t.Model ?? ChatRunner.DefaultCodexModel;
            var pluginRequest = !o.Unattended && Plugin.Prepare("codex", ref t.Prompt);
            var effort = t.Effort ?? ChatRunner.DefaultCodexEffort;
            // Codex exec supports delegation via instructions, without an --agent option.
            var agent = t.Chat.AgentName;
            if (!string.IsNullOrEmpty(agent))
            {
                if (!ChatRunner.IsAgentId(agent)) throw new ArgumentException("Invalid Codex agent name.");
                if (agent == "Subagent")
                    t.Prompt = "Use a subagent for the following task. Wait for its result, check it, and summarize the outcome. " +
                               "If delegation is unavailable, tell me and handle the task directly.\n\n" + t.Prompt;
                else
                    t.Prompt = $"Delegate the following task to the custom agent named {agent}. Wait for its result and report it. " +
                               "If that agent is unavailable, report the problem and stop.\n\n" + t.Prompt;
                t.Speaker += agent == "Subagent" ? " · Subagent requested" : " · " + agent;
            }
            CliLauncher.Use(psi, "codex", ChatRunner.CodexScript, "The Codex CLI was not found.");
            if (!o.Unattended)
            {
                psi.ArgumentList.Add("app-server");
                if (pluginRequest) { psi.ArgumentList.Add("--enable"); psi.ArgumentList.Add("apps"); }
                if (t.Context != null)
                {
                    if (ChatRunner.CodexHasOwnDeveloperInstructions(psi.WorkingDirectory))
                    {
                        if (t.Resume == null) t.Prompt = ContextStore.Prepend(t.Context, t.Prompt);
                    }
                    else { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("developer_instructions=" + ChatRunner.TomlString(t.Context)); }
                }
                return;
            }
            psi.ArgumentList.Add("-a"); psi.ArgumentList.Add("never");
            psi.ArgumentList.Add("exec");
            // -i takes several values, so images go first, where the next "--" option ends the list.
            foreach (var img in (o.Images ?? new List<string>()).Where(i => Path.IsPathFullyQualified(i ?? "") && File.Exists(i)))
            { psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(img); }
            foreach (var d in t.Dirs) { psi.ArgumentList.Add("--add-dir"); psi.ArgumentList.Add(d); }
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("model_reasoning_effort=\"" + effort + "\"");
            // Your saved facts go in as Codex's developer_instructions (a config key of this Codex version), on every
            // turn. A -c override replaces the key, so if a Codex config.toml (yours, or a project's .codex folder in the
            // working folder or above it) sets developer_instructions, they are left alone and the facts go at the top of
            // a new chat's first prompt instead (never on resumed turns).
            if (t.Context != null)
            {
                if (!ChatRunner.CodexHasOwnDeveloperInstructions(psi.WorkingDirectory)) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("developer_instructions=" + ChatRunner.TomlString(t.Context)); }
                else if (t.Resume == null) t.Prompt = ContextStore.Prepend(t.Context, t.Prompt);   // Sources.cs strips it from titles
            }
            var sandbox = UnattendedPermission;
            foreach (var a in new[] { "--json", "--skip-git-repo-check", "-s", sandbox, "-C", psi.WorkingDirectory }) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("-m"); psi.ArgumentList.Add(model);
            if (t.Resume != null)
            {
                psi.ArgumentList.Add(o.Fork ? "fork" : "resume");
                psi.ArgumentList.Add(t.Resume);
                psi.ArgumentList.Add("-"); // prompt from stdin
            }
        }

        internal override void Handle(JsonElement line, ChatSession chat, Action<ChatMessage> emit, ChatRunner.TurnActivity commands) =>
            ChatRunner.HandleCodex(line, chat, emit, commands);
    }

    // ---------------- Gemini CLI ----------------
    // Google's Gemini CLI (npm @google/gemini-cli) in headless mode: prompt on stdin, `--output-format stream-json`.
    // Its events (init, message, tool_use, tool_result, error, result) are read tolerantly: unknown fields are ignored.
    public sealed class GeminiProvider : ChatProvider
    {
        public override string Id => "gemini";
        public override string Name => "Gemini CLI";
        public override string Speaker => "Gemini";
        public override (string Id, string Label, string Short)[] Permissions { get; } =
        {
            ("default", "Ask first (refuses tools that need approval)", "Ask first"), ("plan", "Plan only", "Plan"),
            ("auto_edit", "Accept file edits", "Accept edits"), ("yolo", "Allow everything (no checks)", "Allow all")
        };
        public override string DefaultPermission => "auto_edit";
        public override string UnattendedPermission => "plan";
        public override string[] QuickModels { get; } = { "auto", "pro", "flash", "flash-lite" };
        public override bool ChatsPerFolder => true;
        public override bool NeedsFileFolders => true;
        public override long ContextWindow(string model, long used) => 1_000_000;
        public override string InstallHint => "npm install -g @google/gemini-cli";

        static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        // The npm-installed CLI's entry script (from its package.json "bin"), run with node.exe directly (no cmd.exe shim).
        public static string Script()
        {
            var dir = Path.Combine(AppData, "npm", "node_modules", "@google", "gemini-cli");
            try
            {
                var pkg = Path.Combine(dir, "package.json");
                if (File.Exists(pkg))
                {
                    using var d = JsonDocument.Parse(File.ReadAllText(pkg));
                    string rel = null;
                    if (d.RootElement.TryGetProperty("bin", out var bin))
                        rel = bin.ValueKind == JsonValueKind.String ? bin.GetString()
                            : bin.ValueKind == JsonValueKind.Object ? Util.Str(bin, "gemini") ?? bin.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault(v => v != null)
                            : null;
                    if (rel != null)
                    {
                        var full = Path.GetFullPath(Path.Combine(dir, rel));
                        if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && File.Exists(full)) return full;
                    }
                }
            }
            catch { }
            foreach (var rel in new[] { Path.Combine("bundle", "gemini.js"), Path.Combine("dist", "index.js") })
            {
                var p = Path.Combine(dir, rel);
                if (File.Exists(p)) return p;
            }
            return CliLauncher.NpmScript("gemini");   // installed under another npm prefix: follow gemini.cmd on PATH
        }

        public override string Availability()
        {
            if (!OperatingSystem.IsWindows()) return CliLauncher.UnixProblem("gemini", "the Gemini CLI", InstallHint);
            if (CliLauncher.FindNode() == null) return "Node.js was not found, and the Gemini CLI needs it.";
            return Script() != null ? null : "The Gemini CLI was not found. Install it with: " + InstallHint + " and sign in once by running gemini.";
        }

        internal override void Build(ProcessStartInfo psi, TurnPlan t)
        {
            var o = t.Options;
            CliLauncher.Use(psi, "gemini", Script, "The Gemini CLI was not found.");
            if (t.Model != null) { psi.ArgumentList.Add("-m"); psi.ArgumentList.Add(t.Model); }
            var perm = o.Unattended ? UnattendedPermission : Permissions.Any(p => p.Id == o.Permission) ? o.Permission : "default";
            psi.ArgumentList.Add("--approval-mode"); psi.ArgumentList.Add(perm);
            foreach (var d in t.Dirs) { psi.ArgumentList.Add("--include-directories"); psi.ArgumentList.Add(d); }
            psi.ArgumentList.Add("--output-format"); psi.ArgumentList.Add("stream-json");
            if (t.Resume != null) { psi.ArgumentList.Add("--resume"); psi.ArgumentList.Add(t.Resume); }
            // Gemini has no "append to the system prompt" option, so your saved facts go at the top of a new chat's
            // first prompt (never on resumed turns).
            if (t.Context != null && t.Resume == null) t.Prompt = ContextStore.Prepend(t.Context, t.Prompt);
            // No --prompt: with stdin redirected the CLI runs headless and reads the prompt from stdin.
        }

        internal override void Handle(JsonElement r, ChatSession chat, Action<ChatMessage> emit, ChatRunner.TurnActivity commands)
        {
            var type = Util.Str(r, "type");
            if (Util.Str(r, "session_id") is string sid && ChatRunner.IsSessionId(sid)) chat.SessionId = sid;
            if (type != "message") Flush(chat, emit);
            switch (type)
            {
                case "init":
                    chat.Activity = "Thinking";
                    if (Util.Str(r, "model") is string m) chat.PendingModel = m;
                    break;
                case "message":
                    if (Util.Str(r, "role") != "assistant") break;
                    var text = Util.Str(r, "content") ?? "";
                    if (Util.Bool(r, "delta")) { chat.PendingText.Append(text); chat.Activity = "Writing"; }
                    else if (text.Trim() != "") { Flush(chat, emit); emit(new ChatMessage { Role = "assistant", Text = text, Ts = DateTime.UtcNow, Model = chat.PendingModel ?? "" }); }
                    break;
                case "tool_use":
                {
                    var name = Util.Str(r, "tool_name") ?? Util.Str(r, "name") ?? "tool";
                    var id = Util.Str(r, "tool_id") ?? Util.Str(r, "id") ?? name;
                    var args = Util.Has(r, "parameters", out var p) ? p : Util.Has(r, "args", out var a2) ? a2 : default;
                    var detail = string.Join(" · ", new[] { name, args.ValueKind == JsonValueKind.Undefined ? null : Util.Brief(args) }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    commands.Start(id, detail);
                    chat.Activity = "Using " + name;
                    if (name == "write_todos" && args.ValueKind == JsonValueKind.Object && Util.Has(args, "todos", out var todos) && todos.ValueKind == JsonValueKind.Array)
                        chat.Plan = todos.EnumerateArray()
                            .Select(x => new PlanStep(Util.Str(x, "description") ?? Util.Str(x, "content") ?? "", Util.Str(x, "status") ?? "pending"))
                            .Where(s => s.Text != "").ToList();
                    emit(new ChatMessage { Role = "assistant", Ts = DateTime.UtcNow, Tools = new List<ToolCall> { new ToolCall { Name = name, Input = args.ValueKind == JsonValueKind.Undefined ? "" : Util.Brief(args) } } });
                    break;
                }
                case "tool_result":
                {
                    var failed = Util.Str(r, "status") is string st && st != "success";
                    commands.Finish(Util.Str(r, "tool_id") ?? Util.Str(r, "id") ?? "", label: failed ? "Tool failed" : "Last tool");
                    chat.Activity = "Thinking";
                    break;
                }
                case "error":
                    if (Util.Str(r, "severity") != "warning")
                        emit(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Gemini error: " + (Util.Str(r, "message") ?? "unknown error") });
                    break;
                case "result":
                    commands.Clear();
                    if (Util.Has(r, "stats", out var stats))
                    {
                        chat.TokensIn += Util.Num(stats, "input_tokens") + Util.Num(stats, "input");
                        chat.TokensOut += Util.Num(stats, "output_tokens") + Util.Num(stats, "output");
                    }
                    if (Util.Str(r, "status") == "error")
                    {
                        var msg = Util.Has(r, "error", out var e) ? Util.Str(e, "message") : null;
                        emit(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Gemini reported an error: " + (msg ?? "unknown error") });
                    }
                    break;
            }
        }

        static void Flush(ChatSession chat, Action<ChatMessage> emit)
        {
            if (chat.PendingText.Length == 0) return;
            var text = chat.PendingText.ToString();
            chat.PendingText.Clear();
            if (text.Trim() != "") emit(new ChatMessage { Role = "assistant", Text = text, Ts = DateTime.UtcNow, Model = chat.PendingModel ?? "" });
        }

        internal override void Finish(ChatSession chat, Action<ChatMessage> emit) => Flush(chat, emit);
    }
}
