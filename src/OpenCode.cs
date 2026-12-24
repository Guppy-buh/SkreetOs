using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SkreetOs
{
    // OpenCode 2 (checked against 2.6.4) in its one-shot mode: `opencode --standalone run --format json`, prompt on stdin.
    //
    // --standalone gives each turn a private server. Without it OpenCode hands the turn to one background server shared by
    // the whole computer account, which has its own environment: neither the profile's folders nor the rules below would count.
    //
    // Permissions. OpenCode allows everything unless told otherwise, its "plan" agent still runs shell commands, and a
    // project's opencode.json overrides rules given from outside. So the limited modes run as an agent made up for that one
    // turn, under a name no project can know: an agent's own rules are applied last, and they start with "deny everything".
    // An OpenCode that doesn't understand them doesn't find the agent and stops, instead of running without rules.
    // The project's own OpenCode settings are off in those modes, because its plugins and MCP servers are programs that
    // start with OpenCode whatever the rules say. Its AGENTS.md is handed over separately.
    // `opencode run` can't ask: what needs a yes is refused. So there is no "Ask first" mode, and --auto is never used.
    public sealed class OpenCodeProvider : ChatProvider
    {
        internal const string ReadOnly = "read-only", Edit = "edit", Full = "full";

        public override string Id => "opencode";
        public override string Name => "OpenCode";
        public override string Speaker => "OpenCode";
        public override (string Id, string Label, string Short)[] Permissions { get; } =
        {
            (ReadOnly, "Read-only", "Read-only"), (Edit, "Can edit in folder (no commands)", "Can edit"),
            (Full, "Allow everything, commands too (no checks)", "Allow all")
        };
        public override string DefaultPermission => Edit;
        public override string UnattendedPermission => ReadOnly;
        internal override string UnknownPermission => ReadOnly;
        public override bool AttachesImages => true;
        public override bool ChatsPerFolder => true;     // a resumed chat keeps working in the folder it began in
        public override bool NeedsFileFolders => true;
        public override string InstallHint => OperatingSystem.IsWindows() ? "npm install -g @opencode/cli, or OpenCode Desktop from https://opencode.ai/download"
                                                                          : "curl -fsSL https://opencode.ai/v2/install | bash";

        internal static string ExeForTests;

        // `opencode` on PATH or in its installer's folder, else the CLI that comes inside OpenCode Desktop.
        public static string Exe()
        {
            if (ExeForTests != null) return ExeForTests;
            if (CliLauncher.Find("opencode") is string found) return found;
            if (!OperatingSystem.IsWindows()) return null;
            return new[]
            {
                Path.Combine(Platform.Home, ".opencode", "bin", "opencode.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ai.opencode.desktop", "opencode-cli.exe")
            }.FirstOrDefault(File.Exists);
        }

        public override string Availability() => Exe() != null ? null : "OpenCode was not found. Install it with: " + InstallHint;

        // provider/model with an optional #variant. The model part can hold more slashes: openrouter/anthropic/claude-sonnet-5.5
        static readonly Regex ModelName = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,60}/[A-Za-z0-9~@][A-Za-z0-9._:~@+/-]{0,150}(#[A-Za-z0-9_-]{1,30})?\z");
        internal override bool AcceptsModel(string model) => model != null && ModelName.IsMatch(model);

        internal override void Build(ProcessStartInfo psi, TurnPlan t)
        {
            var o = t.Options;
            // Never quietly another model than the one you picked: it could be one that costs more.
            if (!string.IsNullOrWhiteSpace(o.Model) && t.Model == null)
                throw new ArgumentException("OpenCode model names look like provider/model, for example openrouter/anthropic/claude-sonnet-5.5. Pick another model.");
            psi.FileName = Exe() ?? throw new InvalidOperationException("OpenCode was not found.");
            Accounts.UseOpenCode(psi);
            foreach (var a in new[] { "--standalone", "run", "--format", "json" }) psi.ArgumentList.Add(a);

            var mode = o.Unattended ? UnattendedPermission : Permissions.Any(p => p.Id == o.Permission) ? o.Permission : ReadOnly;
            if (mode == Full)
            {
                // By name: a chat that last ran in a limited mode still has that turn's agent, which is gone.
                psi.ArgumentList.Add("--agent"); psi.ArgumentList.Add("build");
                // ~/.agents/skills are Personal's, and OpenCode has no switch for them but this rule (the limited modes refuse skills anyway).
                if (Profiles.Current == Profile.Work)
                    psi.Environment["OPENCODE_CONFIG_CONTENT"] = Config("build", new[] { new { action = "skill", resource = "*", effect = "deny" } }, psi.WorkingDirectory);
            }
            else
            {
                var agent = "skreetos-" + Guid.NewGuid().ToString("N");
                psi.Environment["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1";
                psi.Environment["OPENCODE_CONFIG_CONTENT"] = Config(agent, Rules(mode == Edit, psi.WorkingDirectory, t.Dirs), psi.WorkingDirectory, limited: true);
                psi.ArgumentList.Add("--agent"); psi.ArgumentList.Add(agent);
            }

            if (t.Model != null) { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(t.Model); }
            foreach (var img in (o.Images ?? new List<string>()).Where(i => Path.IsPathFullyQualified(i ?? "") && File.Exists(i)))
            { psi.ArgumentList.Add("--file"); psi.ArgumentList.Add(img); }
            if (t.Resume != null)
            {
                psi.ArgumentList.Add("--session"); psi.ArgumentList.Add(t.Resume);
                if (o.Fork) psi.ArgumentList.Add("--fork");
            }
            // An agent's system text would replace OpenCode's own, so your saved facts go at the top of a new chat's first
            // prompt (never on resumed turns). Sources.cs strips them from the history.
            if (t.Context != null && t.Resume == null) t.Prompt = ContextStore.Prepend(t.Context, t.Prompt);
            t.Chat.PendingModel = t.Model;   // the events don't name the model
        }

        // The rules for a limited mode. The last one that matches wins. Paths are relative to the working folder, with "/".
        internal static List<Dictionary<string, string>> Rules(bool edit, string folder, IEnumerable<string> dirs)
        {
            var rules = new List<Dictionary<string, string>>();
            void Rule(string action, string resource, string effect) =>
                rules.Add(new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect });
            // "*" and "?" are wildcards in a rule, so a folder with one in its name can't be named exactly: it stays closed.
            var extra = (dirs ?? Array.Empty<string>()).Where(d => d.IndexOfAny(new[] { '*', '?' }) < 0).ToList();

            Rule("*", "*", "deny");
            foreach (var look in new[] { "read", "glob", "grep" }) Rule(look, "*", "allow");
            foreach (var secret in new[] { "*.env", "*.env.*" }) Rule("read", secret, "deny");
            Rule("read", "*.env.example", "allow");
            foreach (var d in extra) Rule("external_directory", Slashes(d) + "/*", "allow");
            if (!edit) return rules;
            Rule("edit", "*", "allow");
            Rule("edit", "../*", "deny");   // in a repository's subfolder, OpenCode counts the whole repository as inside
            foreach (var d in extra)
            {
                Rule("edit", Slashes(d) + "/*", "allow");
                Rule("edit", Slashes(Path.GetRelativePath(folder, d)) + "/*", "allow");
            }
            foreach (var git in new[] { ".git", ".git/*", "*/.git", "*/.git/*" }) Rule("edit", git, "deny");   // hooks in there are programs
            return rules;
        }

        static string Slashes(string path) => Platform.TrimEnd(path).Replace('\\', '/');

        static string Config(string agent, object rules, string folder, bool limited = false)
        {
            var config = new Dictionary<string, object> { ["instructions"] = Instructions(folder) };
            config["agents"] = new Dictionary<string, object> { [agent] = new { mode = "primary", permissions = rules } };
            // Formatters are commands that run after an edit, whatever the rules say. Your own settings may have turned them on.
            if (limited) config["formatter"] = false;
            // OpenCode fills in {env:NAME} and {file:path} wherever they stand, a folder's name included.
            return JsonSerializer.Serialize(config).Replace("{env:", "\\u007benv:").Replace("{file:", "\\u007bfile:");
        }

        // The project's instruction files, which OpenCode doesn't read itself while the project's settings are off.
        internal static List<string> Instructions(string folder) =>
            InstructionFiles.Paths(folder, "opencode").Where(f => f.IndexOfAny(new[] { '*', '?', '[', ']', '{', '}' }) < 0 && Profiles.Refusal(f) == null && IsProjects(f, folder)).Select(f => f.Replace('\\', '/')).ToList();

        // Not a link that leads out of the project: a repository could hand any file of yours to the model that way.
        static bool IsProjects(string file, string folder)
        {
            if (file.StartsWith(@"\\", StringComparison.Ordinal)) return true;   // a project on a network share: links aren't followed there
            var root = folder;
            for (var dir = folder; dir != null; dir = Path.GetDirectoryName(dir))
                if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"))) { root = dir; break; }
            return FileRefs.Real(file, mapped: true) is string real && FileRefs.Inside(real, root, Path.GetDirectoryName(file));
        }

        // Events: step_start, text (a finished paragraph), tool_use (a finished call), step_finish (tokens, cost), error.
        internal override void Handle(JsonElement r, ChatSession chat, Action<ChatMessage> emit, ChatRunner.TurnActivity commands)
        {
            if (Util.Str(r, "sessionID") is string sid && ChatRunner.IsSessionId(sid)) chat.SessionId = sid;
            var part = Util.Has(r, "part", out var p) ? p : default;
            switch (Util.Str(r, "type"))
            {
                case "step_start":
                    chat.Activity = "Thinking";
                    break;
                case "text":
                    if (Util.Str(part, "text") is not string text || text.Trim() == "") break;
                    chat.Activity = "Writing";
                    emit(new ChatMessage { Role = "assistant", Text = text, Ts = DateTime.UtcNow, Model = chat.PendingModel ?? "" });
                    commands.Report("Update", text);
                    break;
                case "tool_use":
                {
                    var name = Util.Str(part, "tool") ?? "tool";
                    var state = Util.Has(part, "state", out var st) ? st : default;
                    var input = Util.Has(state, "input", out var i) ? Util.Brief(i) : "";
                    var failed = Util.Str(state, "status") == "error";
                    chat.Activity = "Using " + name;
                    emit(new ChatMessage { Role = "assistant", Ts = DateTime.UtcNow, Model = chat.PendingModel ?? "", Tools = new List<ToolCall> { new() { Name = name, Input = input } } });
                    commands.Report(failed ? "Tool failed" : "Last tool", string.Join(" · ", new[] { name, input, failed ? Util.OneLine(Util.Str(state, "error") ?? "", 200) : null }.Where(x => !string.IsNullOrWhiteSpace(x))));
                    break;
                }
                case "step_finish":
                    if (Util.Has(part, "cost", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDouble(out var usd) && usd > 0) chat.CostUsd += usd;
                    if (Util.Has(part, "tokens", out var tokens))
                    {
                        var cache = Util.Has(tokens, "cache", out var c) ? c : default;
                        var sent = Util.Num(tokens, "input") + Util.Num(cache, "read") + Util.Num(cache, "write");
                        var made = Util.Num(tokens, "output") + Util.Num(tokens, "reasoning");
                        chat.TokensIn += sent;
                        chat.TokensOut += made;
                        if (sent + made > 0) chat.ContextTokens = sent + made;
                    }
                    break;
                case "error":
                {
                    commands.Clear();
                    var error = Util.Has(r, "error", out var e) ? e : default;   // only its message: the rest can hold the provider's whole answer
                    var why = Util.Str(error, "message") ?? (Util.Has(error, "data", out var data) ? Util.Str(data, "message") : null) ?? "unknown error";
                    var hint = Util.Str(error, "type") switch
                    {
                        "provider.auth" => "\nCheck that provider's sign-in in OpenCode (Settings → Connections → Sign-in status).",
                        "provider.no-route" => "\nPick another model, or connect its provider in OpenCode first.",
                        _ => ""
                    };
                    emit(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "OpenCode reported an error: " + why + hint, Ts = DateTime.UtcNow });
                    break;
                }
            }
        }

        // What to run in a terminal to connect a provider (OpenRouter, for example) for this profile. OpenCode asks for the
        // key itself: SkreetOs never sees it.
        public static string SignInCommand()
        {
            if (Exe() is not string exe) return null;
            var set = Accounts.OpenCodeFolders();
            if (OperatingSystem.IsWindows())
            {
                static string Q(string s) => "'" + Regex.Replace(s, "['\u2018\u2019\u201A\u201B]", "$0$0") + "'";   // PowerShell takes curly quotes for quotes too
                return (set.Count == 0 ? "" : "Remove-Item Env:OPENCODE_* -ErrorAction Ignore; ") + string.Concat(set.Select(v => $"$env:{v.Name}={Q(v.Path)}; ")) + "& " + Q(exe) + " --standalone auth login";
            }
            static string S(string s) => "'" + s.Replace("'", "'\\''") + "'";
            return (set.Count == 0 ? "" : "env -u OPENCODE_DB -u OPENCODE_CONFIG -u OPENCODE_CONFIG_DIR -u OPENCODE_CONFIG_CONTENT " + string.Concat(set.Select(v => $"{v.Name}={S(v.Path)} "))) + S(exe) + " --standalone auth login";
        }

        // Any of OpenCode's other commands, with the profile's folders and outside any project.
        internal static ProcessStartInfo Command(params string[] args)
        {
            var psi = HelperModels.Start(Exe() ?? throw new InvalidOperationException("OpenCode was not found."));
            Accounts.UseOpenCode(psi);
            psi.Environment["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1";
            psi.ArgumentList.Add("--standalone");
            foreach (var a in args) psi.ArgumentList.Add(a);
            return psi;
        }

        // ---------------- models ----------------
        // What `opencode models` lists: every model of the providers you connected inside OpenCode, OpenRouter's included.
        static readonly TimeSpan ModelsFresh = TimeSpan.FromMinutes(10);
        static readonly object modelsLock = new();
        static (DateTime At, IReadOnlyList<string> List) models = (default, Array.Empty<string>());
        static Task<IReadOnlyList<string>> asking;

        public static IReadOnlyList<string> KnownModels { get { lock (modelsLock) return models.List; } }

        // Never throws. When OpenCode doesn't answer, the list from before stays and it's asked again after a minute.
        public static Task<IReadOnlyList<string>> Models()
        {
            lock (modelsLock)
            {
                if (DateTime.UtcNow - models.At < ModelsFresh) return Task.FromResult(models.List);
                return asking ??= Task.Run(AskModels);
            }
        }

        static async Task<IReadOnlyList<string>> AskModels()
        {
            IReadOnlyList<string> list = null;
            try
            {
                var psi = Command("models");
                CliLauncher.Prepare(psi);
                using var p = new Process { StartInfo = psi };
                p.Start();
                try
                {
                    var output = p.StandardOutput.ReadToEndAsync();
                    var errors = p.StandardError.ReadToEndAsync();
                    try { p.StandardInput.Close(); } catch (IOException) { }
                    await Task.WhenAll(output, errors, p.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(30));
                    if (p.ExitCode == 0) list = ReadModels(output.Result);
                }
                catch (TimeoutException) { try { p.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } }
            }
            catch (Exception) { }   // whatever it was, the next try must still be possible
            lock (modelsLock)
            {
                models = list != null ? (DateTime.UtcNow, list) : (DateTime.UtcNow - ModelsFresh + TimeSpan.FromMinutes(1), models.List);
                asking = null;
                return models.List;
            }
        }

        internal static List<string> ReadModels(string output) =>
            (output ?? "").Split('\n').Select(l => l.Trim()).Where(l => ModelName.IsMatch(l)).Distinct().ToList();

        internal static void ForgetModels() { lock (modelsLock) models = (default, Array.Empty<string>()); }
    }
}
