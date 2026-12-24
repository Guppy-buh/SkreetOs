using SkreetOs;

if (OpenCodeTests.IsFakeCli) Environment.Exit(OpenCodeTests.FakeCli(args));   // started by OpenCodeTests as its OpenCode

Profiles.UseForTests(Profile.Personal);   // ProfileTests.cs tries both; everything else just needs one

if (args.Contains("--opencode") || args.Contains("--opencode-live"))
{
    using var scratch = new ScratchFolder();
    if (args.Contains("--opencode-live")) await OpenCodeLive.Run(scratch.Path); else await OpenCodeTests.Run(scratch.Path, ProviderStatusTests.OpenCode);
    Console.WriteLine("OpenCode checks passed.");
    return;
}

if (args.Contains("--profiles"))
{
    using var scratch = new ScratchFolder();
    await ProfileTests.Run(scratch.Path, () => new RemoteTests.FakeHost());
    Console.WriteLine("Profile checks passed.");
    return;
}
{
    const string head = "0123456789abcdef0123456789abcdef01234567";
    const string main = head + "\trefs/heads/main";
    if (MainUpdates.Detect(main + "\n", null) != head ||
        MainUpdates.Detect(main + "\r\n", new string('b', 40)) != head ||
        MainUpdates.Detect(main, head.ToUpperInvariant()) != null ||
        MainUpdates.Detect(head.ToUpperInvariant() + "\trefs/heads/main", null) != head)
        throw new InvalidOperationException("Main update detection failed");
    foreach (var output in new[] { "", head, head + "\trefs/tags/main", head + "\trefs/heads/Main",
        main + "-backup", main + "\n" + main, "warning\n" + main, main + "\nwarning",
        main[1..], "0" + main, "g" + main[1..], new string('0', 40) + "\trefs/heads/main" })
        if (MainUpdates.Detect(output, null) != null) throw new InvalidOperationException("Invalid ref accepted");
    Console.WriteLine("Main update detection checks passed.");
    {
        var creds = OperatingSystem.IsWindows() ? @"C:\creds" : "/run/credentials/skreetos@personal.service";
        var file = Path.Combine(creds, MainUpdates.CredentialFile);
        string Read(Dictionary<string, string> env, Dictionary<string, string> files) =>
            MainUpdates.ReadCredential(k => env.GetValueOrDefault(k), p => files.TryGetValue(p, out var v) ? v : null);
        var dir = new Dictionary<string, string> { ["CREDENTIALS_DIRECTORY"] = creds };
        var both = new Dictionary<string, string>(dir) { ["SKREETOS_GITHUB_TOKEN"] = "from-env" };
        if (Read(both, new() { [file] = "from-file" }) != "from-env" ||
            Read(dir, new() { [file] = "from-file\n" }) != "from-file" ||
            Read(dir, new() { [file] = "  \r\n" }) != null ||
            Read(dir, new() { [file] = "two\nlines" }) != null ||
            Read(dir, new()) != null ||
            Read(new() { ["CREDENTIALS_DIRECTORY"] = "relative" }, new() { [Path.Combine("relative", MainUpdates.CredentialFile)] = "x" }) != null ||
            Read(new(), new() { [file] = "from-file" }) != null ||
            MainUpdates.ReadCredential(k => k == "CREDENTIALS_DIRECTORY" ? creds : null, _ => throw new UnauthorizedAccessException()) != null)
            throw new InvalidOperationException("Update credential reading failed");
        Console.WriteLine("Update credential checks passed.");
    }
    using (var scratch = new ScratchFolder())
    {
        UpdateStatusTests.Run(scratch.Path);
        await WindowsUpdateTests.Run(scratch.Path);
        Console.WriteLine("Update status and running terminal checks passed.");
    }
    if (args.Contains("--main-updates")) return;
}

if (args.Contains("--themes"))
{
    ThemeTests.Run();
    Console.WriteLine("Theme checks passed.");
    return;
}

if (args.Contains("--cat"))
{
    CatTests.Run();
    Console.WriteLine("Cat checks passed.");
    // --live <folder>: the real window, off-screen, with pictures saved in the folder (CatLive.cs)
    if (Array.IndexOf(args, "--live") is int at && at >= 0 && at + 1 < args.Length) CatLive.Run(args[at + 1]);
    return;
}

if (args.Contains("--status-menu"))
{
    StatusMenuTests.Run();
    Console.WriteLine("Status menu rule checks passed.");
    // One application per process, so it's either the real window or the pane checks.
    // --live <folder>: the real window, off-screen, with pictures saved in the folder (StatusMenuLive.cs)
    if (Array.IndexOf(args, "--live") is int at && at >= 0 && at + 1 < args.Length) StatusMenuLive.Run(args[at + 1]);
    else
    {
        using var scratch = new ScratchFolder();
        ChatPaneIdTests.Run(scratch.Path);
        Console.WriteLine("Status menu pane checks passed.");
    }
    return;
}

if (args.Contains("--agent-limit"))
{
    AgentLimitTests.Run();
    Console.WriteLine("Agent limit checks passed.");
    return;
}

if (args.Contains("--voice"))
{
    VoiceTests.Run();
    Console.WriteLine("Voice checks passed.");
    return;
}

if (args.Contains("--provider-status"))
{
    await ProviderStatusTests.Run();
    Console.WriteLine("Provider status checks passed.");
    if (args.Contains("--live"))   // asks your real CLIs; prints only the label
        foreach (var id in HelperModels.Ids) Console.WriteLine($"{id}: {(await ProviderStatus.Check(id)).Label}");
    return;
}

if (args.Contains("--remote"))
{
    await RemoteTests.Run();
    Console.WriteLine("Phone web server checks passed.");
    return;
}

if (args.Contains("--usage"))
{
    await UsageTests.Run();
    Console.WriteLine("Usage checks passed.");
    if (args.Contains("--live")) await UsageTests.Live();   // this PC's own history files
    return;
}

if (args.Contains("--secrets"))
{
    SecretTests.Run();
    Console.WriteLine("Secret warning checks passed.");
    return;
}

if (args.Contains("--worktree-restore"))
{
    using var scratch = new ScratchFolder();
    try { WorktreeRestoreTests.Run(scratch.Path); }
    finally { foreach (var f in Directory.EnumerateFiles(scratch.Path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); }   // git's read-only objects
    Console.WriteLine("Worktree restore, undo and task cleaner checks passed.");
    return;
}

if (args.Contains("--sync-store"))
{
    using var scratch = new ScratchFolder();
    SyncTests.Run();
    SyncStoreTests.Run(scratch.Path);
    Console.WriteLine("Sync store checks passed.");
    ChatPaneIdTests.Run(scratch.Path);
    Console.WriteLine("Chat pane id checks passed.");
    return;
}

if (args.Contains("--sync-records"))
{
    using var scratch = new ScratchFolder();
    await RecordChecks(scratch.Path, args.SkipWhile(a => a != "--sync-records").Skip(1).FirstOrDefault());
    return;
}

if (Array.IndexOf(args, "--sync-phone") is int phone && phone >= 0)
{
    using var scratch = new ScratchFolder();
    await SyncChatsTests.Show(scratch.Path, int.Parse(args[phone + 1]), new RemoteTests.FakeHost());
    return;
}

if (args.Contains("--sync-pairing"))
{
    using var scratch = new ScratchFolder();
    await PairingChecks(scratch.Path);
    if (Array.IndexOf(args, "--live") is int at && at >= 0 && at + 1 < args.Length)
    {
        using var store = SyncPairingTests.PersonalStore();
        SyncCardLive.Run(args[at + 1], store);
    }
    return;
}

if (args.Contains("--others"))
{
    OthersTests.Run();
    // --live <folder>: with pictures of the window, which is off-screen (OthersLive.cs)
    OthersLive.Run(Array.IndexOf(args, "--live") is int at && at >= 0 && at + 1 < args.Length ? args[at + 1] : null);
    return;
}

if (args.Contains("--dependencies"))
{
    using var scratch = new ScratchFolder();
    DependencyTests.Run(scratch.Path);
    WaitsOnPickerTests.Run(scratch.Path);
    Console.WriteLine("Task dependency checks passed.");
    return;
}

if (args.Contains("--worktrees"))
{
    using var scratch = new ScratchFolder();
    TaskWorktreeTests.Run(scratch.Path);
    // --live <folder>: with pictures of the window, which is off-screen (WorktreeLive.cs)
    WorktreeLive.Run(Array.IndexOf(args, "--live") is int at && at >= 0 && at + 1 < args.Length ? args[at + 1] : null);
    Console.WriteLine("Task worktree checks passed.");
    return;
}

if (args.Contains("--file-links"))
{
    using var scratch = new ScratchFolder();
    FileLinkTests.Run(scratch.Path);
    await FileLinkViewTests.Run(scratch.Path);
    ChatPaneIdTests.Run(scratch.Path, () => FileLinkViewTests.Messages(scratch.Path));
    Console.WriteLine("File link checks passed.");
    return;
}

if (args.Contains("--chat-scroll"))
{
    ChatScrollTests.Run();
    return;
}

if (args.Contains("--server-checks"))
{
    await ServerChecks.Run(Environment.CurrentDirectory);
    Console.WriteLine("Codex approval checks passed.");
    ApprovalTests.Run();
    Console.WriteLine("Claude hook checks passed.");
    return;
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

using var temp = new ScratchFolder();
var root = Directory.CreateDirectory(Path.Combine(temp.Path, "sessions")).FullName;
var source = new CodexSource();
File.WriteAllText(Path.Combine(root, "parent.jsonl"), """
    {"type":"session_meta","payload":{"id":"parent","source":"exec"}}
    {"type":"response_item","payload":{"role":"user","type":"message","content":"Main request"}}
    """);
var child = Path.Combine(root, "child.jsonl");
File.WriteAllText(child, """
    {"type":"session_meta","payload":{"id":"child","source":{"subagent":{"thread_spawn":{"parent_thread_id":"parent","agent_path":"/root/review","agent_nickname":"Ada"}}},"subagent_history_start_ordinal":4}}
    {"type":"session_meta","payload":{"id":"parent"}}
    {"type":"response_item","payload":{"role":"user","type":"message","content":"Main request"}}
    {"type":"token_usage_record","payload":{"thread_token_usage":{"total_tokens":999}}}
    {"type":"response_item","payload":{"type":"agent_message","content":[{"text":"Review this"}]}}
    {"type":"token_usage_record","payload":{"thread_token_usage":{"total_tokens":50},"usage":{"input_tokens":30,"output_tokens":20}}}
    """);
File.WriteAllText(Path.Combine(root, "nested.jsonl"), """
    {"type":"session_meta","payload":{"id":"nested","parent_thread_id":"child","agent_role":"worker"}}
    """);
var sessions = source.List(root);
Check(sessions.Single(s => s.Kind == "chat").Id == "parent", "Chat classification");
var run = sessions.Single(s => s.Id == "child");
Check(run.ParentId == "parent" && run.AgentType == "review" && run.AgentLabel.Contains("Ada"), "Spawn metadata");
Check(run.Title == "Review this" && source.Get(root, run).Single().Text == run.Title, "Inherited messages");
Check(run.Tokens == 50 && run.ContextTokens == 50, "Inherited usage");
Check(sessions.Single(s => s.Id == "nested").ParentId == "child", "Nested parent");
File.AppendAllText(child, "\n" + """{"type":"response_item","payload":{"type":"message","role":"assistant","content":"Done"}}""");
Check(source.List(root).Single(s => s.Id == "child").Messages == 2, "Refresh");
Console.WriteLine("Discovery checks passed.");

string label = null, detail = null;
var activity = new ChatRunner.TurnActivity((l, d) => (label, detail) = (l, d));
var session = new ChatSession();
void Feed(object value, bool claude = false)
{
    var json = System.Text.Json.JsonSerializer.SerializeToElement(value);
    if (claude) ChatRunner.HandleClaude(json, session, _ => { }, activity);
    else ChatRunner.HandleCodex(json, session, _ => { }, activity);
}
var command = "C:\\Program Files\\PowerShell\\pwsh.exe\n" + new string('x', 1200) + "\nEND";
var shell = new { id = "cmd", type = "command_execution", command };
Feed(new { type = "turn.started" });
Feed(new { type = "item.started", item = shell });
Check(label == "Running" && detail == command, "Unclipped Codex command");
Feed(new { type = "item.started", item = new { id = "tool", type = "mcp_tool_call", server = "local", tool = "read_range", arguments = new { range = "Sales!A1" } } });
Check(detail.Contains(command) && detail.Contains("Sales!A1"), "Parallel activity");
Feed(new { type = "item.completed", item = new { id = "tool", type = "mcp_tool_call" } });
Check(detail == command, "Still running");
Feed(new { type = "item.completed", item = new { id = "cmd", type = "command_execution", exit_code = 0 } });
Check(detail == command && label.Contains("exit 0"), "Last command stays visible");
Feed(new { type = "item.completed", item = new { type = "agent_message", text = "Checking results" } });
Check(detail == "Checking results", "Progress update");
Feed(new { type = "turn.completed" });
Check(detail == null, "Clear completed turn");
Feed(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id = "a", name = "PowerShell", input = new { command } } } } }, true);
Check(detail == command, "Full Claude command");
Feed(new { type = "user", message = new { content = new[] { new { type = "tool_result", tool_use_id = "a" } } } }, true);
Check(label == "Last tool" && detail == command, "Claude result");
Feed(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id = "b", name = "Read", input = new { file_path = @"C:\work\src\Chat.cs" } } } } }, true);
Check(detail.Contains(@"C:\work\src\Chat.cs"), "Full Claude path");
Feed(new { type = "result" }, true);
Check(detail == null, "Claude cleared");
Console.WriteLine("Live pane activity checks passed.");
Check(MainWindow.RunningModels(new[] { "Astra" }) == "Astra", "Single active model");
Check(MainWindow.RunningModels(new[] { "Astra", "Opus", "Astra" }) == "Astra ×2 · Opus", "Group busy panes by model");

var pluginRows = Plugin.Shown(Plugin.Catalog.Append(new Plugin("Slack", "") { ChatGptStatus = "Connected" }).ToArray());
Check(pluginRows.Select(p => p.Name).SequenceEqual(new[] {
    "Dropbox", "Gmail", "Google Drive", "Sitetracker - Read Only", "Slack", "Smartsheet US"
}), "Catalog and discovered plugins share one alphabetical list");
Check(pluginRows.Where(p => !p.ChatGptReady).All(p => p.ChatGptAction == "Connect"), "Offer sign-in consistently");
foreach (var plugin in Plugin.Catalog)
{
    var prompt = plugin.Prefix + "find my file";
    Check(Plugin.Prepare("codex", ref prompt) && prompt.Contains("app://" + plugin.CodexId) && prompt.EndsWith("find my file"), "App routing");
    var claudePrompt = plugin.Prefix + "find my file";
    Check(Plugin.Prepare("claude", ref claudePrompt) && claudePrompt.Contains("mcp__claude_ai_") && claudePrompt.EndsWith("find my file"), "Claude connector routing");
}
var regular = "Ask about @Gmail later";
Check(!Plugin.Prepare("codex", ref regular), "Leave normal chat alone");
Console.WriteLine("Plugin checks passed.");
if (args.Contains("--plugin-checks-only")) return;
if (args.Contains("--check-plugins"))
{
    var turn = ChatRunner.PrepareTurn(new ChatSession { Tool = "codex" }, "@Google Drive find a spreadsheet",
        new TurnOptions { Folder = root });
    Check(turn.StartInfo.ArgumentList.Contains("apps") && turn.Prompt.Contains("app://" + Plugin.Catalog.Single(p => p.Name == "Google Drive").CodexId)
        && !turn.StartInfo.ArgumentList.Any(a => a.StartsWith("mcp_servers.")), "Drive uses the native connector");
    var (found, problem) = await Plugin.Discover(root);
    foreach (var p in found) Console.WriteLine($"{p.Name} Claude={p.ClaudeStatus} ChatGPT={p.ChatGptStatus}");
    if (problem != null) Console.WriteLine(problem);
}

// ---------------- Phase 1: domain rules (Domain.cs) ----------------
Check(Domain.CanMove(TaskState.Backlog, TaskState.InProgress, byUser: false), "Start a task");
Check(!Domain.CanMove(TaskState.Resolved, TaskState.InProgress, byUser: false), "Automatic moves can't reopen");
Check(Domain.CanMove(TaskState.Resolved, TaskState.InProgress, byUser: true), "You can reopen");
Check(!Domain.CanMove(TaskState.Backlog, TaskState.Qa, byUser: true), "No skipping to QA");
Check(Domain.CanMove(RunState.Running, RunState.WaitingApproval) && !Domain.CanMove(RunState.Completed, RunState.Running), "Run moves");

var t0 = DateTime.UtcNow;
var best = Domain.Best(new[]
{
    new StatusObservation(ObservationSource.Stream, RunState.Running, t0),
    new StatusObservation(ObservationSource.Hook, RunState.WaitingApproval, t0.AddSeconds(-5)),
}, t0);
Check(best.State == RunState.WaitingApproval, "Hooks outrank stream output");
best = Domain.Best(new[]
{
    new StatusObservation(ObservationSource.Stream, RunState.Running, t0),
    new StatusObservation(ObservationSource.Hook, RunState.WaitingApproval, t0.AddSeconds(-500)),
}, t0);
Check(best.State == RunState.Running, "Expired readings don't count");

var tracker = new RunTracker();
tracker.Move(RunState.Starting);
tracker.Observe(new StatusObservation(ObservationSource.Stream, RunState.Running, DateTime.UtcNow));
Check(tracker.State == RunState.Running, "Output means running");
tracker.Observe(new StatusObservation(ObservationSource.Hook, RunState.WaitingApproval, DateTime.UtcNow, "Asking permission: Write"));
tracker.Observe(new StatusObservation(ObservationSource.Stream, RunState.Running, DateTime.UtcNow));
Check(tracker.State == RunState.WaitingApproval && tracker.Latest.Detail.Contains("Write"), "Output doesn't clear a permission request");
tracker.Observe(new StatusObservation(ObservationSource.Hook, RunState.Running, DateTime.UtcNow));
Check(tracker.State == RunState.Running, "A newer hook reading clears it");
tracker.Finish(0, stoppedByUser: false);
tracker.Observe(new StatusObservation(ObservationSource.Hook, RunState.Running, DateTime.UtcNow));
Check(tracker.State == RunState.Completed, "Finished runs stay finished");
var stopped = new RunTracker();
stopped.Finish(1, stoppedByUser: true);
Check(stopped.State == RunState.Cancelled, "Stopped means cancelled");

var keys = new List<string> { OrderKey.Between(null, null) };
for (int i = 0; i < 40; i++) keys.Add(OrderKey.Between(keys[^1], null));
for (int i = 0; i < 40; i++) keys.Insert(1, OrderKey.Between(keys[0], keys[1]));
for (int i = 0; i < keys.Count - 1; i++) Check(string.CompareOrdinal(keys[i], keys[i + 1]) < 0 && !keys[i].EndsWith("0"), "Order keys sort " + keys[i] + " < " + keys[i + 1]);
Check(string.CompareOrdinal(OrderKey.Between(null, keys[0]), keys[0]) < 0, "Key before the first");
TaskMoveTests.Run();   // the whole task transition table and its messages
Console.WriteLine("Domain checks passed.");

// ---------------- Phase 1: history database (Store.cs) ----------------
int tasksKept;
using (var store = new SkreetStore(Path.Combine(temp.Path, "db", "skreetos.db")))
{
    Check(store.Version == SkreetStore.Migrations.Length, "Migrated");
    var project = store.ProjectFor(Path.Combine(temp.Path, "agent-dashboard"));
    Check(project == store.ProjectFor(Path.Combine(temp.Path, "Agent-Dashboard")), "One project per folder");
    var a = store.CreateTask(project, "Fix tab order");
    var b = store.CreateTask(project, "Add Gemini", "high");
    Check(a.Key == "AGE-001" && b.Key == "AGE-002", "Task keys " + a.Key + " " + b.Key);
    Check(store.MoveTask(a.Id, TaskState.InProgress, byUser: false) && store.MoveTask(a.Id, TaskState.Resolved, byUser: false), "Task moves");
    Check(!store.MoveTask(a.Id, TaskState.InProgress, byUser: false) && store.MoveTask(a.Id, TaskState.InProgress, byUser: true), "Reopen rules");
    TaskMoveTests.RunStore(store, store.ProjectFor(Path.Combine(temp.Path, "moves")));
    tasksKept = store.Db.Query("SELECT 1 FROM tasks").Count + 1;   // and one more below
    var orders = store.Db.Query("SELECT order_key FROM tasks ORDER BY id").Select(r => (string)r["order_key"]).ToList();
    Check(string.CompareOrdinal(orders[0], orders[1]) < 0, "New tasks go last");
    var runId = store.StartRun(1, "claude", null);
    store.UpdateRun(runId, RunState.Running, "abc12345-0000");
    store.Event("hook.PreToolUse", runId, "{\"tool\":\"Write\"}");
    store.UpdateRun(runId, RunState.Completed, exitCode: 0);
    var row = store.Db.Query("SELECT * FROM runs WHERE id=?", runId)[0];
    Check((string)row["state"] == "Completed" && (string)row["session_id"] == "abc12345-0000" && (long)row["exit_code"] == 0 && row["ended_at"] != null, "Run recorded");
    Check(store.Db.Query("SELECT 1 FROM events WHERE run_id=?", runId).Count == 1, "Event recorded");
    var weird = store.CreateTask(project, "Robert'); DROP TABLE tasks;--");
    Check(store.Db.Query("SELECT title FROM tasks WHERE id=?", weird.Id)[0]["title"] as string == "Robert'); DROP TABLE tasks;--", "Parameters, not SQL text");
    Check(SkreetStore.PrefixFor(@"C:\x\1-2") == "TSK" && SkreetStore.PrefixFor(@"C:\x\kairos-ide") == "KAI", "Prefixes");
}
using (var reopened = new SkreetStore(Path.Combine(temp.Path, "db", "skreetos.db")))
    Check(reopened.Db.Query("SELECT 1 FROM tasks").Count == tasksKept, "Data survives reopening");
Console.WriteLine("Store checks passed.");

// ---------------- Phase 2: task queue (Store.Tasks.cs) ----------------
using (var store = new SkreetStore(Path.Combine(temp.Path, "db2", "skreetos.db")))
{
    var folder = Path.Combine(temp.Path, "Queue-Project");
    Directory.CreateDirectory(folder);
    var project = store.ProjectFor(folder);
    var low = store.CreateTask(project, "Tidy readme", "low");
    var high = store.CreateTask(project, "Fix crash on start", "high");
    var med1 = store.CreateTask(project, "Add tests", "medium");
    var med2 = store.CreateTask(project, "Rename panes", "medium");
    store.SetPrompt(high.Id, "The app crashes when the config is empty.");

    var focus = store.ListTasks(false);
    Check(focus.Select(t => t.Key).SequenceEqual(new[] { high.Key, med1.Key, med2.Key, low.Key }), "Focus: priority, then queue order");
    Check(focus[0].Prompt == "The app crashes when the config is empty." && focus[0].ProjectFolder == Path.GetFullPath(folder).TrimEnd('\\'), "Tasks keep their prompt and project");
    store.SetPinned(low.Id, true);
    Check(store.ListTasks(false)[0].Id == low.Id, "Pinned first");
    store.SetPinned(low.Id, false);

    // Drag "Rename panes" above "Add tests": a key between nothing and Add tests.
    var m1 = focus.Single(t => t.Id == med1.Id);
    store.Reorder(med2.Id, null, m1.OrderKey);
    focus = store.ListTasks(false);
    Check(focus.Select(t => t.Id).SequenceEqual(new[] { high.Id, med2.Id, med1.Id, low.Id }), "Reorder within a priority");
    var key = store.Reorder(med1.Id, focus[1].OrderKey, focus[0].OrderKey);   // swapped arguments are put in order
    Check(string.CompareOrdinal(key, focus[1].OrderKey) > 0 && string.CompareOrdinal(key, focus[0].OrderKey) < 0, "Reorder sorts its bounds");

    store.SetPriority(low.Id, "urgent!");
    Check(store.GetTask(low.Id).Priority == "low", "Unknown priorities are ignored");
    store.Rename(low.Id, "Tidy the README\nand the docs", "Docs read well.");
    var renamed = store.GetTask(low.Id);
    Check(renamed.Title == "Tidy the README and the docs" && renamed.Summary == "Docs read well.", "Rename keeps one line: " + renamed.Title);

    var agent = store.AddAgent(high.Id, "claude", "haiku", null, "acceptEdits", folder, "Fix crash on start");
    store.UpdateAgent(agent, sessionId: "abc12345-0000");
    store.UpdateAgent(agent, activity: "Reading the config loader");
    var withAgent = store.GetTask(high.Id);
    Check(withAgent.Agents.Count == 1 && withAgent.Agents[0].SessionId == "abc12345-0000" && withAgent.Agents[0].Activity == "Reading the config loader", "Agent rows keep session and activity");
    Check(store.TaskOfAgent(agent) == high.Id && store.Counts() == (4, 1), "Counts");

    Check(store.TaskNamedIn("Continue " + high.Key + " and add a test")?.Id == high.Id, "Prompt names a task");
    Check(store.TaskNamedIn("no key here, or ABC-12, or que-001") == null, "No task named");

    // Schedules: a one-off fires once, a repeat moves on, closed tasks never fire.
    var now = new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);
    store.AddSchedule(med1.Id, now.AddMinutes(-1), "none", "claude", null, null, "auto");
    store.AddSchedule(med2.Id, now.AddHours(-26), "daily", "codex", null, null, "workspace-write");
    store.AddSchedule(low.Id, now.AddMinutes(30), "none", "claude", null, null, "auto");
    store.AddSchedule(high.Id, now.AddMinutes(-5), "hourly", "claude", null, null, "auto");
    store.MoveTask(high.Id, TaskState.Cancelled, byUser: true);
    var due = store.ClaimDue(now);
    Check(due.Select(d => d.TaskId).OrderBy(x => x).SequenceEqual(new[] { med1.Id, med2.Id }.OrderBy(x => x)), "Due schedules claimed");
    Check(store.ClaimDue(now).Count == 0, "Claimed schedules don't fire twice");
    var daily = store.ListTasks(false).Single(t => t.Id == med2.Id).NextSchedule;
    Check(daily != null && daily.FireUtc > now && daily.FireUtc <= now.AddDays(1) && daily.Repeat == "daily", "A missed daily run fires once and moves on");
    Check(store.ListTasks(false).Single(t => t.Id == med1.Id).NextSchedule == null, "One-off switched off");
    Check(store.NextFire() == now.AddMinutes(30) || store.NextFire() == daily.FireUtc, "Next fire");
    store.CancelSchedules(low.Id);
    Check(store.ListTasks(false).Single(t => t.Id == low.Id).NextSchedule == null, "Cancel schedules");
    Check(store.ListTasks(true).Single().Id == high.Id, "Completed list");
}
var friday = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Local).ToUniversalTime();
Check(SkreetStore.NextAfter(friday, "weekdays", friday).ToLocalTime() == new DateTime(2026, 12, 21, 9, 0, 0), "Weekdays skip the weekend");
Check(SkreetStore.NextAfter(friday, "weekly", friday.AddDays(8)).ToLocalTime() == new DateTime(2027, 1, 1, 9, 0, 0), "Weekly skips missed weeks");
Check(SkreetStore.NextAfter(friday, "hourly", friday.AddMinutes(90)).ToLocalTime() == new DateTime(2026, 12, 18, 11, 0, 0), "Hourly");
var named = HelperModels.TaskFrom(System.Text.Json.JsonDocument.Parse("{\"title\":\"fix tab order in settings.\",\"priority\":\"urgent\",\"summary\":\"Tabs go in order.\"}").RootElement);
Check(named is { } n1 && n1.Title == "Fix tab order in settings" && n1.Priority == "medium" && n1.Summary == "Tabs go in order.", "Task naming cleanup");
Check(HelperModels.TaskFrom(System.Text.Json.JsonDocument.Parse("{\"title\":\"ok\",\"priority\":\"high\",\"summary\":\"\"}").RootElement) == null, "Too-short titles are no answer");
Console.WriteLine("Task queue checks passed.");

TurnProbeTests.Run(temp.Path); Console.WriteLine("Turn probe checks passed.");
ThemeTests.Run(); Console.WriteLine("Theme checks passed.");
StatusMenuTests.Run(); Console.WriteLine("Status menu checks passed.");
UiExtrasTests.Run(temp.Path); Console.WriteLine("Interface extras checks passed.");
VoiceTests.Run(); Console.WriteLine("Voice checks passed.");
FileLinkTests.Run(temp.Path); Console.WriteLine("File link checks passed.");
CatTests.Run(); Console.WriteLine("Cat checks passed.");
ConPtyTests.Run(temp.Path); Console.WriteLine("ConPTY checks passed.");
TerminalTests.Run(); Console.WriteLine("Terminal emulator checks passed.");
TerminalViewTests.Run(); Console.WriteLine("Terminal view checks passed.");
TerminalE2ETests.Run(temp.Path); Console.WriteLine("Terminal end-to-end checks passed.");

ApprovalTests.Run(); Console.WriteLine("Approval checks passed.");
OrchestratorTests.Run(temp.Path); Console.WriteLine("Orchestrator checks passed.");
DbBackupTests.Run(temp.Path); Console.WriteLine("Database backup checks passed.");
SyncStoreTests.Run(temp.Path); Console.WriteLine("Sync store checks passed.");
await RecordChecks(temp.Path);
await PairingChecks(temp.Path);
SyncTests.Run();
await ProfileTests.Run(temp.Path, () => new RemoteTests.FakeHost()); Console.WriteLine("Profile checks passed.");
SecretTests.Run(); Console.WriteLine("Secret warning checks passed.");
OthersTests.Run();
ContextTests.Run(temp.Path); Console.WriteLine("Context engine checks passed.");
TaskLaunchTests.Run(temp.Path); Console.WriteLine("New task launch queue checks passed.");
DependencyTests.Run(temp.Path); WaitsOnPickerTests.Run(temp.Path); Console.WriteLine("Task dependency checks passed.");

// ---------------- Phase 3: worktrees and review (Git.cs) ----------------
if (Git.Available)
{
    Git.WorktreeRoot = Path.Combine(temp.Path, "worktrees");
    WorktreeArchive.Root = Path.Combine(temp.Path, "worktree-archives");   // removals archive first: never into your own ~/.skreetos
    var repo = Path.Combine(temp.Path, "git-repo");
    Directory.CreateDirectory(Path.Combine(repo, "app"));
    Git.Run(repo, "init", "-q", "-b", "main");
    Git.Run(repo, "config", "user.name", "Test");
    Git.Run(repo, "config", "user.email", "test@localhost");
    File.WriteAllText(Path.Combine(repo, "app", "a.txt"), "one\ntwo\nthree\n");
    File.WriteAllText(Path.Combine(repo, "b.txt"), "keep\n");
    Git.Run(repo, "add", "-A");
    Git.Run(repo, "commit", "-q", "-m", "start");
    Check(Git.RepoRoot(Path.Combine(repo, "app")) == Path.GetFullPath(repo).TrimEnd('\\'), "Repo root from a subfolder");
    Check(Git.RepoRoot(temp.Path) == null || Git.RepoRoot(temp.Path) != Path.GetFullPath(repo), "Not a repo");
    Check(Git.CurrentBranch(repo) == "main", "Current branch");

    var wt = Git.CreateWorktree(repo, "GIT-001");
    Check(Directory.Exists(wt.Path) && wt.Branch == "skreetos/GIT-001" && wt.BaseBranch == "main" && wt.BaseCommit == Git.Head(repo), "Worktree made");
    Check(Git.CreateWorktree(repo, "GIT-001").Branch == "skreetos/GIT-001-2", "A second worktree gets its own branch");
    Check(Git.Changes(wt.Path, wt.BaseCommit).Count == 0, "No changes yet");

    File.WriteAllText(Path.Combine(wt.Path, "app", "a.txt"), "one\n2\nthree\nfour\n");
    File.Delete(Path.Combine(wt.Path, "b.txt"));
    File.WriteAllText(Path.Combine(wt.Path, "new file.txt"), "hello\nworld\n");
    var changes = Git.Changes(wt.Path, wt.BaseCommit);
    Check(changes.Select(c => c.Path + ":" + c.Kind).SequenceEqual(new[] { "app/a.txt:M", "b.txt:D", "new file.txt:?" }), "Changes: " + string.Join(",", changes.Select(c => c.Path + ":" + c.Kind)));
    var a = changes[0];
    Check(a.Added == 2 && a.Removed == 1 && changes[2].Added == 2, "Line counts");
    var diff = Git.Diff(wt.Path, wt.BaseCommit, a);
    Check(diff.Contains("-two") && diff.Contains("+2") && diff.Contains("+four"), "File diff");
    Check(Git.Diff(wt.Path, wt.BaseCommit, changes[2]).Contains("+hello"), "New file diff");
    Check(Git.Changes(repo, Git.Head(repo)).Count == 0, "Your checkout isn't touched");

    // Commit and merge, then clean up.
    Check(Git.CommitAll(wt.Path, "GIT-001: change a") == null && Git.CommitAll(wt.Path, "nothing") == null, "Commit all (and nothing to commit)");
    Check(Git.Changes(wt.Path, wt.BaseCommit).Count == 3, "Committed changes still show against the base");
    Check(Git.Merge(repo, wt.Branch, "develop", "m").Contains("not develop"), "Merge needs the base branch checked out");
    Check(Git.Merge(repo, wt.Branch, "main", "Merge GIT-001") == null && File.ReadAllText(Path.Combine(repo, "app", "a.txt")).Contains("four") && File.Exists(Path.Combine(repo, "new file.txt")), "Merged");
    var removedWt = Git.RemoveWorktree(repo, wt.Path, wt.Branch, "main", deleteBranch: true);
    Check(removedWt.Problem == null && removedWt.Removed && removedWt.BranchDeleted && !Directory.Exists(wt.Path) && !Git.BranchExists(repo, wt.Branch), "Worktree and branch removed");

    // A conflicting merge is undone.
    var wt2 = Git.CreateWorktree(repo, "GIT-002");
    File.WriteAllText(Path.Combine(wt2.Path, "app", "a.txt"), "theirs\n");
    Git.CommitAll(wt2.Path, "theirs");
    File.WriteAllText(Path.Combine(repo, "app", "a.txt"), "ours\n");
    Git.Run(repo, "commit", "-q", "-am", "ours");
    var conflict = Git.Merge(repo, wt2.Branch, "main", "Merge GIT-002");
    Check(conflict != null && conflict.Contains("undone") && File.ReadAllText(Path.Combine(repo, "app", "a.txt")).Trim() == "ours" && Git.Changes(repo, Git.Head(repo)).Count == 0, "Conflicts are undone");

    using var store = new SkreetStore(Path.Combine(temp.Path, "db3", "skreetos.db"));
    var task = store.CreateTask(store.ProjectFor(Path.Combine(repo, "app")), "Change a");
    store.SetWorktree(task.Id, wt2.Path, wt2.Branch, wt2.BaseBranch, wt2.BaseCommit);
    var loaded = store.GetTask(task.Id);
    Check(loaded.Worktree == wt2.Path && loaded.Branch == wt2.Branch && loaded.BaseCommit == wt2.BaseCommit && loaded.WorkFolder == wt2.Path, "Task keeps its worktree");
    Check(store.TasksWithWorktrees().Single().Id == task.Id, "Review list");
    store.ClearWorktree(task.Id);
    Check(store.GetTask(task.Id).Worktree == null && store.TasksWithWorktrees().Count == 0, "Worktree cleared");
    var kept = Git.RemoveWorktree(repo, wt2.Path, wt2.Branch, "main", deleteBranch: true);
    Check(kept.Removed && !kept.BranchDeleted && Git.BranchExists(repo, wt2.Branch) && kept.Problem.Contains("kept"), "An unmerged branch is never force-deleted: " + kept.Problem);
    Git.Run(repo, "branch", "-D", wt2.Branch);

    // Paths: the worktree itself or any folder inside it counts as using it.
    Check(Git.IsSameOrUnder(@"C:\wt\GIT-1", @"c:\WT\git-1\") && Git.IsSameOrUnder(@"C:/wt/GIT-1/src/x", @"C:\wt\GIT-1")
        && !Git.IsSameOrUnder(@"C:\wt\GIT-10", @"C:\wt\GIT-1") && !Git.IsSameOrUnder(@"C:\wt", @"C:\wt\GIT-1")
        && !Git.IsSameOrUnder(null, @"C:\wt") && !Git.IsSameOrUnder(@"C:\wt", null), "Same-or-under path check");

    // An agent switched branch inside its worktree: Merge refuses, and nothing is committed, merged or deleted.
    var wt3 = Git.CreateWorktree(repo, "GIT-003");
    Git.Run(wt3.Path, "checkout", "-q", "-b", "agent-side-branch");
    File.WriteAllText(Path.Combine(wt3.Path, "side.txt"), "work\n");
    var mainBefore = Git.Head(repo);
    var switched = Git.MergeTask(repo, wt3.Path, wt3.Branch, "main", "c", "m");
    Check(!switched.Merged && switched.Problem.Contains("agent-side-branch") && switched.Problem.Contains(wt3.Branch), "Branch-switched worktree refused: " + switched.Problem);
    Check(Git.Head(repo) == mainBefore && Directory.Exists(wt3.Path) && File.Exists(Path.Combine(wt3.Path, "side.txt"))
        && Git.BranchExists(repo, wt3.Branch) && Git.BranchExists(repo, "agent-side-branch"), "Nothing lost after the refusal");

    // Back on its branch, but your checkout has uncommitted changes: refused too.
    Git.Run(wt3.Path, "checkout", "-q", wt3.Branch);
    File.WriteAllText(Path.Combine(repo, "app", "a.txt"), "dirty\n");
    var dirty = Git.MergeTask(repo, wt3.Path, wt3.Branch, "main", "c", "m");
    Check(!dirty.Merged && dirty.Problem.Contains("uncommitted") && dirty.Problem.Contains("app/a.txt") && Git.Head(repo) == mainBefore, "Dirty checkout refused: " + dirty.Problem);
    Check(Git.Merge(repo, wt3.Branch, "main", "m").Contains("uncommitted"), "Merge alone refuses a dirty checkout");
    Git.Run(repo, "checkout", "--", "app/a.txt");

    // A folder that's open (a terminal's shell on Windows) makes removal fail: Merge reports it, the branch is kept,
    // and git still knows the worktree so it can be cleaned up later.
    var busyDir = Directory.CreateDirectory(Path.Combine(wt3.Path, "sub")).FullName;
    File.WriteAllText(Path.Combine(busyDir, "held.txt"), "x");
    Check(Git.CommitAll(wt3.Path, "GIT-003: side") == null, "Commit before holding a file open");
    Git.MergeResult held;
    using (File.Open(Path.Combine(busyDir, "held.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))   // readable, not deletable
        held = Git.MergeTask(repo, wt3.Path, wt3.Branch, "main", "GIT-003: side", "Merge GIT-003");
    Check(held.Merged && File.Exists(Path.Combine(repo, "side.txt")), "Merged before the removal failed");
    Check(!held.Removed && held.Problem != null && held.Problem.Contains("kept") && Git.BranchExists(repo, wt3.Branch), "Failed removal isn't success and keeps the branch: " + held.Problem);
    Check(Git.IsRegisteredWorktree(repo, wt3.Path) || !Directory.Exists(wt3.Path) || Directory.EnumerateFileSystemEntries(wt3.Path).Any(), "Leftover worktree is reported");
    // Once the folder is free, removing again finishes the job and (the work being merged) deletes the branch.
    var retry = Git.RemoveWorktree(repo, wt3.Path, wt3.Branch, "main", deleteBranch: true);
    Check(retry.Removed && retry.BranchDeleted && retry.Problem == null && !Directory.Exists(wt3.Path) && !Git.IsRegisteredWorktree(repo, wt3.Path), "Retry cleans up: " + retry.Problem);
    Git.Run(repo, "branch", "-D", "agent-side-branch");

    // The happy path through MergeTask.
    var wt4 = Git.CreateWorktree(repo, "GIT-004");
    File.WriteAllText(Path.Combine(wt4.Path, "four.txt"), "4\n");
    var ok = Git.MergeTask(repo, wt4.Path, wt4.Branch, "main", "GIT-004: four", "Merge GIT-004");
    Check(ok.Merged && ok.Removed && ok.Problem == null && File.Exists(Path.Combine(repo, "four.txt")) && !Git.BranchExists(repo, wt4.Branch) && !Directory.Exists(wt4.Path), "MergeTask: " + ok.Problem);
    Check(WorktreeArchive.List().Count > 0, "Removals above were archived");

    WorktreeArchiveTests.Run(temp.Path); Console.WriteLine("Worktree archive and auto-clean checks passed.");
    WorktreeRestoreTests.Run(temp.Path); Console.WriteLine("Worktree restore, undo and task cleaner checks passed.");
    TaskWorktreeTests.Run(temp.Path); Console.WriteLine("Task worktree checks passed.");
    foreach (var f in Directory.EnumerateFiles(temp.Path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);   // git's read-only objects
    Console.WriteLine("Git checks passed.");
}
else Console.WriteLine("Git not installed: worktree checks skipped.");

// ---------------- Phase 1: providers (Providers.cs) ----------------
Check(Providers.All.Select(p => p.Id).SequenceEqual(new[] { "claude", "codex", "gemini", "opencode" }), "Provider list");
Check(ChatRunner.Availability("nope") != null && Providers.All.All(p => ChatRunner.Availability(p.Id) == p.Availability()), "Availability passes through (null = ready)");
if (ChatRunner.ClaudeExe() != null) Check(ChatRunner.Availability("claude") == null, "Claude ready");
foreach (var p in Providers.All)
{
    Check(p.Permissions.Any(x => x.Id == p.DefaultPermission) && p.Permissions.Any(x => x.Id == p.UnattendedPermission), p.Id + " permissions");
    Check(Scanner.Sources.Any(s => s.Id == p.Id), p.Id + " has a history source");
}
var gemini = (GeminiProvider)Providers.Get("gemini");
var gchat = new ChatSession { Tool = "gemini" };
var gmessages = new List<ChatMessage>();
string glabel = null, gdetail = null;
var gactivity = new ChatRunner.TurnActivity((l, d) => (glabel, gdetail) = (l, d));
void GFeed(object value) => gemini.Handle(System.Text.Json.JsonSerializer.SerializeToElement(value), gchat, gmessages.Add, gactivity);
GFeed(new { type = "init", session_id = "5e1d2c3b-aaaa-bbbb-cccc-1234567890ab", model = "gemini-3-pro" });
Check(gchat.SessionId == "5e1d2c3b-aaaa-bbbb-cccc-1234567890ab", "Gemini session id");
GFeed(new { type = "message", role = "user", content = "hi" });
GFeed(new { type = "message", role = "assistant", content = "Hel", delta = true });
GFeed(new { type = "message", role = "assistant", content = "lo", delta = true });
Check(gmessages.Count == 0, "Gemini pieces wait");
GFeed(new { type = "tool_use", tool_name = "read_file", tool_id = "t1", parameters = new { path = "a.txt" } });
Check(gmessages.Count == 2 && gmessages[0].Text == "Hello" && gmessages[0].Model == "gemini-3-pro" && gmessages[1].Tools[0].Name == "read_file", "Gemini text, then tool");
Check(glabel == "Running" && gdetail.Contains("a.txt"), "Gemini tool activity");
GFeed(new { type = "tool_use", tool_name = "write_todos", tool_id = "t2", parameters = new { todos = new[] { new { description = "Plan", status = "completed" }, new { description = "Build", status = "in_progress" } } } });
Check(gchat.Plan.Count == 2 && gchat.Plan[1].Status == "in_progress", "Gemini plan");
GFeed(new { type = "tool_result", tool_id = "t1", status = "success", output = "x" });
GFeed(new { type = "message", role = "assistant", content = "Done", delta = true });
gemini.Finish(gchat, gmessages.Add);
Check(gmessages.Last().Text == "Done", "Gemini flushes at the end");
GFeed(new { type = "result", status = "success", stats = new { input_tokens = 120, output_tokens = 30 } });
Check(gchat.TokensIn == 120 && gchat.TokensOut == 30 && gdetail == null, "Gemini usage");
GFeed(new { type = "error", severity = "warning", message = "slow" });
GFeed(new { type = "result", status = "error", error = new { message = "quota" } });
Check(gmessages.Last().Text.Contains("quota") && !gmessages.Any(m => (m.Text ?? "").Contains("slow")), "Gemini errors, not warnings");

var claudeTurn = ChatRunner.PrepareTurn(new ChatSession { Tool = "claude" }, "hello", new TurnOptions { Folder = root, Permission = "acceptEdits", HookToken = "TOKEN" });
var claudeArgs = claudeTurn.StartInfo.ArgumentList.ToList();
Check(claudeArgs.Contains("acceptEdits") && claudeTurn.Prompt == "hello", "Claude arguments");
// Prompts go in as UTF-8 without a BOM, not the console's code page (Codex rejected the orchestrator's "→" otherwise).
static bool Utf8Stdin(System.Diagnostics.ProcessStartInfo p) => p.StandardInputEncoding is System.Text.UTF8Encoding u && u.GetPreamble().Length == 0;
Check(Utf8Stdin(claudeTurn.StartInfo) && Utf8Stdin(HelperModels.Start("node.exe")), "CLI prompts are written as UTF-8");
Check(claudeArgs.Contains("--settings") == (StatusPipe.ClaudeHookSettings() != null), "Hooks only with the pipe and hook program");   // both are up after ApprovalTests
if (ChatRunner.Availability("gemini") == null)
{
    var g = ChatRunner.PrepareTurn(new ChatSession { Tool = "gemini", SessionId = "5e1d2c3b-aaaa-bbbb-cccc-1234567890ab" }, "hi",
        new TurnOptions { Folder = root, Permission = "yolo", Model = "flash", Context = "- Use pnpm", AddDirs = new() { temp.Path } });
    var ga = g.StartInfo.ArgumentList.ToList();
    Check(ga.Contains("--resume") && ga.Contains("yolo") && ga.Contains("flash") && ga.Contains("stream-json") && ga.Contains(temp.Path), "Gemini arguments");
    Check(g.Prompt == "hi", "Gemini context only on new chats");
    var unattended = ChatRunner.PrepareTurn(new ChatSession { Tool = "gemini" }, "hi", new TurnOptions { Folder = root, Permission = "yolo", Unattended = true });
    Check(unattended.StartInfo.ArgumentList.Contains("plan") && !unattended.StartInfo.ArgumentList.Contains("yolo"), "Unattended Gemini is plan-only");
}
else Console.WriteLine("Gemini CLI not installed: " + ChatRunner.Availability("gemini"));
await OpenCodeTests.Run(temp.Path, ProviderStatusTests.OpenCode);
Console.WriteLine("Provider checks passed.");

// ---------------- Phase 1: status hooks and helper models ----------------
var heard = new List<HookEvent>();
var token = StatusPipe.NewToken(heard.Add);
Check(StatusPipe.Dispatch("{\"token\":\"" + token + "\",\"event\":\"PermissionRequest\",\"tool\":\"Write\",\"detail\":\"notes.md\"}"), "Report accepted");
Check(!StatusPipe.Dispatch("{\"token\":\"wrong\",\"event\":\"PermissionRequest\"}"), "Unknown token dropped");
Check(!StatusPipe.Dispatch("{\"token\":\"" + token + "\",\"event\":\"Exfiltrate\"}"), "Unknown event dropped");
Check(!StatusPipe.Dispatch("not json"), "Garbage dropped");
Check(heard.Count == 1 && StatusPipe.Reading(heard[0]) is { State: RunState.WaitingApproval } r && r.Activity.Contains("notes.md"), "Permission request reading");
StatusPipe.Release(token);
Check(!StatusPipe.Dispatch("{\"token\":\"" + token + "\",\"event\":\"Stop\"}"), "Released token dropped");
Check(StatusPipe.Reading(new HookEvent("PreToolUse", "Bash", null, null, null, "npm test"))?.State == RunState.Running, "Tool use reading");

Check(HelperModels.Parse("claude", "{\"is_error\":false,\"structured_output\":{\"status\":\"Fixing tabs\"}}") is { } h1 && Util.Str(h1, "status") == "Fixing tabs", "Claude structured output");
Check(HelperModels.Parse("claude", "{\"result\":\"```json\\n{\\\"status\\\":\\\"Adding tests\\\"}\\n```\"}") is { } h2 && Util.Str(h2, "status") == "Adding tests", "Claude text fallback");
Check(HelperModels.Parse("gemini", "{\"response\":\"{\\\"status\\\":\\\"Reading logs\\\"}\"}") is { } h3 && Util.Str(h3, "status") == "Reading logs", "Gemini JSON reply");
Check(HelperModels.Parse("codex", "{\"status\":\"Refactoring panes\"}") is { } h4 && Util.Str(h4, "status") == "Refactoring panes", "Codex output file");
Check(HelperModels.Parse("claude", "{\"is_error\":true}") == null && HelperModels.Parse("codex", "nope") == null, "Failures give nothing");
Check(HelperModels.CleanPhrase("  \"fixing the tab order.\" ") == "Fixing the tab order" && HelperModels.CleanPhrase("ok") == null, "Phrase cleanup");
// Cooldowns: only limits and refusals, never blips.
Check(new[] { "Claude AI usage limit reached|1766100000", "429 Too Many Requests", "RESOURCE_EXHAUSTED: quota exceeded", "Invalid API key · Please run /login",
              "Error: status 403", "You exceeded your current quota", "Your credit balance is too low", "rate_limit_error" }.All(HelperModels.IsLimit), "Limits and refusals cool down");
Check(!new[] { "fetch failed: ECONNRESET", "connect ETIMEDOUT 1.2.3.4:443", "connect ECONNREFUSED 127.0.0.1:443", "getaddrinfo ENOTFOUND api.anthropic.com",
               "exit code -1073741819", "socket hang up", "", null }.Any(HelperModels.IsLimit), "Network errors, timeouts and crashes don't");
Check(HelperModels.ClaudeError("claude", "{\"is_error\":true,\"result\":\"Claude AI usage limit reached\"}") == "Claude AI usage limit reached"
      && HelperModels.ClaudeError("claude", "{\"is_error\":false,\"result\":\"quota\"}") == null && HelperModels.ClaudeError("gemini", "{\"is_error\":true}") == null, "Claude error text");

// npm .cmd shims (CliLauncher.cs): claude.cmd runs its target directly; anything else goes through cmd.exe, quoted.
{
    var npm = Directory.CreateDirectory(Path.Combine(temp.Path, "npm")).FullName;
    var pkg = Directory.CreateDirectory(Path.Combine(npm, "node_modules", "@anthropic-ai", "claude-code")).FullName;
    File.WriteAllText(Path.Combine(pkg, "cli.js"), "");
    File.WriteAllText(Path.Combine(npm, "claude.cmd"),
        "@ECHO off\r\nGOTO start\r\n:find_dp0\r\nSET dp0=%~dp0\r\nEXIT /b\r\n:start\r\nSETLOCAL\r\nCALL :find_dp0\r\n\r\nIF EXIST \"%dp0%\\node.exe\" (\r\n  SET \"_prog=%dp0%\\node.exe\"\r\n) ELSE (\r\n  SET \"_prog=node\"\r\n  SET PATHEXT=%PATHEXT:;.JS;=;%\r\n)\r\n\r\n" +
        "endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & \"%_prog%\"  \"%dp0%\\node_modules\\@anthropic-ai\\claude-code\\cli.js\" %*\r\n");
    Check(CliLauncher.Resolve(Path.Combine(npm, "claude.cmd")) == Path.Combine(pkg, "cli.js"), "npm shim target");
    File.WriteAllText(Path.Combine(pkg, "claude.exe"), "");
    File.WriteAllText(Path.Combine(npm, "claudex.cmd"), "@ECHO off\r\n\"%~dp0\\node_modules\\@anthropic-ai\\claude-code\\claude.exe\"   %*\r\n");
    var exeShim = new System.Diagnostics.ProcessStartInfo(Path.Combine(npm, "claudex.cmd")) { ArgumentList = { "-p" } };
    CliLauncher.Prepare(exeShim);
    Check(exeShim.FileName == Path.Combine(pkg, "claude.exe") && exeShim.ArgumentList.SequenceEqual(new[] { "-p" }), "A shim of an .exe runs the .exe");
    if (EccTools.FindNode() is string nodeExe)
    {
        var jsShim = new System.Diagnostics.ProcessStartInfo(Path.Combine(npm, "claude.cmd")) { ArgumentList = { "-p", "--model", "haiku" } };
        CliLauncher.Prepare(jsShim);
        Check(jsShim.FileName == nodeExe && jsShim.ArgumentList.SequenceEqual(new[] { Path.Combine(pkg, "cli.js"), "-p", "--model", "haiku" }), "A shim of a script runs node directly");

        // A batch file we can't read through goes through cmd.exe; every argument must arrive exactly.
        File.WriteAllText(Path.Combine(npm, "args.js"), "process.stdout.write(JSON.stringify(process.argv.slice(2)))");
        File.WriteAllText(Path.Combine(npm, "odd tool.cmd"), "@set S=args.js\r\n@\"%NODE_EXE%\" \"%~dp0%S%\" %*\r\n");
        var tricky = new[] { "plain", "two words", "say \"hi\"", "100%", "%PATH%", "a&b|c<d>e^f", "!bang!", "trail\\", "back\\\"slash", "", "(x); y, z" };
        var batch = new System.Diagnostics.ProcessStartInfo(Path.Combine(npm, "odd tool.cmd")) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in tricky) batch.ArgumentList.Add(a);
        batch.Environment["NODE_EXE"] = nodeExe;
        CliLauncher.Prepare(batch);
        Check(batch.FileName.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) && batch.ArgumentList.Count == 0, "Other batch files go through cmd.exe");
        using var echo = System.Diagnostics.Process.Start(batch)!;
        var echoed = echo.StandardOutput.ReadToEnd();
        echo.WaitForExit();
        var got = System.Text.Json.JsonSerializer.Deserialize<string[]>(echoed.Trim() == "" ? "[]" : echoed) ?? Array.Empty<string>();
        Check(got.SequenceEqual(tricky), "cmd.exe arguments arrive intact: " + echoed);
    }
}
Console.WriteLine("Hook and helper checks passed.");
await ProviderStatusTests.Run();
Console.WriteLine("Provider status checks passed.");
await RemoteTests.Run();
Console.WriteLine("Phone web server checks passed.");
await UsageTests.Run();
Console.WriteLine("Usage checks passed.");
if (args.Contains("--live-helper"))
    Console.WriteLine("Live helper: " + (await HelperModels.StatusPhrase("Please fix the tab order on the settings page and add a test") ?? "(no answer) " + HelperModels.LastError));


if (args.Contains("--live"))
{
    var cfg = AppConfig.Load();
    Console.WriteLine($"Settings found={File.Exists(AppConfig.FilePath)}, configured sources={cfg.Sources.Count}");
    if (Array.IndexOf(args, "--home") is int i && i >= 0 && i + 1 < args.Length)
    {
        cfg.For("codex").Enabled = cfg.For("claude").Enabled = true;
        cfg.For("codex").Path = Path.Combine(args[i+1], ".codex", "sessions");
        cfg.For("claude").Path = Path.Combine(args[i+1], ".claude", "projects");
    }
    var scan = Scanner.Scan(cfg);
    foreach (var status in scan.Statuses.Where(x => x.Enabled))
        Console.WriteLine($"{status.Id} chats={status.Chats} runs={status.Subagents} error={status.Error}");
    var codex = scan.Sessions.Where(x => x.Source == "codex").ToList();
    var ids = codex.Select(x => x.Id).ToHashSet();
    foreach (var group in codex.Where(x => x.Kind == "subagent").GroupBy(x => x.AgentType))
        Console.WriteLine($"{group.Key} runs={group.Count()} tasks={group.Count(x => x.Title != "(no messages yet)")} linked={group.Count(x => ids.Contains(x.ParentId))}");
    Console.WriteLine($"Distinct Codex IDs {ids.Count}/{codex.Count}, linked runs {codex.Count(x => ids.Contains(x.ParentId))}");
    if (!args.Contains("--home"))
        Console.WriteLine($"Definitions {Scanner.AgentDefinitions(cfg).Count}, skills {Scanner.SkillDefinitions(cfg).Count}");
}

// Live: a real Claude turn (Haiku) through ChatRunner with SkreetOs's status hooks. Needs SkreetOs.Hook.exe next to this test.
if (args.Contains("--live-hooks"))
{
    StatusPipe.Start();
    HookGuard.TestHook = Path.Combine(AppContext.BaseDirectory, "SkreetOs.Hook.exe");   // a test build has no pinned hook hash
    var events = new System.Collections.Concurrent.ConcurrentQueue<HookEvent>();
    var hookToken = StatusPipe.NewToken(events.Enqueue);
    var work = Directory.CreateDirectory(Path.Combine(temp.Path, "hookwork")).FullName;
    Environment.SetEnvironmentVariable("SKREETOS_APPROVAL_SECONDS", "10");   // nobody answers here: the request expires, Claude refuses
    var liveChat = new ChatSession { Tool = "claude" };
    var replies = new List<ChatMessage>();
    var exit = await ChatRunner.RunTurn(liveChat, "Create a file named probe.txt here containing the word hi, using the Write tool.",
        new TurnOptions { Folder = work, Model = "haiku", Permission = "manual", HookToken = hookToken },
        m => { lock (replies) replies.Add(m); }, (_, _) => { }, _ => { }, _ => { });
    await Task.Delay(1500);
    StatusPipe.Release(hookToken);
    Console.WriteLine($"Live hooks: exit={exit} events={string.Join(", ", events.Select(e => e.Event + (e.Tool != null ? "(" + e.Tool + ")" : "")))}");
    Check(events.Any(e => e.Event == "PreToolUse") && events.Any(e => e.Event == "PermissionRequest" && e.Tool == "Write"), "Hooks reached SkreetOs");
    Check(!File.Exists(Path.Combine(work, "probe.txt")), "Ask-first still refused the write");
}

// Live: Phase 5 approvals and the orchestrator's schema against the real CLIs (tests\LiveApprovals.cs).
if (args.Contains("--live-approvals")) await LiveApprovals.Run(temp.Path, args.Contains("--orchestrator-only"));

await FileLinkViewTests.Run(temp.Path);
ChatPaneIdTests.Run(temp.Path, () => FileLinkViewTests.Messages(temp.Path)); Console.WriteLine("Chat pane id and file link view checks passed.");

// part: owner, copies, records1, records2, chats, commands, peers or usage, which don't depend on each other. Null: all of them.
static async Task RecordChecks(string folder, string part = null)
{
    if (part is null or "owner") { await SyncOwnerTests.Run(folder); Console.WriteLine("Sync owner checks passed."); }
    if (part is null or "copies") { await SyncReplicaTests.Run(folder); Console.WriteLine("Sync copy checks passed."); }
    if (part is null or "records1" or "records2") { await SyncRecordsTests.Run(folder, part == null ? 0 : part[^1] - '0'); Console.WriteLine("Sync record checks passed."); }
    if (part is null or "chats") { await SyncChatsTests.Run(folder, () => new RemoteTests.FakeHost()); Console.WriteLine("Sync chat checks passed."); }
    if (part is null or "commands") { await SyncCommandsTests.Run(folder, () => new RemoteTests.FakeHost()); Console.WriteLine("Sync command checks passed."); }
    if (part is null or "peers") { await SyncPeersTests.Run(folder, () => new RemoteTests.FakeHost()); Console.WriteLine("Sync other computers checks passed."); }
    if (part is null or "usage") { await SyncUsageTests.Run(folder); Console.WriteLine("Sync usage checks passed."); }
}

static async Task PairingChecks(string folder)
{
    // The one part that touches Windows itself: a made-up value under a name of its own, removed again.
    var vault = new CredentialVault("SkreetOs test " + Guid.NewGuid().ToString("N"));
    try
    {
        if (vault.Read() != null) throw new InvalidOperationException("Nothing is saved yet");
        vault.Save("made up 1");
        vault.Save("made up 2");
        if (vault.Read() != "made up 2") throw new InvalidOperationException("Credential Manager gives back what was saved last");
    }
    finally { vault.Delete(); }
    vault.Delete();   // also when it's gone already
    if (vault.Read() != null) throw new InvalidOperationException("Deleted from Credential Manager");
    await SyncPairingTests.Run(folder, () => new RemoteTests.FakeHost());
    Console.WriteLine("Sync pairing checks passed.");
}

sealed class ScratchFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("dashboard-tests-").FullName;
    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);   // git's read-only objects
            Directory.Delete(Path, true);
        }
        catch { }   // a scratch folder left in %TEMP% is harmless
    }
}

