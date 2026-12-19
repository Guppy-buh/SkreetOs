using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using SkreetOs;

// Opt-in (--live-approvals): Phase 5 against the real CLIs. Real `claude -p` turns run through ChatRunner exactly as a
// SkreetOs pane runs them (Haiku, Ask first, a fresh folder, SkreetOs's hooks), and each permission request is answered
// through Approvals. Then the orchestrator's real default ask, once per installed CLI. Uses your subscription: a few short
// turns on the cheapest models. Every turn is capped at 90 s and its process tree is killed after.
static class LiveApprovals
{
    static readonly List<string> failures = new();

    static void Check(bool condition, string message)
    {
        Console.WriteLine((condition ? "  ok    " : "  FAIL  ") + message);
        if (!condition) failures.Add(message);
    }

    sealed record Result(int Exit, bool TimedOut, string Folder, ChatSession Chat, List<ChatMessage> Messages,
                         List<HookEvent> Events, List<ApprovalRequest> Requests, List<(string Id, ApprovalChoice? Choice)> Ended, TimeSpan Took)
    {
        public string Reply => string.Join("\n", Messages.Where(m => m.Role == "assistant" && m.Speaker != "SkreetOs").Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        public bool Has(string file) => File.Exists(Path.Combine(Folder, file));
    }

    static async Task<Result> Turn(string root, string name, string prompt, Func<ApprovalRequest, ApprovalChoice?> answer, int? approvalSeconds = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var events = new ConcurrentQueue<HookEvent>();
        var token = StatusPipe.NewToken(events.Enqueue);
        var requests = new ConcurrentQueue<ApprovalRequest>();
        var ended = new ConcurrentQueue<(string, ApprovalChoice?)>();
        var mine = new ConcurrentDictionary<string, bool>();
        Action<ApprovalRequest> onRequested = r =>
        {
            if (r.Token != token) return;
            mine[r.Id] = true;
            requests.Enqueue(r);
            if (answer(r) is ApprovalChoice choice)
                _ = Task.Run(async () => { await Task.Delay(500); Approvals.Resolve(r.Id, choice); });   // like a click, a moment later
        };
        Action<string, ApprovalChoice?> onEnded = (id, c) => { if (mine.ContainsKey(id)) ended.Enqueue((id, c)); };
        Approvals.Requested += onRequested;
        Approvals.Ended += onEnded;
        var previous = Environment.GetEnvironmentVariable("SKREETOS_APPROVAL_SECONDS");
        Environment.SetEnvironmentVariable("SKREETOS_APPROVAL_SECONDS", approvalSeconds?.ToString());   // the hook inherits it through claude
        var chat = new ChatSession { Tool = "claude" };
        var messages = new List<ChatMessage>();
        Process process = null;
        var sw = Stopwatch.StartNew();
        int exit = -1;
        bool timedOut = false;
        try
        {
            var run = ChatRunner.RunTurn(chat, prompt, new TurnOptions { Folder = folder, Model = "haiku", Permission = "manual", HookToken = token },
                m => { lock (messages) messages.Add(m); }, (_, _) => { }, _ => { }, p => process = p);
            if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(90))) != run)
            {
                timedOut = true;
                try { process?.Kill(true); } catch { }
                await Task.WhenAny(run, Task.Delay(10000));
            }
            else exit = await run;
            await Task.Delay(1000);   // the last async hook reports
        }
        finally
        {
            try { if (process != null && !process.HasExited) process.Kill(true); } catch { }
            Environment.SetEnvironmentVariable("SKREETOS_APPROVAL_SECONDS", previous);
            StatusPipe.Release(token);
            Approvals.Requested -= onRequested;
            Approvals.Ended -= onEnded;
        }
        var result = new Result(exit, timedOut, folder, chat, messages, events.ToList(), requests.ToList(), ended.ToList(), sw.Elapsed);
        Console.WriteLine($"[{name}] exit={exit} timedOut={timedOut} took={sw.Elapsed.TotalSeconds:0}s files=[{string.Join(", ", Directory.GetFiles(folder).Select(Path.GetFileName))}]");
        Console.WriteLine($"  hooks: {string.Join(", ", result.Events.Select(e => e.Event + (e.Tool != null ? "(" + e.Tool + ")" : "")))}");
        foreach (var r in result.Requests)
            Console.WriteLine($"  request: {r.Tool} · {r.Summary} · {r.Risk} ({r.RiskReason}) · expires in {(r.ExpiresUtc - r.AtUtc).TotalSeconds:0}s · suggestions=[{string.Join("; ", r.Suggestions)}]");
        Console.WriteLine($"  ended: {string.Join(", ", result.Ended.Select(e => e.Choice?.ToString() ?? "no answer"))}");
        Console.WriteLine($"  denials: [{string.Join("; ", chat.Denials.Select(d => d.Rule))}]");
        var reply = Util.OneLine(result.Reply, 100000);
        Console.WriteLine($"  reply (end): {(reply.Length > 300 ? "…" + reply[^300..] : reply)}");
        foreach (var m in messages.Where(m => m.Speaker == "SkreetOs")) Console.WriteLine($"  skreetos: {Util.OneLine(m.Text, 300)}");
        return result;
    }

    public static async Task Run(string root, bool orchestratorOnly = false)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SkreetOs.Hook.exe");
        Check(File.Exists(exe), "SkreetOs.Hook.exe next to the tests");
        HookGuard.TestHook = exe;   // a test build has no pinned hook hash (HookGuard.cs)
        if (ChatRunner.Availability("claude") is string missing) { Console.WriteLine("Claude Code not installed: " + missing); return; }
        StatusPipe.Start();
        Check(StatusPipe.ClaudeHookSettings() != null, "Hook settings available");
        var work = Directory.CreateDirectory(Path.Combine(root, "live-approvals-" + DateTime.Now.ToString("HHmmss"))).FullName;
        if (orchestratorOnly) { await OrchestratorSchema(work); Done(); return; }

        // 1. Allow once
        var a = await Turn(work, "allow", "Create a file named approved.txt containing the word yes using the Write tool, then reply DONE.",
                           _ => ApprovalChoice.AllowOnce);
        var first = a.Requests.FirstOrDefault();
        Check(first != null && first.Tool == "Write", "Allow: a Write request reached Approvals");
        Check(first?.Summary == "Write approved.txt" && first.Risk == ApprovalRisk.Medium && first.RiskReason == "changes a file in the project", "Allow: summary and risk");
        Check(a.Ended.Any(e => e.Choice == ApprovalChoice.AllowOnce), "Allow: answered AllowOnce");
        Check(a.Has("approved.txt") && File.ReadAllText(Path.Combine(a.Folder, "approved.txt")).Contains("yes"), "Allow: approved.txt was written");
        Check(!a.TimedOut && a.Exit == 0 && a.Reply.Contains("DONE"), "Allow: the turn ended normally");

        // 2. Deny
        var d = await Turn(work, "deny", "Create a file named denied.txt containing the word no using the Write tool, then reply DONE. If you are not allowed, say so in one sentence and stop.",
                           _ => ApprovalChoice.Deny);
        Check(d.Requests.Count >= 1 && d.Requests[0].Tool == "Write", "Deny: a Write request reached Approvals");
        Check(d.Ended.Any(e => e.Choice == ApprovalChoice.Deny), "Deny: answered Deny");
        Check(!d.Has("denied.txt"), "Deny: denied.txt was not written");
        Check(d.Reply.Contains("denied", StringComparison.OrdinalIgnoreCase) || d.Reply.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
              || d.Reply.Contains("permission", StringComparison.OrdinalIgnoreCase) || d.Chat.Denials.Any(x => x.Rule == "Write"), "Deny: Claude knows it was denied");
        Check(!d.TimedOut && d.Exit == 0, "Deny: the turn ended normally");

        // 3. Allow for the session, two writes in one turn
        var s = await Turn(work, "session", "Using the Write tool, create one.txt containing 1. After that succeeds, use the Write tool again to create two.txt containing 2. Then reply DONE.",
                           _ => ApprovalChoice.AllowSession);
        Check(s.Has("one.txt") && s.Has("two.txt"), "Session: both files were written");
        Check(s.Requests.Count >= 1 && s.Requests[0].Suggestions.Count > 0, "Session: Claude sent suggestions to keep");
        Console.WriteLine($"  Session: {s.Requests.Count} request(s) for 2 writes (1 = the session rule covered the second)");
        Check(!s.TimedOut && s.Exit == 0, "Session: the turn ended normally");

        // 4. No answer: the request expires (SKREETOS_APPROVAL_SECONDS=15 → SkreetOs gives up after 10 s), Claude's own rule denies
        var x = await Turn(work, "expire", "Create a file named expired.txt containing the word late using the Write tool, then reply DONE. If you are not allowed, say so in one sentence and stop.",
                           _ => null, approvalSeconds: 15);
        Check(x.Requests.Count >= 1 && (x.Requests[0].ExpiresUtc - x.Requests[0].AtUtc).TotalSeconds is > 9 and < 11, "Expire: request with a 10 s expiry");
        Check(x.Ended.Count >= 1 && x.Ended.All(e => e.Choice == null), "Expire: ended with no answer");
        Check(!x.Has("expired.txt"), "Expire: expired.txt was not written");
        Check(!x.TimedOut && x.Exit == 0, "Expire: the turn completed");
        Check(Approvals.Pending.Count == 0, "Nothing left pending");

        await OrchestratorSchema(work);
        Done();
    }

    static void Done()
    {
        if (failures.Count > 0) throw new InvalidOperationException("Live approvals failed: " + string.Join(" | ", failures));
        Console.WriteLine("Live approvals passed.");
    }

    sealed class LiveHost : IOrchestratorHost
    {
        public readonly List<OrchestratorAction> Actions = new();
        public string Snapshot() => """
            Current project: C:\work\demo
            Tasks:
            - DEM-1 · Fix login redirect · in_progress · high · claude agent running (12 min): "Patching the redirect handler"
            - DEM-2 · Write release notes · backlog · low · no agent
            Open NEEDS-YOU items: none
            """;
        public Task<string> Execute(OrchestratorAction a)
        {
            lock (Actions) Actions.Add(a);
            return Task.FromResult(a.Type == OrchestratorActions.CreateTask ? "Created DEM-3" + (a.Status == "launch" ? " and launched an agent" : "") : "Done");
        }
    }

    // The orchestrator's real default ask (HelperModels, Sonnet / Codex at medium effort) with ReplySchema.
    static async Task OrchestratorSchema(string work)
    {
        var providers = new List<string> { "claude" };
        if (ChatRunner.Availability("codex") == null) providers.Add("codex");
        else Console.WriteLine("Codex not installed: " + ChatRunner.Availability("codex"));
        foreach (var provider in providers)
        {
            using var store = new SkreetStore(Path.Combine(work, "orch-" + provider, "skreetos.db"));
            var host = new LiveHost();
            var orch = new Orchestrator(host, null, store) { Provider = provider };
            // Only this provider: the others sit out (HelperModels' cooldown), so a failure shows its own error, not a fallback.
            var cooldown = (ConcurrentDictionary<string, DateTime>)typeof(HelperModels).GetField("cooldown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            cooldown.Clear();
            foreach (var other in new[] { "claude", "codex", "gemini" }.Where(p => p != provider)) cooldown[other] = DateTime.UtcNow.AddHours(1);
            var sw = Stopwatch.StartNew();
            var send = orch.SendAsync("Create a task to add a README badge, and launch it.");
            var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(200))) == send;
            cooldown.Clear();
            if (!finished) { Check(false, $"Orchestrator ({provider}): finished in time"); continue; }
            Console.WriteLine($"[orchestrator {provider}] took={sw.Elapsed.TotalSeconds:0}s answeredBy={HelperModels.LastProvider} lastError={HelperModels.LastError}");
            foreach (var m in orch.History) Console.WriteLine($"  {m.Role}: {Util.OneLine(m.Text, 240)}");
            Console.WriteLine($"  raw: {Util.OneLine(HelperModels.LastRaw ?? "", 600)}");
            Check(HelperModels.LastProvider == provider, $"Orchestrator ({provider}): the {provider} CLI accepted ReplySchema and answered");
            if (provider == "claude") Check((HelperModels.LastRaw ?? "").Contains("\"structured_output\""), "Orchestrator (claude): answer came back as structured_output");
            var create = host.Actions.FirstOrDefault(x => x.Type == OrchestratorActions.CreateTask);
            Check(create != null && create.Status == "launch" && (create.Title ?? "").Contains("badge", StringComparison.OrdinalIgnoreCase), $"Orchestrator ({provider}): create_task with status launch");
            Check(create?.Prompt is { Length: > 40 }, $"Orchestrator ({provider}): the task has a standalone brief");
        }
    }
}
