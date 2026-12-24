using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using SkreetOs;

if (OpenCodeTests.IsFakeCli) return OpenCodeTests.FakeCli(args);   // started by OpenCodeTests as its OpenCode

// Everything goes in a throwaway folder, set before anything else in SkreetOs is used. No real agent CLI is started.
var temp = Path.Combine(Path.GetTempPath(), "skreetos-linux-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
Platform.UseFolder(Path.Combine(temp, "data"));
Profiles.UseForTests(Profile.Personal);
int skipped = 0;

try
{
    if (args.Contains("--worktrees"))   // only these
    {
        TaskWorktreeTests.Run(temp);
        Database();
        await Worktrees();
        Group("Task worktrees");
        return 0;
    }
    Check(SkreetOs.Program.HubPort("personal", "skreetos-personal", "/home/skreetos-personal") == 8377 &&
          SkreetOs.Program.HubPort("work", "skreetos-work", "/home/skreetos-work") == 8378 &&
          SkreetOs.Program.HubPort("work", "skreetos-personal", "/home/skreetos-personal") == 0 &&
          SkreetOs.Program.HubPort("work", "skreetos-work", "/home/skreetos-personal") == 0 &&
          SkreetOs.Program.HubPort("other", "skreetos-other", "/home/skreetos-other") == 0, "Hub account binding");
    var attempts = new List<string>();
    string good = "old";
    var restored = await HubUpdates.Activate(good, "broken", sha =>
    {
        attempts.Add(sha);
        return Task.FromResult(sha == "broken" ? null : sha);
    }, sha => good = sha, _ => Task.CompletedTask);
    Check(attempts.SequenceEqual(new[] { "broken", "old" }) && restored == "old" && good == "old", "Failed health check restarts last good build");
    var updated = await HubUpdates.Activate(good, "new", sha => Task.FromResult(sha), sha => good = sha, _ => Task.CompletedTask);
    Check(updated == "new" && good == "new", "Only a healthy build becomes current");
    string discarded = null;
    var failedWrite = await HubUpdates.Activate(good, "trial", sha => Task.FromResult(sha),
        _ => throw new IOException(), sha => { discarded = sha; return Task.CompletedTask; });
    Check(discarded == "trial" && failedWrite == good, "Pointer failure discards trial before resuming old build");
    Group("Hub rollback");
    var nextPoll = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    int polls = 0, fetches = 0;
    var commands = new List<string>();
    var supervisor = HubUpdates.Poll(temp,
        () => ++polls == 1 ? Task.FromResult(true) : nextPoll.Task,
        command =>
        {
            commands.Add(command);
            if (command == "swap") nextPoll.TrySetResult(false); // An idle worker would exit with 75.
            return Task.FromResult(true);
        },
        _ =>
        {
            fetches++;
            return Task.FromException<string>(new IOException("Update fetch failed"));
        }, CancellationToken.None);
    Check(fetches == 1 && commands.SequenceEqual(new[] { "check" }), "Failed fetch never asks the idle worker to swap");
    Check(polls == 2 && !supervisor.IsCompleted, "Supervisor stays alive waiting for the next poll after a failed fetch");
    nextPoll.SetResult(false);
    Check(await supervisor == null, "No release pending when the worker eventually exits");
    Group("Hub update fetch");
    UpdateStatusTests.Run(temp);
    await UpdateStates();
    Group("Update status");
    Paths();
    Group("Path");
    FileLinkTests.Run(temp);
    Group("Files named in chats");
    ProfileDefaults();
    Group("Profile defaults");
    await ServerChecks.Run(temp);   // a Codex turn: cards, or none when it can edit in folder (PRO-5012)
    Group("Codex requests");
    await OpenCodeTests.Run(temp);
    Group("OpenCode");
    SyncTests.Run();
    await ProfileTests.Run(temp);
    Group("Profile");
    if (OperatingSystem.IsWindows()) Skip("CLI lookup, nvm and npm links"); else { Clis(); Group("CLI lookup"); }
    if (OperatingSystem.IsWindows()) Skip("Hook copy: file modes and links"); else { Hooks(); Group("Hook copy"); }
    // Before Database(): the orchestrator's in-memory check needs SkreetStore.Shared still unset.
    OrchestratorTests.Run(temp);
    Group("Orchestrator");
    TaskLaunchTests.Run(temp);
    Group("New task launch queue");
    TaskWorktreeTests.Run(temp);
    Group("Task worktrees");
    DependencyTests.Run(temp);
    Group("Task dependencies");
    Database();
    Group("Database");
    TaskMoveTests.Run();
    TaskMoveTests.RunStore(SkreetStore.Shared, SkreetStore.Shared.ProjectFor(Folder("moves")));
    Group("Task moves");
    SyncStoreTests.Run(temp);
    Group("Sync store");
    await SyncOwnerTests.Run(temp);
    Group("Sync owner side");
    await SyncReplicaTests.Run(temp);
    Group("Sync copies");
    await SyncRecordsTests.Run(temp);
    Group("Sync records");
    await SyncChatsTests.Run(temp);
    Group("Sync chats");
    await SyncCommandsTests.Run(temp);
    Group("Sync commands");
    await SyncPeersTests.Run(temp);
    Group("Sync other computers");
    await SyncUsageTests.Run(temp);
    Group("Sync usage");
    await SyncPairingTests.Run(temp);
    Group("Sync pairing");
    HandedPort();
    Group("Port from systemd");
    Loop();
    Group("Main loop");
    await Copies();
    Group("Running copy");
    await Agents();
    Group("Agent");
    await HubCommands();
    Group("The hub's own commands");
    await Dependencies();
    Group("The hub's waiting tasks");
    await Worktrees();
    Group("The hub's worktrees");
    await Permission();
    Group("Live approval");
    await Web();
    Group("Web app");
    Console.WriteLine(skipped == 0 ? "All passed." : $"All passed; {skipped} group(s) need Linux and were skipped.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("FAILED: " + ex);
    return 1;
}
finally
{
    SkreetStore.Shared?.Dispose();
    HookGuard.Release();
    try
    {
        foreach (var f in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);   // git's are read-only
        Directory.Delete(temp, true);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
}

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Group(string name) => Console.WriteLine(name + " checks passed.");
void Skip(string name) { skipped++; Console.WriteLine("SKIPPED (needs Linux): " + name); }

static async Task Until(Func<bool> done, string what)
{
    for (var sw = Stopwatch.StartNew(); !done(); await Task.Delay(20))
        if (sw.Elapsed > TimeSpan.FromSeconds(20)) throw new Exception("Timed out: " + what);
}
// What the hub's updater reports on its way, with fake Git and build steps.
async Task UpdateStates()
{
    const string sha = "0123456789abcdef0123456789abcdef01234567";
    // idle: the hub's answers in order. The poll ends after `polls` rounds.
    async Task<(string Seen, string Candidate)> Poll(string name, int polls, Func<string, Task<string>> fetch, Exception build = null, params bool[] idle)
    {
        var root = Folder(name);
        var seen = new List<UpdateStatus>();
        var answers = new Queue<bool>(idle);
        int rounds = 0;
        var candidate = await HubUpdates.Poll(root, () => Task.FromResult(rounds++ < polls), _ => Task.FromResult(answers.Count == 0 || answers.Dequeue()), fetch, CancellationToken.None,
            new UpdateReporter(seen.Add), (source, _) =>
            {
                if (build != null) return Task.FromException(build);
                Directory.CreateDirectory(Path.Combine(source, "linux", "dist"));
                return Task.CompletedTask;
            });
        Check(seen.All(s => !s.Detail.Contains("ghp_")), "No tool output");
        return (string.Join(",", seen.Select(s => s.State + (s.Problem == UpdateProblem.None ? "" : ":" + s.Problem))), candidate);
    }
    Task<string> New(string source)
    {
        Directory.CreateDirectory(Path.Combine(source, "linux", "app"));
        File.WriteAllText(Path.Combine(source, "linux", "app", "HubUpdates.cs"), "");
        return Task.FromResult(sha);
    }
    Task<string> Fails(Exception ex) => Task.FromException<string>(ex);
    var leak = new UpdateException(UpdateProblem.None, UpdateStatusTests.Leak);

    Check(await Poll("same", 1, _ => Task.FromResult<string>(null)) is ("UpToDate", null), "Up to date");
    Check(await Poll("busy", 1, New, null, false) is ("Waiting", null), "Busy: nothing is checked yet");
    Check(await Poll("busy-after", 1, New, null, true, false) is ("Waiting", null), "Busy after the check: not built yet");
    Check(await Poll("built", 2, New, null, true, true, false, false) is ("Building,Waiting,Waiting", sha), "Built, then waits for idle");
    Check(await Poll("broken", 2, New, leak, true, true, false) is ("Building,Failed:Build", null), "A failed build stays on show while busy");
    Check(await Poll("offline", 1, _ => Fails(leak)) is ("Failed:GitHub", null), "GitHub can't be read");
    Check(await Poll("rejected", 1, _ => Fails(new UpdateException(UpdateProblem.DidNotStart, ""))) is ("Failed:DidNotStart", null), "A version that didn't start isn't up to date");
    Check(await Poll("other", 1, source => { Directory.CreateDirectory(source); return Task.FromResult(sha); }) is ("Failed:Incompatible", null), "Main without a hub");
}

string Folder(string name) => Directory.CreateDirectory(Path.Combine(temp, name)).FullName;

// Which of the sockets systemd hands over is the sync port, and whether they're meant for this process at all.
static void HandedPort()
{
    Check(SystemdSocket.Find("10", "1", "sync", 10, 1, "sync") == (1, 0), "Started by systemd itself");
    Check(SystemdSocket.Find("10", "2", "phone:sync", 11, 10, "sync") == (2, 1), "Started by the updater");
    Check(SystemdSocket.Find("10", "1", "sync", 12, 11, "sync") == (0, -1), "Meant for another process");
    Check(SystemdSocket.Find("10", "1", "other", 10, 1, "sync") == (1, -1) && SystemdSocket.Find("10", "2", "sync", 10, 1, "sync") == (2, -1), "Not the sync port, or unclear");
    foreach (var count in new[] { null, "", "0", "-1", "x", "99" }) Check(SystemdSocket.Find("10", count, "sync", 10, 1, "sync") == (0, -1), "No sockets: " + count);
    Check(SystemdSocket.Find(null, null, null, 10, 1, "sync") == (0, -1), "Not started by systemd");
    Check(SystemdSocket.Find("10", "2", "phone:sync", 11, 10, "phone") == (2, 0), "The phone's port beside the sync port");
    Check(SystemdSocket.Take("sync", "phone") is [null, null], "Without systemd there are none");
}

// Each profile's New task defaults (PRO-5026), applied once; what you choose afterwards stays.
void ProfileDefaults()
{
    var personal = new TaskSettings();
    personal.ApplyProfileDefaults(Profile.Personal);
    var c = personal.For("claude");
    Check(personal.Provider == "claude" && c.Model == "claude-opus-5-5" && c.Effort == "medium" && c.Permission == "auto", "Personal: Claude Code, Opus 5.5, medium, Auto");
    // Personal's settings from before PRO-5032 move to Opus 5.5 once; Work's stay as they are.
    var old = new TaskSettings { Provider = "claude", Defaults = 1 };
    old.Launch["claude"] = new LaunchPrefs { Model = "claude-opus-5-6", Effort = "medium", Permission = "auto" };
    var oldWork = JsonSerializer.Deserialize<TaskSettings>(JsonSerializer.Serialize(old));
    old.ApplyProfileDefaults(Profile.Personal);
    Check(old.For("claude").Model == "claude-opus-5-5" && old.For("claude").Effort == "medium" && old.For("claude").Permission == "auto", "Personal's earlier default moves to Opus 5.5");
    old.For("claude").Model = "sonnet";
    old.ApplyProfileDefaults(Profile.Personal);
    Check(old.For("claude").Model == "sonnet", "Personal: moved once, later choices stay");
    var before = JsonSerializer.Serialize(oldWork);
    oldWork.ApplyProfileDefaults(Profile.Work);
    Check(JsonSerializer.Serialize(oldWork) == before, "Work's saved settings don't change");
    var work = new TaskSettings { Provider = "claude" };
    work.ApplyProfileDefaults(Profile.Work);
    var x = work.For("codex");
    Check(work.Provider == "codex" && x.Model == "gpt-6.3-astra" && x.Effort == "medium" && x.Permission == "workspace-write", "Work: Codex, GPT-6.3 Astra, medium, Can edit in folder");
    work.Provider = "claude"; x.Effort = "high";
    work.ApplyProfileDefaults(Profile.Work);
    var again = JsonSerializer.Deserialize<TaskSettings>(JsonSerializer.Serialize(work));
    again.ApplyProfileDefaults(Profile.Work);
    Check(work.Provider == "claude" && x.Effort == "high" && again.Provider == "claude" && again.For("codex").Effort == "high", "applied once: later choices stay, also after saving");
    Check(Providers.Get("claude").FixedDefaultModel == "claude-opus-5-5" && Providers.Get("claude").FixedDefaultEffort == "medium", "Personal's Claude defaults to Opus 5.5 at medium");
    var psi = new ProcessStartInfo();
    Providers.Get("claude").Build(psi, new TurnPlan { Options = new TurnOptions(), Chat = new ChatSession(), Dirs = new List<string>(), Prompt = "hi" });
    var a = psi.ArgumentList.ToList();
    Check(a[a.IndexOf("--model") + 1] == "claude-opus-5-5" && a[a.IndexOf("--effort") + 1] == "medium" && a[a.IndexOf("--permission-mode") + 1] == "manual", "a Claude turn with nothing chosen: " + string.Join(' ', a));
}

void Paths()
{
    bool windows = OperatingSystem.IsWindows();
    Check(AppConfig.FilePath == Path.Combine(temp, "data", "config.json") && SkreetStore.DefaultPath == Path.Combine(temp, "data", "skreetos.db"), "--data holds the settings and the database");
    Check(Platform.Native("a/b") == (windows ? @"a\b" : "a/b") && Platform.Native(null) == null, "Native path");
    Check(Platform.TrimEnd("/home/me/") == "/home/me" && Platform.TrimEnd("/") == "/" && Platform.TrimEnd("") == "", "Trailing separators; the root stays");
    Check(Path.IsPathFullyQualified(Platform.Home) && Path.IsPathFullyQualified(Platform.LocalData), "Special folders are never empty");
    var root = Folder("paths");
    Check(Git.IsSameOrUnder(Path.Combine(root, "wt", "A-1", "x"), Path.Combine(root, "wt", "A-1")), "Inside");
    Check(!Git.IsSameOrUnder(Path.Combine(root, "wt", "A-10"), Path.Combine(root, "wt", "A-1")), "A-10 isn't inside A-1");
    Check(Git.IsSameOrUnder(Path.Combine(root, "APP", "x"), Path.Combine(root, "app")) == windows, "Case matters on Linux only");
    Check((ContextStore.ProjectPath(Path.Combine(root, "App")).Split('-')[^1] == ContextStore.ProjectPath(Path.Combine(root, "app")).Split('-')[^1]) == windows, "Saved facts: App and app are two folders on Linux");
    if (windows) return;
    Check(Platform.Native(@"a\b") == @"a\b" && Platform.TrimEnd(@"a\") == @"a\", @"\ is an ordinary character");
    Check(Path.IsPathRooted(StatusPipe.PipeName), "The hook's socket has a full path");
    foreach (var command in new[] { "cp x ~/.local/share/skreetos/hook/0123456789ABCDEF/SkreetOs.Hook", "rm -r $XDG_DATA_HOME/skreetos/hook", "mv evil linux/dist/SkreetOs.Hook" })
        Check(Approvals.Classify("Bash", command, root, out _) == ApprovalRisk.High, "Touches the permission hook: " + command);
    Check(Approvals.Classify("Edit", Path.Combine(root, "a.txt"), root, out _) != ApprovalRisk.High, "An edit in the project");
    Check(Approvals.Classify("Edit", Path.Combine(HookGuard.Root, "0123456789ABCDEF", "x"), root, out _) == ApprovalRisk.High, "An edit in the hook's folder");
}

// The folders npm, nvm and Claude's installer use, made up in the temp folder.
void Clis()
{
    if (OperatingSystem.IsWindows()) return;
    const UnixFileMode run = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    var home = Folder("home");
    string Program(string path, string text = "#!/bin/sh\n", bool executable = true)
    {
        var full = Path.Combine(home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full));
        File.WriteAllText(full, text);
        File.SetUnixFileMode(full, executable ? run : UnixFileMode.UserRead);
        return full;
    }
    var claude = Program(".local/bin/claude");
    foreach (var v in new[] { "v9.11.2", "v22.4.0", "v18.1.0" }) Program($".nvm/versions/node/{v}/bin/node");
    var node = Path.Combine(home, ".nvm/versions/node/v22.4.0/bin/node");
    var script = Program(".nvm/versions/node/v22.4.0/lib/node_modules/@openai/codex/bin/codex.js", "#!/usr/bin/env node\n");
    var codex = Path.Combine(home, ".nvm/versions/node/v22.4.0/bin/codex");
    File.CreateSymbolicLink(codex, "../lib/node_modules/@openai/codex/bin/codex.js");   // what npm makes
    Program(".npm-global/bin/notrunnable", executable: false);

    var mine = CliLauncher.UserBins(home).Where(d => d.StartsWith(home, StringComparison.Ordinal)).ToList();
    Check(CliLauncher.FindIn("claude", mine) == claude, "Claude in ~/.local/bin");
    Check(CliLauncher.FindIn("node", mine) == node, "nvm's newest Node (22, not 9)");
    Check(CliLauncher.FindIn("codex", mine) == codex, "Codex through nvm");
    Check(CliLauncher.FindIn("notrunnable", mine) == null, "A file that may not be run isn't a command");
    Check(CliLauncher.UnixCommand(codex) == (node, script), "npm's link: its own node and the script");
    Check(CliLauncher.UnixCommand(claude) == (claude, null), "A native program runs itself");
    Check(CliLauncher.UserBins(Path.Combine(home, "nobody")).Any(), "No nvm: no error");

    var old = Environment.GetEnvironmentVariable("PATH");
    try
    {
        Environment.SetEnvironmentVariable("PATH", Path.GetDirectoryName(codex) + ":" + old);
        Check(CliLauncher.Find("codex") == codex, "PATH comes first");
        var psi = new ProcessStartInfo(codex) { UseShellExecute = false, ArgumentList = { "a b", "$(id)" } };
        CliLauncher.Prepare(psi);
        Check(psi.FileName == node && psi.ArgumentList.SequenceEqual(new[] { script, "a b", "$(id)" }), "Prepared without a shell, arguments untouched");
    }
    finally { Environment.SetEnvironmentVariable("PATH", old); }

    // What a program started this way really gets.
    var echo = new ProcessStartInfo(Program("bin/echoes", "#!/bin/sh\nprintf '%s|' \"$@\"\n")) { UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { "a b", "$HOME", "it's \"x\"", "line\nbreak" } };
    CliLauncher.Prepare(echo);
    using var p = Process.Start(echo);
    Check(p.StandardOutput.ReadToEnd() == "a b|$HOME|it's \"x\"|line\nbreak|", "Arguments arrive as they are");
}

void Hooks()
{
    if (OperatingSystem.IsWindows()) return;
    var dir = Path.Combine(Folder("hookguard"), "copy");
    var source = Path.Combine(temp, "hookguard", HookGuard.FileName);
    File.WriteAllText(source, "the hook");
    var hash = HookGuard.Hash(source);
    var (path, problem) = HookGuard.Prepare(source, hash, dir);
    Check(path == Path.Combine(dir, "SkreetOs.Hook") && problem == null, "Copied: " + problem);
    Check(File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserExecute), "The copy can be run, and not written");
    Check(File.GetUnixFileMode(dir) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "Its folder is yours only");

    // Swapped between turns: the open handle still shows the good file, the path doesn't.
    File.Delete(path);
    File.WriteAllText(path, "evil");
    (path, problem) = HookGuard.Prepare(source, hash, dir);
    Check(path != null && problem != null && HookGuard.Hash(path) == hash, "A swapped copy is replaced");
    File.Delete(path);
    File.CreateSymbolicLink(path, source);
    (path, _) = HookGuard.Prepare(source, hash, dir);
    Check(path != null && new FileInfo(path).LinkTarget == null, "A link is replaced by a copy");
    File.WriteAllText(source, "evil");
    File.Delete(path);
    Check(HookGuard.Prepare(source, hash, dir).Path == null, "A changed source is refused");
}

void Database()
{
    SkreetStore.Open();
    Check(SkreetStore.Shared != null, "SQLite opens");
    var store = SkreetStore.Shared;
    var (id, key) = store.CreateTask(store.ProjectFor(Folder("db")), "Übung 🎉", "medium");
    Check(store.GetTask(id) is { } t && t.Title == "Übung 🎉" && t.Key == key, "A task is stored and read back");
}

// Runs its loop on a thread of its own until disposed.
static MainLoop StartLoop(CancellationToken stop)
{
    var loop = new MainLoop();
    new Thread(() => loop.Run(stop)) { IsBackground = true }.Start();
    return loop;
}

void Loop()
{
    using var stop = new CancellationTokenSource();
    var loop = StartLoop(stop.Token);
    int thread = loop.Do(() => Environment.CurrentManagedThreadId).Result;
    var after = loop.Do(async () => { await Task.Delay(10); return Environment.CurrentManagedThreadId; }).Result;
    Check(thread == after && thread != Environment.CurrentManagedThreadId, "Work carries on on the loop's thread after an await");
    try { loop.Do(() => int.Parse("x")).GetAwaiter().GetResult(); Check(false, "Errors reach the caller"); } catch (FormatException) { }
    Check(loop.Do(() => 5).Result == 5, "And the loop goes on");
    stop.Cancel();
}

async Task Copies()
{
    Check(RunningCopy.Ask("open") == null, "Nothing runs yet");
    using var stop = new CancellationTokenSource();
    var listening = RunningCopy.Listen(c => Task.FromResult("got " + c), stop.Token);
    for (int i = 0; i < 3; i++)
    {
        string answer = null;
        for (int tries = 0; answer == null && tries < 20; tries++) answer = await Task.Run(() => RunningCopy.Ask("open" + i));
        Check(answer == "got open" + i, "The running copy answers: " + answer);
    }
    stop.Cancel();
    await listening.WaitAsync(TimeSpan.FromSeconds(10));
}

// A pretend CLI: each turn waits until the test lets it finish.
async Task Agents()
{
    using var stop = new CancellationTokenSource();
    var loop = StartLoop(stop.Token);
    var turns = new BlockingCollection<(string Prompt, TaskCompletionSource<int> End)>();
    var services = new AgentServices
    {
        Loop = loop, Helpers = false, Availability = tool => tool == "gemini" ? "Gemini was not found." : null,
        Run = (chat, prompt, o, onMessage, _, _, _, _, _) =>
        {
            var end = new TaskCompletionSource<int>();
            chat.SessionId = "session-1";
            onMessage(new ChatMessage { Role = "assistant", Text = "re: " + prompt });
            turns.Add((prompt, end));
            return end.Task;
        }
    };
    (string Prompt, TaskCompletionSource<int> End) Next() => turns.TryTake(out var t, 10_000) ? t : throw new Exception("No turn started");

    var agent = await loop.Do(() => new Agent(services, "codex") { Number = 1, Name = "A", Tool = "codex", Folder = Folder("agent") });
    int finished = 0;
    agent.TurnFinished += _ => finished++;
    Check(await loop.Do(() => agent.Send("  ")) == "Write a message first.", "Empty message");
    Check(await loop.Do(() => agent.Send("one")) == null && await loop.Do(() => agent.Send("two")) == null, "Sent and queued");
    var first = Next();
    Check(first.Prompt == "one" && await loop.Do(() => agent.Busy && agent.Queued == 1 && agent.Tone == AgentTone.Working), "Working, one waiting");
    first.End.SetResult(0);
    var second = Next();
    Check(second.Prompt == "two", "The queued message goes out next");
    second.End.SetResult(0);
    await Until(() => loop.Do(() => !agent.Busy).Result, "the turn to end");
    Check(await loop.Do(() => finished == 1 && !agent.Failed && agent.Tone == AgentTone.Review && agent.Chat.Messages.Count == 4), "Done, unread, the whole chat kept");

    await loop.Do(() => agent.Send("three"));
    await loop.Do(() => agent.Send("four"));
    var third = Next();
    await loop.Do(() => { agent.Stop(); return 0; });
    Check(await loop.Do(() => agent.Send("five")) != null, "Not while it's stopping");
    third.End.SetResult(-1);
    await Until(() => loop.Do(() => !agent.Busy).Result, "the stopped turn to end");
    Check(await loop.Do(() => agent.Stopped && !agent.Failed && agent.Queued == 0 && agent.Chat.Messages[^1].Text.Contains("four")), "Stopped; the message that never went out is shown");

    await loop.Do(() => agent.Send("six"));
    Next().End.SetResult(3);
    await Until(() => loop.Do(() => !agent.Busy).Result, "the failed turn to end");
    Check(await loop.Do(() => agent.Failed && agent.Tone == AgentTone.Error), "A CLI that fails shows as an error");
    Check(await loop.Do(() => new Agent(services, "gemini") { Name = "G", Folder = temp }.Send("hi")) == "Gemini was not found.", "A missing CLI says so");
    Check(await loop.Do(() => new Agent(services, "codex") { Name = "X", Folder = Path.Combine(temp, "gone") }.Send("hi")) != null, "A missing folder says so");
    stop.Cancel();
}

// What the phone asks of the hub's own agents (Sync/SyncCommands.cs), with the real WebHost and agents and a pretend CLI.
async Task HubCommands()
{
    using var stop = new CancellationTokenSource();
    var loop = StartLoop(stop.Token);
    App.Config = new AppConfig();
    var turns = new BlockingCollection<(string Prompt, string Permission, TaskCompletionSource<int> End)>();
    var services = new AgentServices
    {
        Loop = loop, Helpers = false, Availability = tool => tool == "claude" ? null : "Not installed.",
        Run = (chat, prompt, o, onMessage, _, _, started, _, _) =>
        {
            var end = new TaskCompletionSource<int>();
            chat.SessionId = "0f0e0d0c-0000-4000-8000-000000000002";
            started(null);
            turns.Add((prompt, o.Permission, end));
            return end.Task;
        }
    };
    var store = SkreetStore.Shared;
    store.StartTracking();   // as SyncHub does when it starts: everything has its uid
    var host = await loop.Do(() => new WebHost(services) { ShowUids = true });
    string me = SkreetStore.NewUid(), yes = SkreetStore.NewUid();
    var commands = new SyncCommands(store, host, me, () => yes, Folder("phone files"));
    var ends = new ConcurrentDictionary<string, CommandEnd>();
    commands.Ended += (id, end) => ends[id] = end;
    (string Prompt, string Permission, TaskCompletionSource<int> End) Next() => turns.TryTake(out var t, 30_000) ? t : throw new Exception("No turn started: " + string.Join(", ", ends.Values));
    string Take(string command, object args, string expect = null)
    {
        var row = new CommandRow(0, SkreetStore.NewUid(), me, command, null, null, false, yes, CommandState.Delivered, null, DateTime.UtcNow, DateTime.UtcNow.AddHours(1), null);
        var wire = SyncCommand.Wire("p", row, JsonSerializer.Serialize(args), expect, Array.Empty<SyncFile>(), TimeSpan.FromHours(1));
        commands.Take(JsonSerializer.SerializeToElement(wire, JsonSerializerOptions.Web), new CommandLine((_, _) => throw new FileNotFoundException(), default));
        return row.Id;
    }
    async Task<CommandEnd> Is(string id, CommandState state, string what)
    {
        await Until(() => ends.ContainsKey(id), what);
        Check(ends[id].State == state, $"{what}: {ends[id]}");
        return ends[id];
    }
    async Task<RemoteAgent> Agent() => (await ((IRemoteHost)host).State()).Agents.Single();

    string UidOf(string table, long id) => (string)store.Db.Scalar($"SELECT uid FROM {table} WHERE id=?", id);
    var project = UidOf("projects", store.ProjectFor(Folder("asked")));
    var made = Take("task.create", new { project, prompt = "Do it", title = "Asked", launch = true });
    var turn = Next();
    await Is(made, CommandState.Done, "an agent starts");
    Check(turn.Prompt.Contains("Do it") && turn.Permission == (App.Config.Tasks.For("claude").Permission ?? Providers.Get("claude").DefaultPermission), "with this computer's own permission mode: " + turn.Permission);
    var chat = (await Agent()).ChatUid;

    // The disk is full halfway: nothing is filed, so what you wrote comes back and asking again doesn't make a second one.
    store.Db.Exec("CREATE TRIGGER full BEFORE UPDATE OF prompt ON tasks BEGIN SELECT RAISE(ABORT, 'database or disk is full'); END");
    var half = await Is(Take("task.create", new { project, prompt = "Too much", title = "Half filed", launch = true }), CommandState.Refused, "nothing filed");
    store.Db.Exec("DROP TRIGGER full");
    Check(half.Message.Contains("full") && store.ListTasks(false).All(t => t.Title != "Half filed") && turns.Count == 0, "and it says why: " + half.Message);

    // Behind a turn that's stopped, and behind one that fails.
    var queued = Take("chat.send", new { chat, text = "queued" });
    await Until(() => Agent().Result.Queued == 1, "it waits for the turn");
    await Is(Take("chat.stop", new { chat, turn = SkreetStore.NewUid() }), CommandState.Refused, "another turn isn't stopped");
    Check(!ends.ContainsKey(queued), "and it still waits");
    await Is(Take("chat.stop", new { chat, turn = (await Agent()).TurnId }), CommandState.Done, "this one is");
    turn.End.SetResult(-1);
    await Is(queued, CommandState.NotSent, "Stop");
    await Until(() => Agent().Result.TurnId == null, "the turn is over");
    var sent = Take("chat.send", new { chat, text = "now" });
    turn = Next();
    await Is(sent, CommandState.Done, "sent at once");
    Check(turn.Prompt == "now", "as it was written: " + turn.Prompt);
    queued = Take("chat.send", new { chat, text = "queued too" });
    await Until(() => Agent().Result.Queued == 1, "it waits for the turn");
    turn.End.SetResult(3);
    await Is(queued, CommandState.NotSent, "a failed turn");

    // Behind one that goes well, and taken back while it waits.
    await Until(() => Agent().Result.TurnId == null, "the turn is over");
    Take("chat.send", new { chat, text = "go" });
    turn = Next();
    queued = Take("chat.send", new { chat, text = "after it" });
    await Until(() => Agent().Result.Queued == 1, "it waits for the turn");
    turn.End.SetResult(0);
    turn = Next();
    await Is(queued, CommandState.Done, "it went out");
    Check(turn.Prompt == "after it", "after the turn");
    queued = Take("chat.send", new { chat, text = "never" });
    await Until(() => Agent().Result.Queued == 1, "it waits for the turn");
    var given = yes;
    yes = null;
    commands.Withdraw();
    await Is(queued, CommandState.NotSent, "taken back");
    yes = given;
    await Until(() => Agent().Result.Queued == 0, "out of the queue");
    turn.End.SetResult(0);
    await Until(() => Agent().Result.TurnId == null, "the turn is over");
    Check(turns.Count == 0, "nothing else went out");

    var task = UidOf("tasks", store.ListTasks(false).Single(t => t.Title == "Asked").Id);
    await Is(Take("task.move", new { task, to = "Qa" }, "Backlog"), CommandState.Refused, "it isn't in Backlog any more");
    await Is(Take("task.move", new { task, to = "Resolved" }, "Qa"), CommandState.Done, "moved");
    await Is(Take("approval.answer", new { approval = "gone", choice = "allow" }), CommandState.Refused, "a request that's over");

    // The same asked by a PC of the profile, over a real connection (Sync/SyncOthers.cs): only after the yes, and marked with the PC's name.
    var place = Folder("pc orders");
    SyncPairingTests.UseFolder(place);
    using var hub = new SyncHub(store, Profile.Personal, me, Path.Combine(place, "hub-key.p12"), "test") { Every = TimeSpan.FromMilliseconds(20) };
    hub.Commands.Serve(host, Folder("pc files"));
    hub.Peers.Local = host;
    await hub.StartAsync(new[] { System.Net.IPAddress.Loopback }, 0, "local");
    using var pc = new SyncPairingTests.Pc(Profile.Personal);
    try
    {
        await pc.Sync.Pair(hub.NewLink("127.0.0.1"));
        await pc.Sync.Confirm();
        var others = pc.Sync.Others;
        await Until(() => others.State().Chats.Any(c => c.Uid == chat && c.Open), "the PC to see this computer's open chat");
        Task<RemoteOrdered> Order(string command, Dictionary<string, object> args) => others.Order(new OtherOrder(me, command, args));
        // A yes given again is a new yes, and the hub rightly refuses an order made under the old one. "on" alone doesn't tell them apart,
        // so wait until the PC holds the yes the hub has now.
        var held = typeof(SyncOthers).GetField("grant", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Task HearsYes() => Until(() => store.AllowedOf(pc.Device) is string now && (string)held.GetValue(others) == now && others.State().Computers.Single().Control == "on", "the PC to hear the yes the hub has now");
        // The hub's answer first, so a refusal says why instead of ending as "No turn started".
        async Task<RemoteOrdered> Taken(Task<RemoteOrdered> asked)
        {
            var answer = await asked;
            Check(answer.Command != null, "The hub took it: " + (answer.Problem ?? answer.Secret?.ToString() ?? "no answer"));
            return answer;
        }
        Check((await Order("chat.send", new() { ["chat"] = chat, ["text"] = "no" })).Problem == SyncHubCommands.NotFromPc && turns.Count == 0, "Not without the yes");
        Check(hub.Allow(pc.Device, true) == null, "The yes");
        await HearsYes();

        string name = "You, from " + Environment.MachineName;
        await Taken(Order("chat.send", new() { ["chat"] = chat, ["text"] = "from the PC" }));
        turn = Next();
        Check(turn.Prompt == "from the PC", "sent as it was written: " + turn.Prompt);
        await Until(() => others.State().Chats.Single(c => c.Uid == chat) is { Tone: "Working", TurnId: not null }, "the PC to see it working");
        var seen = await others.Messages(chat);
        Check(seen.Messages?.Last(m => m.Role == "user") is { Text: "from the PC", AtUtc: not null } mark && mark.Who == name, "marked with the PC and the time: " + seen.Messages?.LastOrDefault(m => m.Role == "user"));
        var own = await ((IRemoteHost)host).AgentMessages((await Agent()).Id);
        Check(own.Last(m => m.Role == "user").Who == name && own.First(m => m.Text == "now").Who == null, "on this computer's own page too, and only that one");

        // Written while a turn ran: it shows when it was written, not when its turn came.
        await Taken(Order("chat.send", new() { ["chat"] = chat, ["text"] = "written before" }));
        await Until(() => Agent().Result.Queued == 1, "it waits for the turn");
        await Task.Delay(1500);
        var ended = DateTime.UtcNow;
        turn.End.SetResult(0);
        turn = Next();
        Check(turn.Prompt == "written before" && (await others.Messages(chat)).Messages.Last(m => m.Role == "user").AtUtc < ended.AddSeconds(-1), "with the time it was written");

        // Waiting behind the turn when the yes is taken back: it never goes out, and the turn goes on.
        var behind = await Taken(Order("chat.send", new() { ["chat"] = chat, ["text"] = "too late" }));
        await Until(() => Agent().Result.Queued == 1, "it waits for the turn");
        hub.Allow(pc.Device, false);
        await Until(() => store.Command(behind.Command.Id) is { Open: false } && Agent().Result.Queued == 0, "out of the queue");
        Check((await Agent()).TurnId != null, "What already works goes on");
        turn.End.SetResult(0);
        await Until(() => Agent().Result.TurnId == null, "the turn is over");
        Check(turns.Count == 0, "Nothing else went out");

        Check(hub.Allow(pc.Device, true) == null, "The yes again");
        await HearsYes();
        await Taken(Order("task.create", new() { ["project"] = project, ["prompt"] = "Built from afar", ["title"] = "Afar", ["launch"] = true }));
        turn = Next();
        Check(turn.Prompt.Contains("Built from afar") && turn.Permission == (App.Config.Tasks.For("claude").Permission ?? Providers.Get("claude").DefaultPermission), "A new agent, with this computer's own permission mode: " + turn.Permission);
        await Until(() => others.State().Chats.Any(c => c.Uid != chat && c.Tone == "Working"), "the PC to see it");
        var begun = await others.Messages(others.State().Chats.Single(c => c.Uid != chat && c.Tone == "Working").Uid);
        Check(begun.Messages?.First() is { Role: "user" } start && start.Who == name, "whose task it is");
        turn.End.SetResult(0);
        await Until(() => others.State().Chats.All(c => c.Tone != "Working"), "the turn is over");

        // Asked for from a second place while the first agent is still in the queue: one agent on the task, not two.
        var afar = store.GetTask(store.ListTasks(false).Single(t => t.Title == "Afar").Id);
        var queue = (TaskLaunchQueue)typeof(WebHost).GetField("launches", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(host);
        var (first, second) = await loop.Do(() =>
        {
            var job = queue.Enqueue(new NewTaskRequest { TaskId = afar.Id, Prompt = "First", Folder = afar.ProjectFolder, Launch = true, Provider = "claude" });
            return (job, ((ICommandHost)host).Launch(new PhoneLaunch(afar, afar.ProjectFolder, "Second", null, null, "claude", false, Array.Empty<string>()), null));
        });
        Check((await second) is { State: CommandState.Refused } no && no.Message.Contains("already being started"), "the second is refused: " + await second);
        Check(await first.Completion, "the first starts: " + first.Error);
        turn = Next();
        Check(turn.Prompt.Contains("First") && turns.Count == 0, "and only that one");
        turn.End.SetResult(0);
        await Until(() => others.State().Chats.All(c => c.Tone != "Working"), "the turn is over");
    }
    finally { await hub.StopAsync(); }
    stop.Cancel();
}

// A task that waits on another, with the real WebHost and a pretend CLI: every way of starting an agent on it.
async Task Dependencies()
{
    using var stop = new CancellationTokenSource();
    try
    {
        var folder = Folder("hub-waits");
        var loop = StartLoop(stop.Token);
        App.Config = new AppConfig();
        App.Config.Tasks.Folder = folder;
        var turns = new BlockingCollection<TaskCompletionSource<int>>();
        var services = new AgentServices
        {
            Loop = loop, Helpers = false, Availability = tool => tool == "claude" ? null : "Not installed.",
            Run = (chat, _, _, _, _, _, started, _, _) =>
            {
                var end = new TaskCompletionSource<int>();
                chat.SessionId = Guid.NewGuid().ToString();
                started(null);
                turns.Add(end);
                return end.Task;
            }
        };
        var store = SkreetStore.Shared;
        var host = await loop.Do(() => new WebHost(services));
        IRemoteHost remote = host;
        Task<string> Do(OrchestratorAction a) => loop.Do(() => ((IOrchestratorHost)host).Execute(a));
        async Task Ends(string what)
        {
            Check(turns.TryTake(out var turn, 30_000), "An agent starts: " + what);
            turn.SetResult(0);
            await Until(() => loop.Do(() => host.Agents.All(a => !a.Busy)).Result, "the agent to finish");
        }
        async Task<RemoteTask> Card(long id)
        {
            RemoteTask card = null;
            await loop.Do(() => { typeof(WebHost).GetMethod("Refresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(host, null); return 0; });
            card = (await remote.State()).Tasks.Single(t => t.Id == id);
            return card;
        }
        var project = store.ProjectFor(folder);
        var (first, firstKey) = store.CreateTask(project, "Comes first");
        var (then, thenKey) = store.CreateTask(project, "Comes then");
        store.SetPrompt(then, "Do the second part");

        // Set by the orchestrator, shown on the page and in its snapshot.
        var said = await Do(new(OrchestratorActions.SetDependencies, thenKey, WaitsOn: new[] { firstKey }));
        Check(said == $"✓ {thenKey} depends on {firstKey}" && (await Card(then)).Waits is { Attention: false } line && line.Text == "Waits on " + firstKey && (await Card(first)).Waits == null, "Set, and on its card: " + said);
        Check(((IOrchestratorHost)host).Snapshot().Contains($"waits on {firstKey} [Backlog]"), "The orchestrator sees it");

        // Refused by the orchestrator and on the page, until you say so.
        said = await Do(new(OrchestratorActions.LaunchAgent, thenKey, Prompt: "Go"));
        Check(said == $"✗ Not started: {thenKey} still waits on {firstKey} (Backlog)." && turns.Count == 0, "The orchestrator's launch: " + said);
        var asked = await remote.LaunchTask(then, "claude", null);
        Check(asked is { Ok: false, Waiting: true } && asked.Message.Contains(firstKey) && turns.Count == 0 && store.GetTask(then).Status == TaskState.Backlog, "The page's launch: " + asked.Message);
        Check((await remote.LaunchTask(then, "claude", null, startWaiting: true)).Ok, "Start anyway on the page");
        await Ends("from the page");
        said = await Do(new(OrchestratorActions.LaunchAgent, thenKey, Prompt: "Go", StartAnyway: true));
        Check(said.StartsWith("✓"), "Start anyway through the orchestrator: " + said);
        await Ends("from the orchestrator");

        // A schedule runs, and says so on a card; twice it's still one card.
        var due = typeof(WebHost).GetMethod("RunDueSchedules", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        for (int i = 0; i < 2; i++)
        {
            store.AddSchedule(then, DateTime.UtcNow.AddMinutes(-1), "none", "claude", null, null, null);
            await loop.Do(() => { due.Invoke(host, null); return 0; });
            await Ends("from the schedule");
        }
        Check(store.OpenNeedsYou().Single(n => n.TaskId == then).Text == $"{thenKey}'s schedule started its agent while it still waits on {firstKey}.", "One card about it");

        // Cancelled needs attention. Resolved: nothing starts by itself, and then it starts like any other.
        store.MoveTask(first, TaskState.Cancelled, byUser: true);
        Check((await Card(then)).Waits is { Attention: true }, "Cancelled needs attention");
        store.MoveTask(first, TaskState.InProgress, byUser: true);
        store.MoveTask(first, TaskState.Resolved, byUser: true);
        Check((await Card(then)).Waits == null, "Resolved: the line is gone");
        await Task.Delay(300);
        Check(turns.Count == 0 && await loop.Do(() => host.Agents.All(a => !a.Busy)), "Nothing starts by itself");
        store.AddSchedule(then, DateTime.UtcNow.AddMinutes(-1), "none", "claude", null, null, null);
        await loop.Do(() => { due.Invoke(host, null); return 0; });
        await Ends("from the schedule");
        Check(store.OpenNeedsYou().Count(n => n.TaskId == then) == 1, "No new card when it doesn't wait");
        Check((await remote.LaunchTask(then, "claude", null)).Ok, "and without a question");
        await Ends("from the page");
        // Reopened after the page's own look, while the launch is under way: still the question, not just an error.
        store.Db.Exec($"CREATE TRIGGER reopen AFTER UPDATE ON tasks WHEN NEW.id = {then} BEGIN UPDATE tasks SET status = 'InProgress' WHERE id = {first}; END");
        var late = await remote.LaunchTask(then, "claude", null);
        store.Db.Exec("DROP TRIGGER reopen");
        Check(late is { Ok: false, Waiting: true } && late.Message.Contains(firstKey) && turns.Count == 0, "Refused late, with Start anyway: " + late.Message);
        Check(await Do(new(OrchestratorActions.SetDependencies, thenKey, WaitsOn: Array.Empty<string>())) == $"✓ {thenKey} doesn't wait on anything now" && store.GetTask(then).WaitsOn.Count == 0, "Cleared");
    }
    finally { stop.Cancel(); }
}

// Safe worktrees on the hub, with the real WebHost, git and orchestrator, a pretend model and a pretend CLI: a task whose worktree is
// gone starts nothing by any way in, the two ways out of that, and the orchestrator's tasks in worktrees of their own.
async Task Worktrees()
{
    if (!Git.Available) { Console.WriteLine("  (skipped: git isn't installed)"); return; }
    var (oldRoot, oldTrees) = (WorktreeArchive.Root, Git.WorktreeRoot);
    using var stop = new CancellationTokenSource();
    try
    {
        WorktreeArchive.Root = Path.Combine(temp, "hub-archives");
        Git.WorktreeRoot = Path.Combine(temp, "hub-trees");
        var repo = TaskWorktreeTests.MakeRepo(Path.Combine(temp, "hub-repo"));
        var plain = Folder("hub-plain");
        var empty = TaskWorktreeTests.MakeRepo(Path.Combine(temp, "hub-no-commits"), commit: false);
        var loop = StartLoop(stop.Token);
        App.Config = new AppConfig();
        App.Config.Tasks.Folder = repo;
        App.Config.Tasks.Projects.AddRange(new[] { repo, plain, empty });
        var turns = new BlockingCollection<(string Prompt, string Folder, TaskCompletionSource<int> End)>();
        var services = new AgentServices
        {
            Loop = loop, Helpers = false, Availability = tool => tool == "claude" ? null : "Not installed.",
            Run = (chat, prompt, o, onMessage, _, _, started, _, _) =>
            {
                var end = new TaskCompletionSource<int>();
                chat.SessionId = Guid.NewGuid().ToString();
                started(null);
                turns.Add((prompt, o.Folder, end));
                return end.Task;
            }
        };
        (string Prompt, string Folder, TaskCompletionSource<int> End) Next() => turns.TryTake(out var t, 30_000) ? t : throw new Exception("No turn started");
        var store = SkreetStore.Shared;
        string answer = null;
        var host = await loop.Do(() => new WebHost(services, (_, _, _, _, _) => Task.FromResult<JsonElement?>(JsonDocument.Parse(answer).RootElement.Clone())));
        IRemoteHost remote = host;
        Task<string> Do(OrchestratorAction a) => loop.Do(() => ((IOrchestratorHost)host).Execute(a));
        TaskItem Titled(string title) => store.GetTask(store.ListTasks(false).Single(t => t.Title == title).Id);
        Task Idle() => Until(() => loop.Do(() => host.Agents.All(a => !a.Busy)).Result, "the agents to finish");
        bool Under(string path, string folder) => path != null && Git.IsSameOrUnder(path, folder);

        // Two launched together, in one answer of the model: each its own worktree and branch, and your checkout isn't touched.
        answer = """{"reply":"Two agents.","actions":[{"type":"create_task","title":"Left one","prompt":"Left","status":"launch"},{"type":"create_task","title":"Right one","prompt":"Right","status":"launch","worktree":null}]}""";
        Check((await remote.SendToOrchestrator("Do both")).Ok, "The orchestrator takes it");
        var (one, two) = (Next(), Next());
        var (left, right) = (Titled("Left one"), Titled("Right one"));
        Check(left.Worktree != null && right.Worktree != null && left.Worktree != right.Worktree && left.Branch != right.Branch && Under(left.Worktree, Git.WorktreeRoot), "Each has its own worktree: " + left.Worktree + " " + right.Worktree);
        Check(new[] { one.Folder, two.Folder }.Order().SequenceEqual(new[] { left.Worktree, right.Worktree }.Order()), "and its agent works there: " + one.Folder + " " + two.Folder);
        foreach (var t in new[] { one, two }) File.WriteAllText(Path.Combine(t.Folder, "a.txt"), t.Prompt);
        one.End.SetResult(0);
        two.End.SetResult(0);
        await Idle();
        Check(File.ReadAllText(Path.Combine(repo, "a.txt")) == "one\n", "Your checkout isn't touched");
        left = Titled("Left one");
        Check(left.Status == TaskState.Qa && store.TasksWithWorktrees().Count(t => t.Id == left.Id || t.Id == right.Id) == 2 && (await remote.TaskChanges(left.Id)).Changes.Any(f => f.Path == "a.txt"), "Finished, they're there to review, with their changes");

        // An agent on it again goes on in the same worktree.
        Check((await Do(new(OrchestratorActions.LaunchAgent, left.Key, Prompt: "Go on"))).StartsWith("✓"), "Launched again");
        var turn = Next();
        Check(turn.Folder == left.Worktree && Titled("Left one").Worktree == left.Worktree, "in the worktree it had: " + turn.Folder);
        turn.End.SetResult(0);
        await Idle();

        // The other kinds of folder, and what you ask for.
        var said = await Do(new(OrchestratorActions.CreateTask, Title: "Shared", Prompt: "p", Folder: repo, Worktree: false));
        Check(said.StartsWith("✓") && said.Contains("shared") && Titled("Shared").Worktree == null, "The shared folder when you ask for it: " + said);
        said = await Do(new(OrchestratorActions.CreateTask, Title: "Later", Prompt: "p", Folder: repo));
        Check(said.StartsWith("✓") && Titled("Later").Worktree != null && turns.Count == 0, "One for later has its worktree too: " + said);
        said = await Do(new(OrchestratorActions.CreateTask, Title: "Part", Prompt: "p", Folder: Titled("Later").Worktree));
        Check(said.StartsWith("✓") && Titled("Part").ProjectFolder == Titled("Later").ProjectFolder, "Filed in the project, not in another task's worktree: " + said);
        foreach (var (folder, title) in new[] { (plain, "Plain"), (empty, "Empty") })
        {
            said = await Do(new(OrchestratorActions.CreateTask, Title: title, Prompt: "p", Folder: folder));
            Check(said.StartsWith("✓") && Titled(title).Worktree == null && Titled(title).ProjectFolder == folder, "Filed without one: " + said);
            said = await Do(new(OrchestratorActions.CreateTask, Title: title + " no", Prompt: "p", Folder: folder, Worktree: true));
            Check(said.StartsWith("✗ Not filed") && store.ListTasks(false).All(t => t.Title != title + " no"), "Insisted on, nothing is filed: " + said);
        }

        // New task on the page: what it's told about a folder, and what it gets when it doesn't say.
        await loop.Do(() => host.LocalOnly = false);
        Check(await remote.WorktreeFor(repo) is { Can: true, Problem: null } && await remote.WorktreeFor(plain) is { Can: false } no && no.Problem.Contains("git repository") && await remote.WorktreeFor(empty) is { Can: false } none && none.Problem.Contains("no commits"), "The page hears which folders can");
        Check(await remote.WorktreeFor(temp) is { Can: false } unknown && unknown.Problem.Contains("Pick a project folder"), "and nothing about folders SkreetOs doesn't know");
        async Task<RemoteResult> New(string title, string folder, bool? own) => await remote.CreateTask(new RemoteNewTask(title, "p", folder, null, "claude", false, own));
        Check((await New("Unsaid", repo, null)).Ok && Titled("Unsaid").Worktree != null, "Not said, in a git folder: its own");
        Check((await New("Unsaid plain", plain, null)).Ok && Titled("Unsaid plain").Worktree == null, "Not said, elsewhere: none");
        Check((await New("Unticked", repo, false)).Ok && Titled("Unticked").Worktree == null, "Unticked: none");
        Check(!(await New("Ticked plain", plain, true)).Ok && store.ListTasks(false).All(t => t.Title != "Ticked plain"), "Ticked where it can't be: nothing is filed");

        // The folder of a worktree is gone. No way in starts an agent, and the project folder isn't used.
        TaskWorktreeTests.Delete(left.Worktree);
        string missing = left.Worktree;
        async Task Refused(string what)
        {
            Check(turns.Count == 0 && Titled("Left one").Worktree == missing && await loop.Do(() => host.Agents.All(a => !a.Busy)), "Nothing starts and nothing changes: " + what);
        }
        int count = await loop.Do(() => host.Agents.Count);
        said = await Do(new(OrchestratorActions.LaunchAgent, left.Key, Prompt: "Go on"));
        Check(said.StartsWith("✗") && said.Contains("missing"), "The orchestrator's launch: " + said);
        said = await Do(new(OrchestratorActions.MessageAgent, left.Key, Text: "Go on"));
        Check(said.StartsWith("✗") && said.Contains("missing"), "Its message to the open agent: " + said);
        said = await Do(new(OrchestratorActions.Schedule, left.Key, When: DateTime.Now.AddHours(1).ToString("s")));
        Check(said.StartsWith("✗") && said.Contains("missing") && Titled("Left one").NextSchedule == null, "Its schedule: " + said);
        var asked = await remote.LaunchTask(left.Id, "claude", null);
        Check(!asked.Ok && asked.Message.Contains("missing"), "The page's launch: " + asked.Message);
        asked = await remote.SendToAgent((await remote.State()).Agents.Last(a => a.TaskId == left.Id).Id, "Go on", Array.Empty<string>());
        Check(!asked.Ok && asked.Message.Contains("missing"), "A message on the page: " + asked.Message);
        // From the phone or another PC of the profile, the way it really comes in.
        store.StartTracking();
        string me = SkreetStore.NewUid(), yes = SkreetStore.NewUid();
        var commands = new SyncCommands(store, host, me, () => yes, Folder("hub phone files"));
        var ends = new ConcurrentDictionary<string, CommandEnd>();
        commands.Ended += (id, end) => ends[id] = end;
        foreach (var (command, wants) in new (string, object)[]
        {
            ("task.launch", new { task = (string)store.Db.Scalar("SELECT uid FROM tasks WHERE id=?", left.Id) }),
            ("chat.send", new { chat = await loop.Do(() => host.Agents.Last(a => a.TaskId == left.Id).ChatUid), text = "Go on" })
        })
        {
            var row = new CommandRow(0, SkreetStore.NewUid(), me, command, null, null, false, yes, CommandState.Delivered, null, DateTime.UtcNow, DateTime.UtcNow.AddHours(1), null);
            commands.Take(JsonSerializer.SerializeToElement(SyncCommand.Wire("p", row, JsonSerializer.Serialize(wants), null, Array.Empty<SyncFile>(), TimeSpan.FromHours(1)), JsonSerializerOptions.Web), new CommandLine((_, _) => throw new FileNotFoundException(), default));
            await Until(() => ends.ContainsKey(row.Id), command);
            Check(ends[row.Id].State == CommandState.Refused && ends[row.Id].Message.Contains("missing"), $"The phone's {command}: {ends[row.Id]}");
        }
        await Refused("every way of asking");
        Check(await loop.Do(() => host.Agents.Count) == count && ((IOrchestratorHost)host).Snapshot().Contains("worktree folder missing"), "No agent was made, and the orchestrator is told");

        // Schedules made before it went: a one-off is kept, a repeating one has its next time, and there's one card however often.
        store.AddSchedule(left.Id, DateTime.UtcNow.AddMinutes(-1), "none", "claude", null, null, null);
        var due = typeof(WebHost).GetMethod("RunDueSchedules", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        long On() => (long)store.Db.Scalar("SELECT COUNT(*) FROM schedules WHERE enabled=1 AND task_id=?", left.Id);
        for (int i = 0; i < 3; i++)
        {
            await loop.Do(() => { due.Invoke(host, null); return 0; });
            Check(On() == 1 && Titled("Left one").NextSchedule.FireUtc > DateTime.UtcNow.AddMinutes(3), "Tried again later: " + On());
            store.Db.Exec("UPDATE schedules SET fire_at=? WHERE enabled=1 AND task_id=?", SqliteDb.Iso(DateTime.UtcNow.AddMinutes(-1)), left.Id);
        }
        store.CancelSchedules(left.Id);
        store.AddSchedule(left.Id, DateTime.UtcNow.AddMinutes(-1), "daily", "claude", null, null, null);
        await loop.Do(() => { due.Invoke(host, null); return 0; });
        Check(On() == 1, "A repeating one only has its next time: " + On());
        store.CancelSchedules(left.Id);
        Check(store.OpenNeedsYou().Count(n => n.TaskId == left.Id && n.Text.Contains("missing")) == 1, "One card");
        await Refused("schedules");

        // The ways out.
        Check((await remote.TaskDetail(left.Id)).Lost is { Archive: null } && (await remote.TaskDetail(right.Id)).Lost == null, "The page is told there's no archive");
        Check(!(await remote.FixWorktree(left.Id, "archive")).Ok && !(await remote.FixWorktree(left.Id, "whatever")).Ok && !(await remote.FixWorktree(right.Id, "project")).Ok && Titled("Right one").Worktree != null, "Nothing to restore, no such choice, and a worktree that's there is kept");
        await Refused("no choice made");
        Check((await remote.FixWorktree(left.Id, "project")).Ok && Titled("Left one").Worktree == null, "You choose the project folder");
        Check((await remote.LaunchTask(left.Id, "claude", "In the open")).Ok, "and an agent starts");
        turn = Next();
        Check(turn.Folder == left.ProjectFolder, "there: " + turn.Folder);
        turn.End.SetResult(0);
        await Idle();

        right = Titled("Right one");
        var removed = Git.RemoveWorktree(repo, right.Worktree, right.Branch, right.BaseBranch, deleteBranch: false, label: right.Key);
        Check(removed.Removed && removed.Archive != null, "Archived: " + removed.Problem);
        Check((await remote.TaskDetail(right.Id)).Lost?.Archive?.Contains("uncommitted edits") == true && !(await remote.LaunchTask(right.Id, "claude", "x")).Ok, "An archive is offered, not used by itself");
        var fixedIt = await remote.FixWorktree(right.Id, "archive");
        right = Titled("Right one");
        Check(fixedIt.Ok && Directory.Exists(right.Worktree) && File.ReadAllText(Path.Combine(right.Worktree, "a.txt")) != "one\n", "Restored: " + fixedIt.Message);
        Check((await remote.LaunchTask(right.Id, "claude", "Carry on")).Ok, "and an agent starts");
        turn = Next();
        Check(turn.Folder == right.Worktree, "in it: " + turn.Folder);

        // It goes while an agent works, with a message waiting: that one isn't sent somewhere else.
        Check((await remote.SendToAgent((await remote.State()).Agents.Last(a => a.TaskId == right.Id && a.Tone == "Working").Id, "And then", Array.Empty<string>())).Ok, "A message waits");
        TaskWorktreeTests.Delete(right.Worktree);
        turn.End.SetResult(0);
        await Idle();
        Check(turns.Count == 0 && await loop.Do(() => host.Agents.Any(a => a.Chat.Messages[^1].Text.Contains("And then"))), "It never went out, and says so");

        // A worktree that can't be made is still owed after a restart, whoever starts the agent, and for a schedule that was there already.
        var good = Git.WorktreeRoot;
        Git.WorktreeRoot = Path.Combine(repo, "a.txt", "trees");   // a file is in the way
        Check(!(await New("Owed", repo, true)).Ok && Titled("Owed").Worktree == null, "It can't be made");
        host = await loop.Do(() => new WebHost(services));   // SkreetOs started again
        remote = host;
        var owed = Titled("Owed");
        Check(!(await remote.LaunchTask(owed.Id, "claude", null)).Ok && turns.Count == 0, "No agent in the project folder");
        said = await Do(new(OrchestratorActions.LaunchAgent, owed.Key, Prompt: "Go"));
        Check(said.StartsWith("✗") && turns.Count == 0, "nor from the orchestrator: " + said);
        store.AddSchedule(owed.Id, DateTime.UtcNow.AddMinutes(-1), "none", "claude", null, null, null);
        await loop.Do(() => { due.Invoke(host, null); return 0; });
        Check(turns.Count == 0 && Titled("Owed").NextSchedule?.FireUtc > DateTime.UtcNow.AddMinutes(3), "nor from a schedule, which is kept");
        store.CancelSchedules(owed.Id);
        Git.WorktreeRoot = good;
        Check((await remote.LaunchTask(owed.Id, "claude", null)).Ok, "Now it can");
        turn = Next();
        Check(turn.Folder == Titled("Owed").Worktree && Under(turn.Folder, Git.WorktreeRoot), "and its agent works in it: " + turn.Folder);
        turn.End.SetResult(0);
        await Idle();

        // Asked for from another computer, for later: the first agent gets it.
        var orders = new SyncCommands(store, host, me, () => yes, Folder("hub phone files 2"));
        orders.Ended += (id, end) => ends[id] = end;
        async Task<CommandEnd> Order(string command, object wants)
        {
            var row = new CommandRow(0, SkreetStore.NewUid(), me, command, null, null, false, yes, CommandState.Delivered, null, DateTime.UtcNow, DateTime.UtcNow.AddHours(1), null);
            orders.Take(JsonSerializer.SerializeToElement(SyncCommand.Wire("p", row, JsonSerializer.Serialize(wants), null, Array.Empty<SyncFile>(), TimeSpan.FromHours(1)), JsonSerializerOptions.Web), new CommandLine((_, _) => throw new FileNotFoundException(), default));
            await Until(() => ends.ContainsKey(row.Id), command);
            return ends[row.Id];
        }
        string UidOf(string table, long id) => (string)store.Db.Scalar($"SELECT uid FROM {table} WHERE id=?", id);
        var inRepo = UidOf("projects", store.ProjectFor(repo));
        foreach (var own in new[] { true, false })
        {
            var title = "From afar " + own;
            Check((await Order("task.create", new { project = inRepo, prompt = "p", title, worktree = own })).State == CommandState.Done && Titled(title).Worktree == null, "Filed for later");
            var begun = Order("task.launch", new { task = UidOf("tasks", Titled(title).Id) });
            turn = Next();
            Check(own ? turn.Folder == Titled(title).Worktree && turn.Folder != repo : turn.Folder == Titled(title).ProjectFolder && Titled(title).Worktree == null, $"Asked for: {own}, works in {turn.Folder}");
            turn.End.SetResult(0);
            Check((await begun).State == CommandState.Done, "started");
            await Idle();
        }
        Check(File.ReadAllText(Path.Combine(repo, "a.txt")) == "one\n", "Your checkout isn't touched");
    }
    finally { stop.Cancel(); (WorktreeArchive.Root, Git.WorktreeRoot) = (oldRoot, oldTrees); }
}

// The real hook program asks over the real pipe (a Unix socket on Linux), and gets your answer.
async Task Permission()
{
    var hook = Path.Combine(AppContext.BaseDirectory, "SkreetOs.Hook.dll");
    Check(File.Exists(hook), "The hook beside the tests: " + hook);
    StatusPipe.Start();
    var heard = new ConcurrentQueue<HookEvent>();
    var token = StatusPipe.NewToken(heard.Enqueue);

    async Task<string> Run(string name, object input, Action<ApprovalRequest> answer)
    {
        void Asked(ApprovalRequest r) { if (r.Token == token) answer(r); }
        Approvals.Requested += Asked;
        try
        {
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                ArgumentList = { hook, name }, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
            };
            psi.Environment[StatusPipe.PipeVariable] = StatusPipe.PipeName;
            psi.Environment[StatusPipe.TokenVariable] = token;
            using var p = Process.Start(psi);
            await p.StandardInput.WriteAsync(JsonSerializer.Serialize(input));
            p.StandardInput.Close();
            var said = p.StandardOutput.ReadToEndAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await p.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { p.Kill(true); throw new Exception("The hook didn't finish: " + name); }
            Check(p.ExitCode == 0, "The hook always exits 0");
            return await said;
        }
        finally { Approvals.Requested -= Asked; }
    }

    var ask = new { hook_event_name = "PermissionRequest", tool_name = "Bash", cwd = temp, tool_input = new { command = "npm test" } };
    ApprovalRequest seen = null;
    var said = await Run("PermissionRequest", ask, r => { seen = r; Approvals.Resolve(r.Id, ApprovalChoice.AllowOnce); });
    Check(seen?.Tool == "Bash" && seen.Detail.Contains("npm test") && said.Contains("\"behavior\":\"allow\""), "Allowed: " + said);
    said = await Run("PermissionRequest", ask, r => Approvals.Resolve(r.Id, ApprovalChoice.Deny));
    Check(said.Contains("\"behavior\":\"deny\""), "Denied: " + said);
    said = await Run("PreToolUse", new { hook_event_name = "PreToolUse", tool_name = "Read", tool_input = new { file_path = "/home/me/notes.txt" } }, _ => { });
    await Until(() => heard.Any(e => e.Event == "PreToolUse"), "the status report");
    Check(said == "" && heard.Last(e => e.Event == "PreToolUse").Detail == "notes.txt", "A status report prints nothing");
    StatusPipe.Release(token);
}

// The whole app over HTTP: pair, make a task in a new folder and in a worktree, talk to its agent, stop it, restart.
async Task Web()
{
    using var stop = new CancellationTokenSource();
    var loop = StartLoop(stop.Token);
    App.Config = new AppConfig();
    var turns = new BlockingCollection<(string Prompt, string Folder, TaskCompletionSource<int> End, IReadOnlyList<string> Dirs)>();
    var services = new AgentServices
    {
        Loop = loop, Helpers = false, Availability = tool => tool == "claude" ? null : "Not installed.",
        Run = (chat, prompt, o, onMessage, _, _, _, wasStopped, _) =>
        {
            var end = new TaskCompletionSource<int>();
            chat.SessionId = "0f0e0d0c-0000-4000-8000-000000000001";
            onMessage(new ChatMessage { Role = "assistant", Text = "Done it" });
            turns.Add((prompt, o.Folder, end, o.AddDirs));
            return end.Task;
        }
    };
    (string Prompt, string Folder, TaskCompletionSource<int> End, IReadOnlyList<string> Dirs) Next() => turns.TryTake(out var t, 30_000) ? t : throw new Exception("No turn started");
    var host = await loop.Do(() => new WebHost(services));
    var auth = new RemoteAuth();
    var server = new RemoteServer(host, auth, Folder("uploads"));
    await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
    var site = "http://127.0.0.1:" + server.Port;
    using var http = new HttpClient { BaseAddress = new Uri(site), Timeout = TimeSpan.FromSeconds(60) };   // keeps the pairing cookie

    async Task<JsonElement> Ask(string path, object body = null, int expect = 200, string origin = null)
    {
        origin ??= site;
        using var r = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, origin + "/api/" + path);
        if (body != null) { r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"); r.Headers.Add("Origin", origin); }
        using var a = await http.SendAsync(r);
        var text = await a.Content.ReadAsStringAsync();
        Check((int)a.StatusCode == expect, $"{path}: expected {expect}, got {(int)a.StatusCode} {text}");
        return text == "" ? default : JsonDocument.Parse(text).RootElement.Clone();
    }
    Task<JsonElement> State() => Ask("state");
    static JsonElement Task0(JsonElement s, string title) => s.GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("title").GetString() == title);

    try
    {
        await Ask("state", expect: 401);
        await Ask("usage", expect: 401);
        await Ask("pair", new { code = auth.NewCode(), name = "Test" });
        // The version and its updates: off here, and whatever the updater last wrote on a hub.
        var update = (await State()).GetProperty("update");
        Check(update.GetProperty("state").GetString() == "Off" && update.GetProperty("version").GetString() == MainUpdates.InstalledVersion, "Updates: " + update);
        var updateFile = Path.Combine(Folder("update-page"), "status.json");
        new UpdateStatus(UpdateState.Failed, DateTime.UtcNow, UpdateProblem.Build).Save(updateFile);
        host.Updates = () => UpdateStatus.Load(updateFile);
        for (int i = 0; i < 50 && update.GetProperty("state").GetString() == "Off"; i++) { await Task.Delay(100); update = (await State()).GetProperty("update"); }   // the state is read once a second
        Check(update.GetProperty("state").GetString() == "Failed" && update.GetProperty("label").GetString() == "Update failed" &&
              update.GetProperty("detail").GetString().Contains("didn't build") && update.GetProperty("checkedUtc").GetDateTime() > DateTime.UtcNow.AddMinutes(-5), "Failed update: " + update);
        var usage = await Ask("usage");   // this app measures none (docs/LINUX.md), and says so
        Check(!usage.GetProperty("available").GetBoolean() && usage.GetProperty("reason").GetString() == "Usage is not available on this computer" && usage.GetProperty("plan").GetArrayLength() == 0, "Usage: " + usage);
        // P9: one browser, three independent sign-ins on the same host. Ports don't scope cookies, so a hub sets none and takes none.
        var personalAuth = new RemoteAuth();
        var workAuth = new RemoteAuth();
        var personal = new RemoteServer(host, personalAuth, Folder("personal"), "personal");
        var work = new RemoteServer(host, workAuth, Folder("work"), "work");
        try
        {
            await personal.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
            await work.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
            string p = "http://127.0.0.1:" + personal.Port, w = "http://127.0.0.1:" + work.Port;
            // As the page does it: the token from pairing in a header, plus whatever cookies the browser has for this host.
            async Task<(int Status, JsonElement Body, string[] Cookies)> Hub(string at, string path, string token = null, object body = null, string cookie = null)
            {
                using var plain = new HttpClient(new HttpClientHandler { UseCookies = false });
                using var r = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, at + "/" + path);
                if (body != null) { r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"); r.Headers.Add("Origin", at); }
                if (token != null) r.Headers.Add("Authorization", "Bearer " + token);
                if (cookie != null) r.Headers.Add("Cookie", cookie);
                using var a = await plain.SendAsync(r, HttpCompletionOption.ResponseHeadersRead);
                var cookies = a.Headers.TryGetValues("Set-Cookie", out var set) ? set.ToArray() : Array.Empty<string>();
                bool json = a.Content.Headers.ContentType?.MediaType == "application/json";
                return ((int)a.StatusCode, json ? JsonDocument.Parse(await a.Content.ReadAsStringAsync()).RootElement.Clone() : default, cookies);
            }
            async Task<string> PairPhone(string at, RemoteAuth signIns)
            {
                var (status, body, cookies) = await Hub(at, "api/pair", body: new { code = signIns.NewCode(), name = "Phone" });
                Check(status == 200 && cookies.Length == 0, "Pairing with a hub sets no cookie");
                return body.GetProperty("token").GetString();
            }
            var pt = await PairPhone(p, personalAuth);
            var wt = await PairPhone(w, workAuth);
            Check((await Hub(p, "api/state", pt)).Status == 200 && (await Hub(w, "api/state", wt)).Status == 200, "Each hub takes its own token");
            Check((await Hub(p, "api/state")).Status == 401 && (await Hub(p, "api/state", wt)).Status == 401 && (await Hub(w, "api/state", pt)).Status == 401, "and not the other's");
            foreach (var path in new[] { "api/events", "api/v2/events" }) Check((await Hub(p, path)).Status == 401 && (await Hub(p, path, pt)).Status == 200, path + " takes the header");
            foreach (var name in new[] { "skreetos-personal", "skreetos-work", "skreetos", "__Host-skreetos-personal" })
                Check((await Hub(p, "api/state", cookie: name + "=" + pt)).Status == 401, "A right token in a cookie doesn't count: " + name);
            foreach (var path in new[] { "", "api/session", "api/state" })
            {
                var (_, _, cookies) = await Hub(p, path, pt, cookie: "skreetos-personal=" + pt + "; skreetos-work=" + wt + "; skreetos=" + pt + "; other=1");
                Check(cookies.Length == 3 && cookies.All(c => c.Contains("expires=Thu, 01 Jan 1970") && !c.Contains(pt) && !c.Contains(wt)), "Old cookies are deleted at /" + path + ": " + cookies.Length);
            }
            var session = (await Hub(p, "api/session", pt)).Body;
            Check(session.GetProperty("paired").GetBoolean() && session.GetProperty("header").GetBoolean() && !(await Ask("session")).GetProperty("header").GetBoolean(), "The page hears which way to sign in");
            Check((await Hub(p, "api/v2/state", pt)).Status == 404 && (await Hub(site, "api/v2/events", pt)).Status == 401, "No other computers without sync");
            Check((await Hub(w, "api/unpair", wt, new { })).Status == 200 && (await Hub(w, "api/state", wt)).Status == 401 && (await Hub(p, "api/state", pt)).Status == 200, "Unpairing one leaves the other");
            await Ask("state");   // the cookie of this computer's own page still counts there
            await Ask("events/none", expect: 404);
            // Dedicated hubs must also refuse the other profile's host before reading cookies.
            var tailnet = new TailscaleInfo(new[] { IPAddress.Parse("100.64.0.1") }, "hub.test.ts.net", null, false);
            personal.Tailscale = work.Tailscale = tailnet;
            await personal.StartAsync(new[] { IPAddress.Loopback }, 0, "tailscale");
            await work.StartAsync(new[] { IPAddress.Loopback }, 0, "tailscale");
            async Task CheckHost(RemoteServer hub, string name, HttpStatusCode expected)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{hub.Port}/api/session");
                request.Headers.Host = name;
                using var other = new HttpClient(new HttpClientHandler { UseCookies = false });   // a hub deletes the sign-in cookie of the page this test goes on with
                using var response = await other.SendAsync(request);
                Check(response.StatusCode == expected, $"Hub host {name}: expected {expected}, got {response.StatusCode}");
            }
            await CheckHost(personal, "100.64.0.1", HttpStatusCode.OK);
            await CheckHost(personal, tailnet.DnsName, HttpStatusCode.Forbidden);
            await CheckHost(work, tailnet.DnsName, HttpStatusCode.OK);
            await CheckHost(work, "100.64.0.1", HttpStatusCode.Forbidden);
            // Tailscale had an address but no name yet: Work refuses, asks again, and answers once it has the name.
            var nameless = tailnet with { DnsName = null };
            int asked = 0;
            Task<TailscaleInfo> Finds(TailscaleInfo result) { asked++; return Task.FromResult(result); }
            work.Tailscale = nameless;
            await CheckHost(work, tailnet.DnsName, HttpStatusCode.Forbidden);
            work.Tailscale = await RemoteNetwork.WithName(work.Tailscale, () => Finds(nameless));
            await CheckHost(work, tailnet.DnsName, HttpStatusCode.Forbidden);
            work.Tailscale = await RemoteNetwork.WithName(work.Tailscale, () => Finds(tailnet));
            await CheckHost(work, tailnet.DnsName, HttpStatusCode.OK);
            await CheckHost(work, "100.64.0.1", HttpStatusCode.Forbidden);
            Check(asked == 2 && await RemoteNetwork.WithName(tailnet, () => Finds(nameless)) == tailnet && asked == 2, "A known name isn't asked for again");
            Check(await RemoteNetwork.WithName(TailscaleInfo.None, () => Finds(tailnet)) == TailscaleInfo.None && asked == 2, "No address: nothing to ask");
            var moved = tailnet with { Addresses = new[] { IPAddress.Parse("100.64.0.2") } };
            Check(await RemoteNetwork.WithName(nameless, () => Finds(moved)) == nameless, "A new address needs a new listener first");
            work.Tailscale = TailscaleInfo.None;
            await CheckHost(work, "100.64.0.1", HttpStatusCode.Forbidden);
        }
        finally { await work.StopAsync(); await personal.StopAsync(); }
        var state = await State();
        Check(state.GetProperty("options").GetProperty("anyFolder").GetBoolean() && state.GetProperty("options").GetProperty("provider").GetString() == "claude", "A folder can be typed, Claude is there");

        var folder = Folder("project");
        await Ask("tasks", new { prompt = "x", folder = Path.Combine(temp, "nope"), launch = false }, 409);
        Check(!Directory.Exists(Path.Combine(temp, "nope")), "A folder that isn't there isn't made");
        await loop.Do(() => host.LocalOnly = false);
        await Ask("tasks", new { prompt = "x", folder, launch = false }, 409);   // others can connect: known folders only
        await loop.Do(() => host.LocalOnly = true);

        await Ask("tasks", new { title = "First", prompt = "Do it", folder, launch = true, provider = "claude" });
        var turn = Next();
        Check(turn.Folder == folder && turn.Prompt.Contains("Do it"), "The agent starts in the folder: " + turn.Folder);
        state = await State();
        var agent = state.GetProperty("agents").EnumerateArray().Single().GetProperty("id").GetString();
        Check(Task0(state, "First").GetProperty("status").GetString() == "InProgress", "Its task is in progress");
        await Ask("agents/" + agent + "/messages", new { text = "And this" });
        Check(!await loop.Do(() => host.IdleForUpdate), "Queued work blocks update");
        turn.End.SetResult(0);
        turn = Next();
        Check(!await loop.Do(() => host.IdleForUpdate), "Busy agent blocks update");
        Check(turn.Prompt == "And this", "A message sent meanwhile follows");
        turn.End.SetResult(0);
        await Until(() => loop.Do(() => host.Agents.All(a => !a.Busy)).Result, "the agent to finish");
        Check(await loop.Do(() => host.IdleForUpdate), "Finished agent allows update");
        state = await State();
        Check(Task0(state, "First").GetProperty("status").GetString() == "Qa", "A clean finish goes to QA");
        Check((await Ask("agents/" + agent + "/messages")).EnumerateArray().Count() == 4, "The chat can be read");
        var first = Task0(state, "First").GetProperty("id").GetInt64();

        // Stop, then closing SkreetOs and starting it again.
        await Ask($"tasks/{first}/launch", new { prompt = "Again" });
        turn = Next();
        await Ask("agents/" + (await State()).GetProperty("agents").EnumerateArray().Last().GetProperty("id").GetString() + "/stop", new { });
        turn.End.SetResult(-1);
        await Until(() => loop.Do(() => host.Agents.All(a => !a.Busy)).Result, "the agent to stop");
        Check(Task0(await State(), "First").GetProperty("status").GetString() == "InProgress", "A stopped agent's task isn't done");
        App.Config = AppConfig.Load();
        var again = await loop.Do(() => new WebHost(services));
        Check(await loop.Do(() => again.Agents.Count > 0 && again.Agents.All(a => a.Name == host.Agents[0].Name && a.Chat.SessionId != null)), "Agents come back after a restart");
        Check(await loop.Do(() => again.Agents.Select(a => a.ChatUid).SequenceEqual(host.Agents.Select(a => a.ChatUid)) && again.Agents.Select(a => a.ChatUid).Distinct().Count() == again.Agents.Count),
              "Each with the chat id it had");

        // Clearing the orchestrator chat (SKR-5009): gone from the page and from the database, so a restart doesn't bring it back.
        SkreetStore.Shared.AddOrchestratorMessage("user", "Plan the week");
        SkreetStore.Shared.AddOrchestratorMessage("orchestrator", "Filed three tasks");
        IRemoteHost talking = await loop.Do(() => new WebHost(services));
        Check((await talking.State()).Orchestrator.Messages.Count >= 2, "The orchestrator chat is loaded");
        var cleared = await talking.ClearOrchestrator();
        Check(cleared.Ok && (await talking.State()).Orchestrator.Messages.Count == 0, "Clear empties the orchestrator chat: " + cleared.Message);
        Check(SkreetStore.Shared.OrchestratorMessages().Count == 0, "And deletes it from the database");
        IRemoteHost reopened = await loop.Do(() => new WebHost(services));
        Check((await reopened.State()).Orchestrator.Messages.Count == 0, "It stays cleared after a restart");

        // Add project: a new folder that an agent can start in, also when folders can't be typed.
        App.Config.Tasks.ProjectsFolder = Folder("made");
        await loop.Do(() => host.LocalOnly = false);
        var project = (await Ask("projects", new { name = "Fresh" })).GetProperty("folder").GetString();
        await Ask("projects", new { name = "Fresh" }, 409);
        await Ask("projects", new { name = "../out" }, 409);
        Check((await State()).GetProperty("options").GetProperty("folders").EnumerateArray().Any(f => f.GetString() == project), "The new project can be picked");
        Check(AppConfig.Load().Tasks.Projects.Contains(project), "And is remembered");
        await Ask("tasks", new { title = "In it", prompt = "Begin", folder = project, launch = true, provider = "claude" });
        turn = Next();
        Check(turn.Folder == project, "The agent starts in the new project: " + turn.Folder);
        turn.End.SetResult(0);
        await Until(() => loop.Do(() => host.Agents.All(a => !a.Busy)).Result, "the new project's agent to finish");
        await loop.Do(() => host.LocalOnly = true);

        // A new agent with photos: uploaded before it exists, and its first message comes with them and may read their folder.
        var draft = "new-" + new string('b', 32);
        var photo = new ByteArrayContent(new byte[] { 0xFF, 0xD8, 0xFF, 1 });
        photo.Headers.ContentType = new("application/octet-stream");
        var up = new HttpRequestMessage(HttpMethod.Post, $"/api/agents/{draft}/files?name=IMG_1.jpg") { Content = photo };
        up.Headers.Add("Origin", site);
        var uploaded = await http.SendAsync(up);
        var fileId = JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
        var began = await Ask("tasks", new { title = "Photo", prompt = "What is this?", folder, launch = true, provider = "claude", draft, files = new[] { fileId } });
        turn = Next();
        var sentPath = turn.Prompt.Split('\n').Last(l => l.StartsWith("- "))[2..].Trim();
        Check(turn.Prompt.Contains("What is this?") && File.ReadAllBytes(sentPath).Length == 4 && turn.Dirs.Contains(Path.GetDirectoryName(sentPath)), "The new agent is given the photo: " + turn.Prompt);
        Check((await State()).GetProperty("agents").EnumerateArray().Any(a => a.GetProperty("id").GetString() == began.GetProperty("agentId").GetString()), "The answer names the agent");
        // The id in the answer is gone after a restart; the chat's own id stays, and what syncs of it holds no path.
        var chat = SkreetStore.Shared.Db.Query("SELECT c.*, a.chat_uid AS linked FROM chats c JOIN tasks t ON t.id = c.task_id JOIN agents a ON a.task_id = t.id WHERE t.title = 'Photo'").Single();
        Check((string)chat["uid"] == await loop.Do(() => host.Agents[^1].ChatUid) && Equals(chat["linked"], chat["uid"]) && (string)chat["title"] == "What is this?", "New agent's chat has a lasting id: " + chat["title"]);
        Check((string)SkreetStore.Shared.Db.Scalar("SELECT prompt FROM tasks WHERE title = 'Photo'") == "What is this?", "The task's record doesn't name the photo's file");
        turn.End.SetResult(0);
        await Until(() => loop.Do(() => host.Agents.All(a => !a.Busy)).Result, "the photo's agent to finish");

        await PastChats(first);

        if (!Git.Available) { Console.WriteLine("  (worktree part skipped: git isn't installed)"); return; }
        var repo = Folder("repo");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n");
        foreach (var line in new[] { "init -q -b main", "add .", "-c user.name=Test -c user.email=test@example.invalid -c commit.gpgsign=false commit -q -m first" })
        {
            using var p = Process.Start(new ProcessStartInfo(Git.Exe, line) { WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true });
            p.WaitForExit();
            Check(p.ExitCode == 0, "git " + line);
        }
        await Ask("tasks", new { title = "Tree", prompt = "Change it", folder = repo, launch = true, worktree = true });
        turn = Next();
        Check(turn.Folder != repo && Git.IsSameOrUnder(turn.Folder, Platform.DataDir) && File.Exists(Path.Combine(turn.Folder, "a.txt")), "Works in its own worktree: " + turn.Folder);
        File.WriteAllText(Path.Combine(turn.Folder, "a.txt"), "two\n");
        turn.End.SetResult(0);
        await Until(() => loop.Do(() => host.Agents.All(a => !a.Busy)).Result, "the worktree's agent to finish");
        var changes = await Ask($"tasks/{Task0(await State(), "Tree").GetProperty("id").GetInt64()}/changes");
        Check(changes.GetRawText().Contains("a.txt"), "Its changes are listed");

        // The files its chat names (src/Remote/RemoteFiles.cs): this chat's own worktree only, and only for a paired page.
        var ids = (await State()).GetProperty("agents").EnumerateArray().Select(a => (Id: a.GetProperty("id").GetString(), Folder: a.GetProperty("folder").GetString())).ToList();
        string mine = ids.Single(a => a.Folder == turn.Folder).Id, other = ids.First(a => a.Folder != turn.Folder).Id;
        File.WriteAllText(Path.Combine(turn.Folder, ".env"), "KEY=TOP-SECRET");
        var shown = await Ask($"agents/{mine}/file?path=a.txt&line=1");
        Check(shown.GetProperty("lines")[0].GetString() == "two" && shown.GetProperty("line").GetInt32() == 1, "A file of its worktree: " + shown);
        await Ask($"agents/{mine}/file?path=" + Uri.EscapeDataString(Path.Combine(turn.Folder, "a.txt")));
        await Ask($"agents/{mine}/file?path=" + Uri.EscapeDataString(Path.Combine(repo, "a.txt")), expect: 403);
        await Ask($"agents/{mine}/file?path=.env", expect: 403);
        await Ask($"agents/{mine}/file?path=.git", expect: 403);
        await Ask($"agents/{other}/file?path=" + Uri.EscapeDataString(Path.Combine(turn.Folder, "a.txt")), expect: 403);
        await Ask("agents/0123456789abcdef0123456789abcdef/file?path=a.txt", expect: 404);   // as another computer's chat is named
        var links = await Ask($"agents/{mine}/links", new { paths = new[] { "a.txt", ".env", "../a.txt", "gone.txt" } });
        Check(links.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).SequenceEqual(new[] { "a.txt" }), "Only what can be shown is linked: " + links);
        using (var stranger = new HttpClient { BaseAddress = new Uri(site) })
            Check((int)(await stranger.GetAsync($"/api/agents/{mine}/file?path=a.txt")).StatusCode == 401, "Not without pairing");
        Check(File.ReadAllText(Path.Combine(repo, "a.txt")).Trim() == "one", "Your own checkout isn't touched");

        // The page's worktree box, a task that doesn't say, and a worktree that's gone (more in Worktrees()).
        await loop.Do(() => host.LocalOnly = true);
        Check((await Ask("worktree?folder=" + Uri.EscapeDataString(repo))).GetProperty("can").GetBoolean() && !(await Ask("worktree?folder=" + Uri.EscapeDataString(folder))).GetProperty("can").GetBoolean(), "Which folders can have one");
        await Ask("tasks", new { title = "Page unsaid", prompt = "p", folder = repo, launch = false });
        await Ask("tasks", new { title = "Page unticked", prompt = "p", folder = repo, launch = false, worktree = false });
        SkreetOs.TaskItem Kept(string title) => SkreetStore.Shared.GetTask(Task0(State().Result, title).GetProperty("id").GetInt64());
        Check(Kept("Page unsaid").Worktree != null && Kept("Page unticked").Worktree == null, "Not said: its own worktree; unticked: none");
        var tree = Kept("Tree");
        TaskWorktreeTests.Delete(tree.Worktree);
        Check((await Ask($"tasks/{tree.Id}/launch", new { prompt = "Again" }, 409)).GetRawText().Contains("missing") && turns.Count == 0, "Its worktree is gone, so nothing starts");
        Check((await Ask($"tasks/{tree.Id}")).GetProperty("lost").ValueKind == JsonValueKind.Object, "The page is told");
        await Ask($"tasks/{tree.Id}/worktree", new { use = "archive" }, 409);
        await Ask($"tasks/{tree.Id}/worktree", new { use = "project" });
        Check(Kept("Tree").Worktree == null && (await Ask($"tasks/{tree.Id}")).GetProperty("lost").ValueKind == JsonValueKind.Null, "You chose the project folder");
    }
    finally { await server.StopAsync(); stop.Cancel(); }

    // A task's earlier chats (SKR-5003): the list, newest first, and each one read-only: the open agent's own, a closed chat from its
    // CLI's history on disk, one whose history is gone, an agent from before chats were kept, and what the orchestrator said about it.
    async Task PastChats(long task)
    {
        var key = Task0(await State(), "First").GetProperty("key").GetString();
        var store = SkreetStore.Shared;
        var histories = Folder("histories");
        App.Config.For("claude").Path = histories;
        string Session() => Guid.NewGuid().ToString();
        DateTime at = DateTime.UtcNow.AddDays(-3);
        void History(string id, params (string Role, string Text)[] lines)
        {
            var file = Path.Combine(histories, "made-up", id + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllLines(file, lines.Select((l, i) => JsonSerializer.Serialize(l.Role == "user"
                ? (object)new { type = "user", sessionId = id, timestamp = at.AddMinutes(i).ToString("o"), cwd = histories, message = new { role = "user", content = l.Text } }
                : new { type = "assistant", sessionId = id, timestamp = at.AddMinutes(i).ToString("o"), cwd = histories, message = new { role = "assistant", model = "claude-test", content = new[] { new { type = "text", text = l.Text } } } })));
        }
        // A closed chat with its history on disk, used three days ago; one whose history is gone, two days ago.
        string old = SkreetStore.NewUid(), gone = SkreetStore.NewUid(), oldSession = Session();
        store.SaveChat(new ChatRow(old, "claude") { Title = "An earlier question", SessionId = oldSession, TaskId = task }, used: true);
        store.SaveChat(new ChatRow(gone, "claude") { Title = "Lost one", SessionId = Session(), TaskId = task }, used: true);
        store.Db.Exec("UPDATE chats SET active_at=?, created_at=?, closed_at=? WHERE uid=?", at, at, at, old);
        store.Db.Exec("UPDATE chats SET active_at=?, created_at=?, closed_at=? WHERE uid=?", at.AddDays(1), at.AddDays(1), at.AddDays(1), gone);
        History(oldSession, ("user", "An earlier question"), ("assistant", "An earlier answer"), ("user", "And then?"), ("assistant", "Then this."));
        // An agent of the task from before chats were kept: only its row, with its session.
        var legacySession = Session();
        store.Db.Exec("INSERT INTO agents(task_id, provider, provider_session_id, title, created_at, updated_at) VALUES(?,?,?,?,?,?)", task, "claude", legacySession, "Legacy work", at.AddDays(-1), at.AddDays(-1));
        History(legacySession, ("user", "From long ago"), ("assistant", "Long ago answer"));
        // The orchestrator: two messages about it (yours, and its answer), and others that aren't.
        store.AddOrchestratorMessage("user", "Something else entirely");
        store.AddOrchestratorMessage("orchestrator", "Fine.");
        store.AddOrchestratorMessage("user", $"How is {key.ToLowerInvariant()} going?");
        store.AddOrchestratorMessage("orchestrator", "It's in QA now.");
        store.AddOrchestratorMessage("user", $"And {key}0?");   // another task's key that starts the same
        store.AddOrchestratorMessage("orchestrator", "No such task.");

        var list = (await Ask($"tasks/{task}/chats")).EnumerateArray().ToList();
        string Id(JsonElement c) => c.GetProperty("id").GetString();
        var active = list.Select(c => c.GetProperty("activeUtc").GetDateTime()).ToList();
        Check(active.SequenceEqual(active.OrderByDescending(x => x)), "Newest first");
        Check(list.Count(c => Id(c) == old) == 1 && list.Count(c => Id(c) == gone) == 1 && list.Count(c => Id(c) == TaskChats.Orchestrator) == 1, "Closed chats and the orchestrator are listed: " + list.Count);
        var legacy = list.Where(c => Id(c).StartsWith("agent-")).ToList();
        Check(legacy.Count == 1 && legacy[0].GetProperty("preview").GetString() == "Legacy work", "An agent from before chats were kept, once");
        Check(list.Single(c => Id(c) == old).GetProperty("preview").GetString() == "An earlier question" && list.Single(c => Id(c) == old).GetProperty("agentId").ValueKind == JsonValueKind.Null,
              "A closed chat: its first message as the preview, and not open");
        var live = list.Where(c => c.GetProperty("agentId").ValueKind == JsonValueKind.String).ToList();
        Check(live.Count >= 1 && live.All(c => c.GetProperty("kind").GetString() == "agent" && c.GetProperty("tool").GetString() == "Claude Code"), "The open agent's chat says it's open");
        var orch = list.Single(c => Id(c) == TaskChats.Orchestrator);
        Check(orch.GetProperty("count").GetInt32() == 2 && orch.GetProperty("preview").GetString().Contains("going?"), "The orchestrator's line: only what was about this task");

        var read = await Ask($"tasks/{task}/transcript?chat={old}");
        var texts = read.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()).ToList();
        Check(texts.SequenceEqual(new[] { "An earlier question", "An earlier answer", "And then?", "Then this." }) && read.GetProperty("earlier").GetInt32() == 0 &&
              read.GetProperty("messages")[1].GetProperty("who").GetString() == "claude-test" && read.GetProperty("chat").GetProperty("id").GetString() == old, "A closed chat is read from its CLI's history: " + string.Join("|", texts));
        read = await Ask($"tasks/{task}/transcript?chat={Id(legacy[0])}");
        Check(read.GetProperty("messages").GetArrayLength() == 2, "And an old agent's");
        read = await Ask($"tasks/{task}/transcript?chat={gone}");
        Check(read.GetProperty("messages").GetArrayLength() == 0 && read.GetProperty("problem").GetString().Contains("isn't on this computer"), "A chat whose history is gone says so");
        read = await Ask($"tasks/{task}/transcript?chat={Id(live[0])}");
        Check(read.GetProperty("messages").GetArrayLength() > 0 && read.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("text").GetString() == "Done it"), "The open agent's chat, as it has it");
        read = await Ask($"tasks/{task}/transcript?chat=orchestrator");
        Check(read.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()).SequenceEqual(new[] { $"How is {key.ToLowerInvariant()} going?", "It's in QA now." }), "The orchestrator's part, oldest first");

        await Ask($"tasks/{task}/transcript?chat=../../etc/passwd", expect: 400);
        await Ask($"tasks/{task}/transcript?chat={oldSession}", expect: 400);   // a CLI's session id is never what is asked for
        await Ask($"tasks/{task}/transcript?chat={SkreetStore.NewUid()}", expect: 404);
        var other = Task0(await State(), "Photo").GetProperty("id").GetInt64();
        await Ask($"tasks/{other}/transcript?chat={old}", expect: 404);   // not that task's
        await Ask("tasks/999999/chats", expect: 404);
        await Ask($"tasks/{other}/chats");
        Check(TaskChats.IsId("agent-12") && !TaskChats.IsId("agent-") && !TaskChats.IsId("agent-1x") && !TaskChats.IsId("agent-0") && !TaskChats.IsId("agent-99999999999999999999"), "Agent ids");
        Check(TaskChats.Names("see skr-012.", "SKR-012") && !TaskChats.Names("SKR-0123", "SKR-012") && !TaskChats.Names("XSKR-012", "SKR-012") && !TaskChats.Names(null, "SKR-012"), "A task's key in a message");
        var many = Enumerable.Range(0, TaskChats.MaxMessages + 5).Select(i => new RemoteMessage("user", null, "m" + i, null, null)).ToList();
        var cut = TaskChats.Transcript(null, many);
        Check(cut.Earlier == 5 && cut.Messages.Count == TaskChats.MaxMessages && cut.Messages[^1].Text == "m" + (TaskChats.MaxMessages + 4), "A long chat: its newest messages");
        App.Config.For("claude").Path = null;
    }
}
