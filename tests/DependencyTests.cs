using System.Text.Json;
using SkreetOs;

// Tasks that wait on other tasks: the database (src/Store.Dependencies.cs), what waiting means (src/TaskDependencies.cs), the launch queue, the
// orchestrator's action, and sync in any order and between versions (docs/SYNC.md 21). Made-up data in the scratch folder only. Also
// compiled into the Linux checks.
static class DependencyTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Dependencies: " + message);
    }

    static string dir;
    static readonly DateTime Now = new(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc);
    static readonly string HubProfile = SkreetStore.NewUid();
    static string Folder(string name) => Directory.CreateDirectory(Path.Combine(dir, name)).FullName;
    static SkreetStore NewStore(string name) => new(Path.Combine(Folder(name), "skreetos.db"));

    public static void Run(string temp)
    {
        dir = Directory.CreateDirectory(Path.Combine(temp, "dependencies")).FullName;
        Links();
        Loops();
        Statuses();
        Upgrade();
        Queue();
        Actions();
        AnyOrder();
        OlderHubThenNewer();
        OlderOwner();
        OnTheWire();
    }

    // A project with tasks in it, by name.
    sealed class Board : IDisposable
    {
        public readonly SkreetStore Store;
        public readonly long Project;
        public Board(string name)
        {
            Store = NewStore(name);
            Project = Store.ProjectFor(Folder(name + " shop"));
        }
        public long Add(string title, long? project = null) => Store.CreateTask(project ?? Project, title).Id;
        public string Set(long task, params long[] on) => Store.SetDependencies(task, on);
        public TaskItem this[long id] => Store.GetTask(id);
        public string Waits(long id) => string.Join(",", this[id].WaitsOn.Select(d => d.Id));
        public void Status(long id, params TaskState[] to) { foreach (var s in to) Check(Store.MoveTask(id, s, byUser: true), $"moved to {s}"); }
        public void Dispose() => Store.Dispose();
    }

    static void Links()
    {
        using var b = new Board("links");
        long one = b.Add("One"), two = b.Add("Two"), three = b.Add("Three"), other = b.Add("Other", b.Store.ProjectFor(Folder("links other")));
        Check(b[one].WaitsOn.Count == 0 && TaskDependencies.Line(b[one]) == null && TaskDependencies.Problem(b[one]) == null, "nothing at first");
        var before = b[one].UpdatedUtc;
        Thread.Sleep(5);
        Check(b.Set(one, two, three) == null && b.Waits(one) == $"{two},{three}" && b[one].UpdatedUtc > before, "on two tasks");
        Check(b.Store.ListTasks(false).Single(t => t.Id == one).WaitsOn.Count == 2, "in the list too");

        // Refused, each with its reason, and nothing of the list is kept.
        foreach (var (on, why) in new[] { (new[] { two, one }, "can't wait on itself"), (new[] { two, two }, "twice"), (new[] { two, other }, "another project"), (new[] { two, 999L }, "isn't in the database") })
            Check(b.Set(one, on) is string said && said.Contains(why) && b.Waits(one) == $"{two},{three}", why + ": " + b.Set(one, on));
        Check(b.Set(999, two) != null, "a task that isn't there");
        // The table itself refuses the first two as well, whoever writes to it.
        foreach (var on in new[] { one, two })
        {
            bool refused = false;
            try { b.Store.Db.Exec("INSERT INTO task_dependencies(task_id, depends_on, created_at) VALUES(?,?,?)", one, on, Now); } catch (InvalidOperationException) { refused = true; }
            Check(refused, "the database takes no self-link and no duplicate");
        }
        Check(b.Set(one, Enumerable.Range(0, 51).Select(i => b.Add("Many " + i)).ToArray())?.Contains("at most 50") == true, "not without end");

        Check(b.Set(one, three) == null && b.Waits(one) == three.ToString(), "replaced");
        b.Store.Db.Exec("DELETE FROM tasks WHERE id=?", three);
        Check(b.Waits(one) == "", "a deleted task isn't waited for");
        Check(b.Set(one, two) == null && b.Set(one) == null && b.Waits(one) == "", "cleared");
        Check(b.Store.OpenTasksIn(Folder("links shop")).Count == 53 && b.Store.OpenTasksIn(Folder("nothing here")).Count == 0 && b.Store.OpenTasksIn("\0").Count == 0 &&
              (long)b.Store.Db.Scalar("SELECT COUNT(*) FROM projects") == 2, "looking for tasks to wait on makes no project");
    }

    static void Loops()
    {
        using var b = new Board("loops");
        var t = Enumerable.Range(0, 5).Select(i => b.Add("Step " + i)).ToArray();
        for (int i = 1; i < 5; i++) Check(b.Set(t[i], t[i - 1]) == null, "a chain");
        foreach (var last in t.Skip(1)) Check(b.Set(t[0], last)?.Contains("already waits on") == true && b.Waits(t[0]) == "", "a loop of any length");
        Check(b.Set(t[4], t[3], t[0], t[1]) == null, "two ways to the same task aren't a loop");
        Check(b.Set(t[1]) == null && b.Set(t[0], t[1]) == null, "once a link is gone, the other way round is fine");
        // Resolved ones count too: reopened, it would be a loop.
        b.Status(t[2], TaskState.Resolved);
        Check(b.Set(t[2], t[3])?.Contains("already waits on") == true, "also through a closed task");
    }

    static void Statuses()
    {
        using var b = new Board("statuses");
        long first = b.Add("First"), then = b.Add("Then");
        string key = b[first].Key, mine = b[then].Key;
        Check(b.Set(then, first) == null, "set");
        void Shows(string line, bool attention, string what) =>
            Check(TaskDependencies.Line(b[then]) is var l && l?.Text == line && (l?.Attention ?? false) == attention && (TaskDependencies.Problem(b[then]) == null) == (line == null), $"{what}: {l}");
        Shows("Waits on " + key, false, "backlog");
        b.Status(first, TaskState.InProgress);
        Check(TaskDependencies.Problem(b[then]) == $"{mine} still waits on {key} (In progress).", "by name, with where it is: " + TaskDependencies.Problem(b[then]));
        b.Status(first, TaskState.Qa);
        Shows("Waits on " + key, false, "in QA it isn't accepted yet");
        b.Status(first, TaskState.Resolved);
        Shows(null, false, "resolved: the line is gone");
        Check(b[then].Status == TaskState.Backlog && b[then].Agents.Count == 0 && b.Waits(then) == first.ToString(), "nothing starts by itself, and the link stays");
        b.Status(first, TaskState.InProgress);
        Shows("Waits on " + key, false, "reopened: it waits again");
        b.Status(first, TaskState.Cancelled);
        Shows($"Waits on {key} (cancelled) · needs attention", true, "cancelled");
        var second = b.Add("Second");
        b.Set(then, first, second);
        Shows($"Waits on {key} (cancelled), {b[second].Key} · needs attention", true, "with another");
        Check(TaskDependencies.ScheduleNote(b[then]) == $"{mine}'s schedule started its agent while it still waits on {key} and {b[second].Key}.", "for a schedule: " + TaskDependencies.ScheduleNote(b[then]));
        b.Set(then, second);
        Shows("Waits on " + b[second].Key, false, "the cancelled one taken off");
        b.Status(then, TaskState.Resolved);
        Check(TaskDependencies.Line(b[then]) == null && TaskDependencies.Problem(b[then]) != null, "a closed task shows no line, but an agent would reopen it");
        b.Status(second, TaskState.Resolved);
        Check(TaskDependencies.Problem(b[then]) == null && TaskDependencies.ScheduleNote(b[then]) == null, "all resolved");
        Check(TaskDependencies.Line(new (string, string)[] { ("A-1", "Backlog"), (null, null) }).Text == "Waits on A-1, a task that isn't here yet", "one that's missing in a copy");
    }

    // Databases as an older SkreetOs left them.
    static void Upgrade()
    {
        foreach (var version in new[] { 4, 11 })
        {
            var file = Path.Combine(Folder("version " + version), "skreetos.db");
            long first, second;
            using (var old = SyncStoreTests.Previous.Open(file, version))
            {
                var project = SyncStoreTests.Previous.Project(old, Folder("old shop"), "OLD");
                first = SyncStoreTests.Previous.Task(old, project, "First").Id;
                second = SyncStoreTests.Previous.Task(old, project, "Second").Id;
                Check(old.Query("SELECT 1 FROM sqlite_master WHERE name='task_dependencies'").Count == 0, "the old format has no such table");
            }
            using var store = new SkreetStore(file);
            Check(store.Version == SkreetStore.Migrations.Length && store.HeldBack == null && store.ListTasks(false).Select(t => t.Title).Order().SequenceEqual(new[] { "First", "Second" }), $"version {version} keeps its tasks");
            if (version == 4)   // from the versions before sync there's a checked backup first (Store.cs, Migrate)
                Check(WinSqlite.Query(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(file), "backups")).Single(), "PRAGMA user_version")[0].Values.Single() == "4", "after a backup");
            Check(store.GetTask(first).WaitsOn.Count == 0 && store.SetDependencies(second, new[] { first }) == null && store.GetTask(second).WaitsOn.Single().Key == "OLD-001", "and can link them");
        }

        // Left on its old version, because no backup could be made: tasks still show and start, only links are refused.
        var held = Path.Combine(Folder("held back"), "skreetos.db");
        long task;
        using (var old = SyncStoreTests.Previous.Open(held)) task = SyncStoreTests.Previous.Task(old, SyncStoreTests.Previous.Project(old, Folder("held shop"), "HEL"), "First").Id;
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(held), "backups"), "a file where the folder should be");
        using var kept = new SkreetStore(held);
        Check(kept.HeldBack != null && kept.Version == 4 && kept.ListTasks(false).Single() is { WaitsOn.Count: 0 } t && TaskDependencies.Problem(t) == null, "it works without the table");
        Check(kept.SetDependencies(task, Array.Empty<long>())?.Contains("older version") == true, "and says why a link can't be saved");
    }

    // ---------------- starting an agent ----------------
    // The queue asks the program's own database, so this one takes its place meanwhile.
    static void AsShared(SkreetStore store, Action body)
    {
        var shared = typeof(SkreetStore).GetProperty(nameof(SkreetStore.Shared));
        var before = SkreetStore.Shared;
        shared.SetValue(null, store);
        try { body(); } finally { shared.SetValue(null, before); }
    }

    static void Queue()
    {
        using var b = new Board("queue");
        long first = b.Add("First"), then = b.Add("Then");
        b.Set(then, first);
        AsShared(b.Store, () =>
        {
            int filed = 0, launched = 0;
            Action whileMaking = null;
            var q = new TaskLaunchQueue(new LaunchSteps
            {
                File = j => { filed++; j.TaskId = j.Request.TaskId ?? then; return Task.CompletedTask; },
                NeedsWorktree = j => j.Request.Worktree, MakeWorktree = _ => { whileMaking?.Invoke(); return Task.CompletedTask; },
                Launch = j => { if (j.Request.StartUtc == null) launched++; return Task.CompletedTask; }
            });
            bool Ends(LaunchJob j) { Check(j.Completion.Wait(5000), "it ends"); return j.Completion.Result; }
            NewTaskRequest Ask(long? task, bool anyway = false, bool launch = true, DateTime? start = null, bool worktree = false) =>
                new() { TaskId = task, Prompt = "p", Launch = launch, StartWaiting = anyway, StartUtc = start, Worktree = worktree };

            var job = q.Enqueue(Ask(then));
            Check(!Ends(job) && job.Waiting && job.Error.Contains(b[first].Key) && filed == 0 && launched == 0, "refused before anything is changed: " + job.Error);
            Check(q.Retry(job.Id) && !Ends(job) && job.Waiting && launched == 0, "Retry isn't Start anyway");
            Check(q.Retry(job.Id, startWaiting: true) && Ends(job) && launched == 1 && !job.Waiting, "Start anyway");
            Check(Ends(q.Enqueue(Ask(then, anyway: true))) && launched == 2, "said from the start");
            Check(!Ends(q.Enqueue(Ask(then))) && launched == 2, "once isn't for ever");
            Check(Ends(q.Enqueue(Ask(then, launch: false))) && Ends(q.Enqueue(Ask(then, start: DateTime.UtcNow.AddHours(1)))), "filing and scheduling aren't refused");
            int so = launched;
            var made = q.Enqueue(Ask(null));
            Check(!Ends(made) && made.Waiting && made.TaskId == then && launched == so, "a new task that waits is filed, and not started");

            b.Status(first, TaskState.Resolved);
            Check(launched == so && Ends(q.Enqueue(Ask(then))) && launched == so + 1, "once it's resolved it starts, when you ask");
            // A read that fails isn't "doesn't wait": the job fails, and Retry looks again.
            b.Store.Db.Exec("ALTER TABLE task_dependencies RENAME TO away");
            var blind = q.Enqueue(Ask(then));
            Check(!Ends(blind) && !blind.Waiting && launched == so + 1, "nothing starts when it can't be read");
            b.Store.Db.Exec("ALTER TABLE away RENAME TO task_dependencies");
            Check(q.Retry(blind.Id) && Ends(blind) && launched == so + 2, "and Retry looks again");
            so++;
            // Reopened while the worktree was made.
            whileMaking = () => b.Status(first, TaskState.InProgress);
            var late = q.Enqueue(Ask(then, worktree: true));
            Check(!Ends(late) && late.Waiting && launched == so + 1, "looked at again right before the start");

            // Start anyway is for what it waited on then: the worktree fails, another task is added, and Retry isn't a yes to that one.
            long added = b.Add("Added later");
            whileMaking = () => throw new InvalidOperationException("no worktree");
            var once = q.Enqueue(Ask(then, anyway: true, worktree: true));
            Check(!Ends(once) && !once.Waiting && launched == so + 1, "the worktree failed");
            whileMaking = null;
            b.Set(then, first, added);
            Check(q.Retry(once.Id) && !Ends(once) && once.Waiting && once.Error.Contains(b[added].Key) && launched == so + 1, "a task added since is asked about: " + once.Error);
            Check(q.Retry(once.Id, startWaiting: true) && Ends(once) && launched == so + 2, "and Start anyway counts for both");
            // Without a new one, Retry goes on with the yes it had.
            whileMaking = () => throw new InvalidOperationException("no worktree");
            var same = q.Enqueue(Ask(then, anyway: true, worktree: true));
            Check(!Ends(same), "the worktree failed again");
            whileMaking = null;
            Check(q.Retry(same.Id) && Ends(same) && launched == so + 3, "the same tasks aren't asked about twice");
        });

        // A worktree that's owed and then comes another way (an archive that's restored) isn't owed any more, without a restart.
        AsShared(b.Store, () =>
        {
            var q = new TaskLaunchQueue(new LaunchSteps
            {
                File = j => { j.TaskId = j.Request.TaskId; return Task.CompletedTask; }, NeedsWorktree = _ => false,
                MakeWorktree = _ => Task.CompletedTask, Launch = _ => Task.CompletedTask
            });
            Check(q.Enqueue(new() { TaskId = first, Prompt = "p", WorktreeLater = true }).Completion.Result && q.OwesWorktree(first), "owed for later");
            b.Store.Db.Exec("UPDATE tasks SET worktree=? WHERE id=?", Folder("came back"), first);
            Check(!q.OwesWorktree(first), "not once it has one");
        });

        var drafts = Path.Combine(dir, "drafts.json");
        new NewTaskDraftStore(drafts).Put(new NewTaskDraft { Prompt = "Later", WaitsOn = new() { first, then } });
        Check(new NewTaskDraftStore(drafts).Get(null).WaitsOn.SequenceEqual(new[] { first, then }), "a draft keeps what you ticked");
    }

    // ---------------- the orchestrator ----------------
    static void Actions()
    {
        static List<OrchestratorAction> Said(string action) => Orchestrator.ParseReply(JsonDocument.Parse("{\"reply\":\"\",\"actions\":[" + action + "]}").RootElement).Actions;
        var set = Said("""{"type":"set_dependencies","task_key":"skr-2","waits_on":["skr-1","SKR-3"]}""").Single();
        Check(set.TaskKey == "SKR-2" && set.WaitsOn.SequenceEqual(new[] { "SKR-1", "SKR-3" }), "read");
        Check(Said("""{"type":"set_dependencies","task_key":"SKR-2","waits_on":[]}""").Single().WaitsOn.Count == 0, "an empty list clears");
        // Anything unclear must not clear the list.
        foreach (var list in new[] { "", ",\"waits_on\":null", ",\"waits_on\":\"SKR-1\"", ",\"waits_on\":[1]", ",\"waits_on\":[\"SKR-1\",null]", ",\"waits_on\":[\"\"]", ",\"waits_on\":{}" })
            Check(Said("{\"type\":\"set_dependencies\",\"task_key\":\"SKR-2\"" + list + "}").Single().WaitsOn == null, "not taken as a list: " + list);
        foreach (var (said, want) in new[] { ("true", true), ("false", false), ("null", false), ("\"maybe\"", false), ("1", false) })
            Check(Said("{\"type\":\"launch_agent\",\"task_key\":\"SKR-2\",\"start_anyway\":" + said + "}").Single().StartAnyway == true == want, "start_anyway: " + said);
        Check(Orchestrator.Rules.Contains("set_dependencies") && Orchestrator.Rules.Contains("explicitly asks"), "the rules explain both");

        using var b = new Board("actions");
        long one = b.Add("One"), two = b.Add("Two"), three = b.Add("Three");
        string K(long id) => b[id].Key;
        string Do(long task, params long[] on) => TaskDependencies.Execute(b.Store, new(OrchestratorActions.SetDependencies, K(task), WaitsOn: on.Select(K).ToList()));
        Check(Do(two, one, three) == $"✓ {K(two)} depends on {K(one)}, {K(three)}" && b.Waits(two) == $"{one},{three}", "set");
        Check(Do(one, two).StartsWith("✗") && Do(one, two).Contains("already waits on") && b.Waits(one) == "", "a loop is refused with its reason");
        foreach (var bad in new OrchestratorAction[] { new(OrchestratorActions.SetDependencies, K(two), WaitsOn: new[] { K(one), "NOPE-9" }), new(OrchestratorActions.SetDependencies, "NOPE-9", WaitsOn: new[] { K(one) }) })
            Check(TaskDependencies.Execute(b.Store, bad) is var no && no.StartsWith("✗") && no.Contains("NOPE-9") && b.Waits(two) == $"{one},{three}", "a made-up key changes nothing");
        Check(TaskDependencies.Execute(b.Store, new(OrchestratorActions.SetDependencies, K(two))).StartsWith("✗") && b.Waits(two) == $"{one},{three}", "no list isn't an empty one");
        b.Status(one, TaskState.Resolved);
        b.Status(three, TaskState.Cancelled);
        Check(TaskDependencies.ForOrchestrator(b[two]) == $" · waits on {K(one)} [Resolved], {K(three)} [Cancelled, needs attention]", "in its snapshot: " + TaskDependencies.ForOrchestrator(b[two]));
        Do(two, one);
        Check(TaskDependencies.ForOrchestrator(b[two]).Contains("no longer waiting") && TaskDependencies.ForOrchestrator(b[one]) == "", "also when the wait is over");
        Check(Do(two).StartsWith("✓") && b.Waits(two) == "" && TaskDependencies.Execute(null, set).StartsWith("✗"), "cleared");
    }

    // ---------------- sync ----------------
    // One PC and the copy of it, without a line between them.
    sealed class Owner : IDisposable
    {
        public readonly Board Board;
        public readonly Guid Id = Guid.NewGuid();
        public readonly SyncOwner Sends;
        public Owner(string name)
        {
            Board = new Board(name);
            Sends = new SyncOwner(Board.Store, Id);
            Sends.Prepare(new SyncComputer("PC", "windows", "1", null, null));
        }
        public Guid Uid(long task) => SyncId.FromDatabase((string)Board.Store.Db.Scalar("SELECT uid FROM tasks WHERE id=?", task));
        public void Dispose() => Board.Dispose();
    }

    static string CopyFile(string name) => Path.Combine(dir, "copies", name, "sync", "replica.db");
    static SyncReplica Copy(string name) => SyncReplica.Open(CopyFile(name), Profile.Personal, HubProfile);
    static Dictionary<Guid, SyncTask> Tasks(SyncReplica copy, Guid owner) => new SyncCopy(Now, copy.Records(owner), new Dictionary<Guid, string>()).All<SyncTask>();

    static void Whole(SyncReplica copy, ISyncSource from, bool backwards = false)
    {
        var s = from.Snapshot();
        var id = SkreetStore.NewUid();
        copy.BeginSnapshot(from.Owner, id, s.At);
        var all = s.Parts.SelectMany(p => p).ToList();
        if (backwards) all.Reverse();
        foreach (var r in all) copy.AddToSnapshot(from.Owner, id, new[] { r });
        copy.EndSnapshot(from.Owner, id, all.Count, Now);
    }

    // As a session does. Returns whether everything had to be sent again.
    static bool Sync(SyncReplica copy, ISyncSource from)
    {
        for (bool whole = false; ;)
        {
            var batch = from.After(copy.Position(from.Owner));
            if (batch == null) { Check(!whole, "one snapshot is enough"); Whole(copy, from); whole = true; continue; }
            if (batch.From == batch.To) return whole;
            copy.Apply(from.Owner, batch, Now);
        }
    }

    // What the phone and the other PCs show for the task.
    static RemoteWaits Shown(SyncReplica copy, Guid owner, Guid task)
    {
        var all = new SyncShown(Now);
        all.Add(new SyncSeen(SyncId.ToDatabase(owner), "PC", true, null, null, null, false, new HashSet<Guid>(), "on"), new SyncCopy(Now, copy.Records(owner), new Dictionary<Guid, string>()));
        return all.Done(Array.Empty<RemoteCommand>()).Tasks.Single(t => t.Uid == SyncId.ToDatabase(task)).Waits;
    }

    static void AnyOrder()
    {
        // The other task arrives first, and the task that waits for it arrives first.
        foreach (var waitingFirst in new[] { false, true })
        {
            using var o = new Owner("order " + waitingFirst);
            var b = o.Board;
            using var copy = Copy("order " + waitingFirst);
            Sync(copy, o.Sends);
            long then = b.Add("Then"), first = b.Add("First");
            b.Set(then, first);
            if (waitingFirst) b.Store.Rename(first, "First of all");   // its newest change is now after the link
            var batch = o.Sends.After(copy.Position(o.Id));
            var seen = new List<string>();
            var from = batch.From;
            foreach (var r in batch.Records)
            {
                var to = new SyncPosition(r.Rev, SyncId.ToDatabase(r.ChangeId));
                copy.Apply(o.Id, new SyncBatch(from, to, new[] { r }), Now);
                from = to;
                if (Tasks(copy, o.Id).ContainsKey(o.Uid(then))) seen.Add(Shown(copy, o.Id, o.Uid(then))?.Text);
            }
            var line = "Waits on " + b[first].Key;
            Check(waitingFirst ? seen.SequenceEqual(new[] { "Waits on a task that isn't here yet", line }) : seen.SequenceEqual(new[] { line }), $"in either order ({waitingFirst}): {string.Join(" / ", seen)}");
            Check(Tasks(copy, o.Id)[o.Uid(then)].WaitsOn.Single() == o.Uid(first), "by its lasting id");

            // Each change of either side gets there.
            void Then(RemoteWaits want, string what) { Check(!Sync(copy, o.Sends) && Shown(copy, o.Id, o.Uid(then)) == want, what + ": " + Shown(copy, o.Id, o.Uid(then))); }
            b.Status(first, TaskState.Resolved);
            Then(null, "resolved");
            b.Status(first, TaskState.InProgress);
            Then(new(line, false), "reopened");
            b.Status(first, TaskState.Cancelled);
            Then(new(line + " (cancelled) · needs attention", true), "cancelled");
            b.Store.Db.Exec("DELETE FROM tasks WHERE id=?", first);
            Then(null, "deleted");
            Check(Tasks(copy, o.Id)[o.Uid(then)].WaitsOn == null, "with the link");
            var again = b.Add("Again");
            b.Set(then, again);
            Then(new("Waits on " + b[again].Key, false), "another");
            b.Set(then);
            Then(null, "cleared");

            // The same in a whole copy, in both orders.
            b.Set(then, again);
            using var fresh = Copy("whole " + waitingFirst);
            Whole(fresh, o.Sends, backwards: waitingFirst);
            Check(Shown(fresh, o.Id, o.Uid(then))?.Text == "Waits on " + b[again].Key, "a whole copy");
        }
    }

    // What a version without dependencies passes on or keeps: the same records, without the field it doesn't know.
    sealed class WithoutWaits(ISyncSource of) : ISyncSource
    {
        public Guid Owner => of.Owner;
        static IReadOnlyList<ISyncRecord> Drop(IReadOnlyList<ISyncRecord> all) => all.Select(r =>
        {
            if (r is not SyncRecord<SyncTask> { Data: not null }) return r;
            var data = System.Text.Json.Nodes.JsonNode.Parse(SyncWire.Data(r)).AsObject();
            data.Remove("waitsOn");
            return SyncWire.Make(r.Type, r.Uid, r.Owner, r.Rev, r.ChangeId, false, data.ToJsonString());
        }).ToList();
        public SyncBatch After(SyncPosition p, SyncPosition seen = null) => of.After(p, seen) is SyncBatch b ? b with { Records = Drop(b.Records) } : null;
        public SyncSnapshot Snapshot() => of.Snapshot() is SyncSnapshot s ? s with { Parts = s.Parts.Select(Drop) } : null;
    }

    static void AsOld(string name) { using var db = new SqliteDb(CopyFile(name)); db.Exec("PRAGMA user_version=2"); }

    // The hub is on the older version, one PC has dependencies, and another PC gets the first one's tasks from the hub. Then each is updated, in
    // both orders. Everything arrives without a hand on it, also when nothing changes on the first PC.
    static void OlderHubThenNewer()
    {
        foreach (var hubFirst in new[] { true, false })
        {
            string hubName = "hub " + hubFirst, pcName = "pc " + hubFirst;
            using var o = new Owner("owner " + hubFirst);
            var b = o.Board;
            long first = b.Add("First"), then = b.Add("Then");
            b.Set(then, first);
            var uid = o.Uid(then);
            var line = "Waits on " + b[first].Key;
            using (var hub = Copy(hubName))
            using (var pc = Copy(pcName))
            {
                Sync(hub, new WithoutWaits(o.Sends));
                Sync(pc, hub.Source(o.Id));
                Check(Tasks(hub, o.Id).Count == 2 && Shown(hub, o.Id, uid) == null && Shown(pc, o.Id, uid) == null, "an older hub has the tasks, without what they wait for");
                Check(!Sync(hub, new WithoutWaits(o.Sends)), "and that's all there is to it: the session goes on as usual");
                AsOld(pcName);
            }

            // The other PC is updated while the hub is still old: it asks again, once, and gets the same without the field. Its copy then ends where
            // the hub's does, in the new format, and still has to notice that the hub gets more later.
            if (!hubFirst)
            {
                using var hub = Copy(hubName);
                using var pc = Copy(pcName);
                Check(Tasks(pc, o.Id).Count == 2, "its records stay to look at meanwhile");
                Check(Sync(pc, hub.Source(o.Id)) && Shown(pc, o.Id, uid) == null && !Sync(pc, hub.Source(o.Id)), "from the old hub, once");
                Check(pc.Position(o.Id) == hub.Position(o.Id), "both end at the same change");
            }

            AsOld(hubName);
            using (var hub = Copy(hubName))
            {
                Check(Tasks(hub, o.Id).Count == 2, "after its update the hub still shows what it had");
                Check(Sync(hub, o.Sends) && Shown(hub, o.Id, uid)?.Text == line, "and asks for everything again");
                using var pc = Copy(pcName);
                Check(Sync(pc, hub.Source(o.Id)) && Shown(pc, o.Id, uid)?.Text == line, $"so does the PC behind it (hub first: {hubFirst})");
                Check(!Sync(hub, o.Sends) && !Sync(pc, hub.Source(o.Id)), "only once");
            }
        }
    }

    // A PC on the older version with a newer hub: nothing to show. Once that PC is updated, the hub gets it all again by itself.
    static void OlderOwner()
    {
        using var hub = Copy("newer hub");
        string file;
        Guid id;
        long first, then;
        using (var o = new Owner("older owner"))
        {
            (file, id) = (o.Board.Store.FilePath, o.Id);
            (first, then) = (o.Board.Add("First"), o.Board.Add("Then"));
            Sync(hub, new WithoutWaits(o.Sends));
            Check(Tasks(hub, id).Count == 2 && Shown(hub, id, o.Uid(then)) == null, "an older PC's tasks, as before");
            // Its database as version 11 has it.
            foreach (var sql in new[] { "DROP TRIGGER sync_task_dependencies_insert", "DROP TRIGGER sync_task_dependencies_delete", "DROP TABLE task_dependencies", "PRAGMA user_version=11" }) o.Board.Store.Db.Exec(sql);
        }
        using var store = new SkreetStore(file);
        Check(store.Version == SkreetStore.Migrations.Length && store.SetDependencies(then, new[] { first }) == null, "updated, and a link made before the first connection");
        var sends = new SyncOwner(store, id);
        sends.Prepare(new SyncComputer("PC", "windows", "1", null, null));
        var uid = SyncId.FromDatabase((string)store.Db.Scalar("SELECT uid FROM tasks WHERE id=?", then));
        Check(Sync(hub, sends) && Shown(hub, id, uid)?.Text == "Waits on " + store.GetTask(first).Key, "the link is there after the first connection");
        store.SetDependencies(then, Array.Empty<long>());
        Check(!Sync(hub, sends) && Shown(hub, id, uid) == null, "and later changes come one by one");
    }

    // The task record as a version without dependencies reads it.
    sealed record OldTask(Guid ProjectUid, string Key, string Title, string Status);

    static void OnTheWire()
    {
        using var o = new Owner("wire");
        long first = o.Board.Add("First"), then = o.Board.Add("Then");
        o.Board.Set(then, first);
        var records = o.Sends.Snapshot().Parts.SelectMany(p => p).ToDictionary(r => r.Uid);
        static string Json(ISyncRecord r) => JsonSerializer.Serialize(r, r.GetType(), JsonSerializerOptions.Web);
        string with = Json(records[o.Uid(then)]), without = Json(records[o.Uid(first)]);
        Check(!without.Contains("waitsOn"), "a task without dependencies is sent as it always was");
        Check(with.Contains("\"waitsOn\":[\"" + o.Uid(first)), "ids only: " + with);
        Check(JsonSerializer.Deserialize<OldTask>(JsonDocument.Parse(with).RootElement.GetProperty("data").GetRawText(), JsonSerializerOptions.Web) is { Title: "Then", Status: "Backlog" }, "an older version reads the rest");
        Check(SyncWire.Read(JsonDocument.Parse(without).RootElement) is SyncRecord<SyncTask> { Data.WaitsOn: null } && SyncWire.Read(JsonDocument.Parse(with).RootElement) is SyncRecord<SyncTask> { Data.WaitsOn: [var on] } && on == o.Uid(first), "and this one reads both");
        var many = string.Join(",", Enumerable.Range(0, SyncTask.MostWaits + 1).Select(_ => "\"" + Guid.NewGuid() + "\""));
        Check(SyncWire.Read(JsonDocument.Parse(with.Replace("\"" + o.Uid(first) + "\"", many)).RootElement) is SyncRecord<SyncTask> { Data.WaitsOn.Length: SyncTask.MostWaits }, "a list without end is cut off");

        SyncCommand Launch(object args) => SyncCommand.Read("task.launch", JsonSerializer.SerializeToElement(args), null, false, null, out _);
        var id = SkreetStore.NewUid();
        Check(Launch(new { task = id })?.On("startWaiting") == false && Launch(new { task = id, startWaiting = true })?.On("startWaiting") == true && Launch(new { task = id, startWaiting = "yes" }) == null, "Start anyway is a yes or nothing");
    }
}
