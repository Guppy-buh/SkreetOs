using System.Text.Json;
using SkreetOs;

// The owner's side of sending records (Sync/SyncOwner.cs, Store.Sync.cs) and task numbers in blocks (Store.Numbers.cs, Store.Pairing.cs);
// docs/SYNC.md 12: the owner's part of S2, S3, R1, R3 and R8, and R5 and R11 for numbers. Made-up data in the scratch folder only.
static class SyncOwnerTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync owner: " + message);
    }

    static Exception Fails(Action action)
    {
        try { action(); } catch (Exception ex) { return ex; }
        return null;
    }

    const string Fake = "sk-" + "Fake9ForTestingOnly98765";
    static readonly Guid Me = Guid.Parse("11111111-2222-3333-4444-555555555555");

    public static async Task Run(string temp)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, "sync owner")).FullName;
        UpgradeVersion6(dir);
        Unpaired(dir);
        NothingPrivate(dir);
        Keys(dir);
        MissingParents(dir);
        Limits(dir);
        RandomChanges(dir);
        RestoredBackup(dir);
        ChangesDuringSnapshot(dir);
        Pruning(dir);
        Busy(dir);
        if (Git.Available) Repos(dir); else Console.WriteLine("  (project addresses skipped: git isn't installed)");
        Numbers(dir);
        RunningOut(dir);
        Blocks(dir);
        ReplacedHub(dir);
        await Task.CompletedTask;
    }

    // ---------------- helpers ----------------
    static string NewFile(string dir, string name) => Path.Combine(Directory.CreateDirectory(Path.Combine(dir, name)).FullName, "skreetos.db");
    static SkreetStore New(string dir, string name) => new(NewFile(dir, name));
    static string FolderOf(string dir, string name) => Path.Combine(dir, "made up", name);
    static SyncComputer Computer(string name = "Test PC") => new(name, "Windows", "1.0", new SyncKeyBlock(1, 4999), [new SyncInstalledAgent("claude", "Claude")]);

    static SyncOwner Ready(SkreetStore store)
    {
        var o = new SyncOwner(store, Me);
        o.Prepare(Computer());
        return o;
    }

    static string Json(ISyncRecord r) => JsonSerializer.Serialize(r, r.GetType(), JsonSerializerOptions.Web);

    // What a copy would hold: each record's fields by its type and id.
    static void Apply(Dictionary<string, string> copy, IEnumerable<ISyncRecord> records)
    {
        foreach (var r in records)
        {
            Check(r.Owner == Me && r.Rev > 0 && r.ChangeId != Guid.Empty && r.Uid != Guid.Empty, "a whole record: " + r.Type);
            using var sent = JsonDocument.Parse(Json(r));
            Check(SyncWire.Data(SyncWire.Read(sent.RootElement)) == SyncWire.Data(r), "the same after the trip: " + r.Type);
            if (r.Deleted) copy.Remove(r.Type + " " + r.Uid); else copy[r.Type + " " + r.Uid] = SyncWire.Data(r);
        }
    }

    static Dictionary<string, string> Whole(SyncOwner o)
    {
        var copy = new Dictionary<string, string>();
        foreach (var part in o.Snapshot().Parts) Apply(copy, part);
        return copy;
    }

    static SyncPosition CatchUp(SyncOwner o, SyncPosition from, Dictionary<string, string> copy)
    {
        while (true)
        {
            var batch = o.After(from);
            Check(batch != null && batch.From == from && batch.To.Rev >= from.Rev, "it goes on from " + from?.Rev);
            if (batch.To == from) { Check(batch.Records.Count == 0, "nothing new, nothing sent"); return from; }
            Check(batch.Records.Count <= SyncWire.MaxRecords && (batch.Records.Count == 1 || batch.Records.Sum(SyncWire.Size) <= SyncWire.MaxBytes), "no batch over the limits");
            Apply(copy, batch.Records);
            from = batch.To;
        }
    }

    static void Same(Dictionary<string, string> a, Dictionary<string, string> b, string message) =>
        Check(a.Count == b.Count && a.All(r => b.TryGetValue(r.Key, out var other) && other == r.Value), $"{message}: {a.Count}/{b.Count}, " + string.Join(" | ", a.Except(b).Concat(b.Except(a)).Take(2)));

    static int Of(Dictionary<string, string> copy, string type) => copy.Keys.Count(k => k.StartsWith(type + " "));

    // One row of every type.
    static long Fill(SkreetStore store, string folder)
    {
        var (task, _) = store.CreateTask(store.ProjectFor(folder), "One");
        var agent = store.AddAgent(task, "claude", "opus", "high", "auto", folder, "An agent");
        store.AddSchedule(task, DateTime.UtcNow.AddDays(1), "daily", "claude", null, null, "auto");
        store.AddNeedsYou(task, "X-1", null, null, "Which one?");
        store.AddOrchestratorMessage("you", "Hello");
        store.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude") { TaskId = task, AgentId = agent, Title = "A chat" });
        return task;
    }

    // ---------------- turning it on ----------------
    static void UpgradeVersion6(string dir)
    {
        var file = NewFile(dir, "version 6");
        var profile = SkreetStore.NewUid();
        using (var old = SyncStoreTests.Previous.Open(file, 6))
        {
            var (task, _) = SyncStoreTests.Previous.Task(old, SyncStoreTests.Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First");
            SyncStoreTests.Previous.Work(old, task);
            old.Exec("INSERT INTO chats(uid, provider, task_id, created_at, active_at) VALUES(?,?,?,?,?)", SkreetStore.NewUid(), "claude", task, DateTime.UtcNow, DateTime.UtcNow);
            old.Exec("INSERT INTO sync_binding(id, profile_id, kind, hub_device_id, hub_key, address, confirmed, bound, block_start, block_end) VALUES(1,?,?,?,?,?,1,1,1,4999)",
                     profile, "Personal", SkreetStore.NewUid(), "made up", "hub.test");
            Check((long)old.Scalar("PRAGMA user_version") == 6 && old.Scalar("SELECT uid FROM tasks") == null, "a paired version 6 database, without ids");
        }
        using var store = new SkreetStore(file);
        Check(store.RecordsReady && !store.Tracking, "opening it only migrates");
        Check(store.Binding() is { Bound: true, UsedTo: 4999 } b && b.BoundTo == profile && b.Block == new SyncKeyBlock(1, 4999), "what it was bound to is filled in");
        var owner = new SyncOwner(store, Me);
        Check(owner.Snapshot() == null && owner.After(null) == null, "nothing to send before it's prepared");
        owner.Prepare(Computer());
        Check(store.Tracking, "tracking is on");
        foreach (var (table, _, _) in SkreetStore.Synced)
            Check(store.Db.Query("SELECT uid FROM " + table) is { Count: 1 } rows && SkreetStore.IsUid(rows[0]["uid"] as string), "every row has its id: " + table);
        Check(owner.After(null) == null, "a first copy needs a snapshot");
        store.SaveUsage(SyncId.ToDatabase(Me), JsonSerializer.Serialize(SyncUsage.From(RemoteUsage.None("No usage reported yet")), JsonSerializerOptions.Web));   // what the app's first scan gives
        var copy = Whole(owner);
        Check(SyncData.Types.Values.All(t => Of(copy, t) == 1) && copy.Count == 9, "with everything in it: " + string.Join(", ", copy.Keys));
        var at = store.Position();
        owner.Prepare(Computer());
        Check(store.Position() == at && owner.After(at) is { Records.Count: 0 } none && none.To == at, "preparing again changes nothing");
        owner.Prepare(Computer("New name"));
        Check(owner.After(at).Records.Single() is SyncRecord<SyncComputer> { Data.Name: "New name" } me && me.Uid == Me, "another name for this computer is a change");
        Check(SyncOwner.Describe("1.2", new SyncKeyBlock(1, 4999)) is { Version: "1.2", Platform: "Windows" or "Linux", KeyBlock.End: 4999, InstalledAgents: not null } d && d.Name == Environment.MachineName, "this computer describes itself");
    }

    static void Unpaired(string dir)
    {
        using var store = New(dir, "unpaired");
        Fill(store, FolderOf(dir, "alpha"));
        Check(new SyncOwner(store, Me).Snapshot() == null && store.Db.Query("SELECT 1 FROM sqlite_master WHERE type='trigger'").Count == 0 && store.Position() == null, "without a pairing there's no trigger and no line");

        // Nothing changed since tracking began: a snapshot still has a place in the list, which is never sent.
        store.StartTracking();
        store.SaveSelf(SyncId.ToDatabase(Me), JsonSerializer.Serialize(Computer(), JsonSerializerOptions.Web));
        store.Db.Exec("DELETE FROM sync_changes");
        var owner = new SyncOwner(store, Me);
        var at = owner.Snapshot().At;
        Check(at != null && store.HasPosition(at) && store.Db.Query("SELECT type FROM sync_changes").Select(l => (string)l["type"]).SequenceEqual(new[] { "start" }), "a line to begin at");
        Check(owner.Snapshot().At is var later && later != at && later.Rev > at.Rev && store.HasPosition(at), "each snapshot has its own, so a hub that needed another one passes that on too (docs/SYNC.md 21)");
        var copy = Whole(owner);
        Check(copy.Count == 8 && copy.Keys.All(k => !k.StartsWith("start")), "it isn't a record");
        store.AddOrchestratorMessage("you", "Later");
        Check(owner.After(at).Records.Single().Type == "orchestratorMessage", "and changes go on from it");

        // One that couldn't be brought up to date.
        var file = NewFile(dir, "held back");
        using (var old = SyncStoreTests.Previous.Open(file)) SyncStoreTests.Previous.Project(old, FolderOf(dir, "alpha"), "ALP");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(file), "backups"), "not a folder");
        using var held = new SkreetStore(file);
        Check(!held.RecordsReady && Fails(() => new SyncOwner(held, Me).Prepare(Computer())) is SyncTroubleException && !held.NeedsBlock() && held.HighestToReport() == 0 && held.CreateTask(1, "Works").Key == "ALP-001",
              "an older database sends nothing, and works as before");
    }

    // ---------------- S2 ----------------
    static void NothingPrivate(string dir)
    {
        using var store = New(dir, "s2");
        Fill(store, FolderOf(dir, "alpha"));
        store.SetWorktree(1, "x", "skreetos/ALP-001", "main", "x");
        var owner = Ready(store);
        // Every column that isn't in the list of what counts as a change, also one that is added later, and the one that is only a yes or no.
        int filled = 0;
        foreach (var (table, _, columns) in SkreetStore.Synced)
            foreach (var column in store.Db.Query($"PRAGMA table_info({table})").Where(c => (string)c["type"] == "TEXT").Select(c => (string)c["name"]).Where(c => c != "uid" && (!columns.Contains(c) || c == "worktree")))
            {
                store.Db.Exec($"UPDATE {table} SET {column}=?", $"marker-{table}-{column}");
                filled++;
            }
        Check(filled >= 14, "private columns to fill: " + filled);
        store.Event("marker-event", data: "marker-data");
        store.Db.Exec("INSERT INTO runs(agent_id, provider, session_id, state, status_phrase, started_at) VALUES(1,'marker-run','marker-run','marker-run','marker-run','marker-run')");
        store.SaveBinding(new SyncBinding("marker-profile", "Personal", "marker-hub", "marker-key", "marker-address", true), new SyncKeyBlock(1, 4999));
        store.NoteHighestKeys(new Dictionary<string, long> { ["MARK"] = 7 });

        var at = owner.Snapshot().At;
        var sent = owner.Snapshot().Parts.SelectMany(p => p).Select(Json).ToList();
        foreach (var (table, _, columns) in SkreetStore.Synced) store.Db.Exec($"UPDATE {table} SET {new[] { "provider", "name", "text", "summary" }.First(columns.Contains)}='changed'");
        var changes = owner.After(at).Records.Select(Json).ToList();
        Check(sent.Count == 8 && changes.Count == 7, $"every type went out both ways: {sent.Count}, {changes.Count}");
        foreach (var json in sent.Concat(changes)) Check(!json.Contains("marker", StringComparison.OrdinalIgnoreCase), "private: " + json);
        Check(sent.Any(j => j.Contains("\"hasWorktree\":true")), "only that there is a worktree");
    }

    // ---------------- S3 ----------------
    static void Keys(string dir)
    {
        using var store = New(dir, "s3");
        var several = $"Use {Fake} and password=Fake7!Testing";
        var (task, _) = store.CreateTask(store.ProjectFor(FolderOf(dir, "alpha")), several, summary: several);
        store.SetPrompt(task, several);
        store.AddAgent(task, "claude", null, null, "auto", dir, several);
        store.Db.Exec("UPDATE agents SET activity=?", several);
        store.AddNeedsYou(task, null, null, null, several);
        store.AddOrchestratorMessage("you", several);
        store.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude") { Name = several, Title = several });
        var owner = Ready(store);
        var sent = owner.Snapshot().Parts.SelectMany(p => p).ToList();
        foreach (var json in sent.Select(Json)) Check(!json.Contains("Fake9") && !json.Contains("Fake7"), "masked: " + json);
        var t = sent.OfType<SyncRecord<SyncTask>>().Single().Data;
        Check(new[] { t.Title, t.Summary, t.Prompt }.All(x => x.StartsWith("Use ") && x.Contains('•')), "the rest of the text stays: " + t.Prompt);
        Check(store.GetTask(task).Prompt == several, "and the owner's own text isn't changed");

        // Far too long, with a key across the limit, and signs that take six characters each in JSON.
        var at = store.Position();
        var filler = string.Concat(Enumerable.Repeat("дом ", (Util.MaxText - 12) / 4));
        var huge = filler + Fake + " " + string.Concat(Enumerable.Repeat("🎉 more ", 40_000));
        store.SetPrompt(task, huge);
        store.Rename(task, several, huge);
        store.AddOrchestratorMessage("orchestrator", new string('a', 300_000));
        store.AddOrchestratorMessage("orchestrator", string.Concat(Enumerable.Repeat("🎉", 50_000)));
        store.Db.Exec("UPDATE agents SET model=?, effort=?, activity=?", huge, huge, huge);
        var copy = new Dictionary<string, string>();
        CatchUp(owner, at, copy);
        Check(copy.Count == 4, "none of them holds up the others: " + string.Join(" ", copy.Keys));
        var all = owner.Snapshot().Parts.SelectMany(p => p).ToList();
        Check(all.All(r => SyncWire.Size(r) < 600_000 && !Json(r).Contains("Fake9") && !Json(r).Contains("\\uFFFD")), "all fit in a message, without part of a key or half a sign");
        t = all.OfType<SyncRecord<SyncTask>>().Single().Data;
        Check(t.Prompt.Length is > 19_000 and <= Util.MaxText && t.Summary == t.Prompt, "as much as fits: " + t.Prompt.Length);
        var texts = all.OfType<SyncRecord<SyncOrchestratorMessage>>().Select(m => m.Data.Text.Length).ToList();
        Check(texts.Count == 3 && texts.All(n => n <= Util.MaxText) && texts.Count(n => n > 19_900) == 2, "also one endless word: " + string.Join(" ", texts));
    }

    // ---------------- rows no copy could show ----------------
    static void MissingParents(string dir)
    {
        using var store = New(dir, "parents");
        Fill(store, FolderOf(dir, "alpha"));
        var owner = Ready(store);
        var copy = Whole(owner);
        var at = store.Position();
        store.Db.Exec("UPDATE agents SET task_id=NULL");
        store.Db.Exec("UPDATE needs_you SET task_id=999");
        store.Db.Exec("INSERT INTO agents(provider, created_at, updated_at) VALUES('codex','x','x')");
        var records = owner.After(at).Records;
        Check(records.Count == 3 && records.Where(r => r.Type == "agent").All(r => r.Deleted) && records.Single(r => r.Type == "need") is SyncRecord<SyncNeed> { Deleted: false, Data.TaskUid: null }, "an agent without a task is gone for others; a need without one isn't");
        at = CatchUp(owner, at, copy);
        Same(copy, Whole(owner), "a snapshot leaves out the same ones");
        store.Db.Exec("UPDATE agents SET task_id=1 WHERE provider='claude'");
        CatchUp(owner, at, copy);
        Check(Of(copy, "agent") == 1, "it's back with its task");
        Same(copy, Whole(owner), "and equal again");

        // A line whose row is gone, as when it's deleted right after the line was read: nothing for that line, and the place moves on.
        at = store.Position();
        store.AddOrchestratorMessage("you", "Gone");
        store.Db.Exec("UPDATE sync_changes SET uid=? WHERE rev=(SELECT MAX(rev) FROM sync_changes)", SkreetStore.NewUid());
        Check(owner.After(at) is { Records.Count: 0 } skipped && skipped.To == store.Position(), "a line with nothing to send is passed over");
    }

    static void Limits(string dir)
    {
        using var store = New(dir, "limits");
        var project = store.ProjectFor(FolderOf(dir, "alpha"));
        var owner = Ready(store);
        var at = store.Position();
        for (int i = 0; i < 450; i++) store.AddOrchestratorMessage("you", "Message " + i);
        Check(owner.After(at) is { Records.Count: SyncWire.MaxRecords } first && first.To.Rev == first.Records[^1].Rev && SyncId.ToDatabase(first.Records[^1].ChangeId) == first.To.ChangeId, "200 records, up to the last one's line");
        for (int i = 0; i < 30; i++) store.SetPrompt(store.CreateTask(project, "Long " + i).Id, string.Concat(Enumerable.Repeat("word ", 3_900)));
        var copy = new Dictionary<string, string>();
        CatchUp(owner, at, copy);
        Check(copy.Count == 480, "each once: " + copy.Count);   // not the project: only its counter changed
    }

    // ---------------- R1 without a network ----------------
    static void RandomChanges(string dir)
    {
        using var store = New(dir, "r1");
        var owner = Ready(store);
        var random = new Random(35);
        var copy = Whole(owner);
        var at = store.Position();
        long Any(string table) => store.Db.Query($"SELECT id FROM {table}") is { Count: > 0 } rows ? (long)rows[random.Next(rows.Count)]["id"] : 0;
        for (int i = 0; i < 1500; i++)
        {
            long task = Any("tasks");
            switch (task == 0 ? 0 : random.Next(9))
            {
                case 0: store.CreateTask(store.ProjectFor(FolderOf(dir, "p" + random.Next(4))), "Task " + i); break;
                case 1: store.Rename(task, "Renamed " + i, "Summary"); break;
                case 2: store.SetPrompt(task, new string('x', random.Next(3000)) + " " + i); break;
                case 3: store.AddAgent(task, "claude", null, null, "auto", dir); break;
                case 4: store.UpdateAgent(Any("agents"), "s" + i, "Activity " + i); break;
                case 5: store.AddOrchestratorMessage("you", "Message " + i); break;
                case 6: store.Db.Exec("DELETE FROM orchestrator_messages WHERE id=?", Any("orchestrator_messages")); break;
                case 7: store.SaveChat(new ChatRow(SkreetStore.NewUid(), "codex") { TaskId = task, AgentId = Any("agents") }); break;
                case 8: store.Db.Exec("DELETE FROM agents WHERE id=?", Any("agents")); break;
            }
            if (random.Next(40) != 0) continue;
            var batch = owner.After(at);
            Apply(copy, batch.Records);
            if (random.Next(3) != 0) at = batch.To;   // else the answer was lost, and the same comes again
        }
        CatchUp(owner, at, copy);
        Same(copy, Whole(owner), "after 1500 changes the copy is the owner's records");
    }

    // ---------------- R3 ----------------
    static void RestoredBackup(string dir)
    {
        string file = NewFile(dir, "r3"), restored = NewFile(dir, "r3 restored");
        SyncPosition shared, last;
        using (var store = new SkreetStore(file))
        {
            Fill(store, FolderOf(dir, "alpha"));
            Ready(store);
            shared = store.Position();
            DbBackup.Run(file, restored);
            for (int i = 0; i < 5; i++) store.AddOrchestratorMessage("you", "Lost " + i);
            last = store.Position();
        }
        using (var store = new SkreetStore(restored))
        {
            var owner = Ready(store);
            Check(owner.After(last) == null, "a position from after the backup isn't known");
            for (int i = 0; i < 9; i++) store.AddOrchestratorMessage("you", "Other " + i);
            Check(store.Position().Rev > last.Rev && owner.After(last) == null, "also once there are more changes than were lost");
            Check(owner.After(shared)?.Records.Count == 9, "one from before the backup still is");
            Check(!Whole(owner).Values.Any(d => d.Contains("Lost")), "and the snapshot is what the owner has now");
        }
    }

    // ---------------- R8 ----------------
    static void ChangesDuringSnapshot(string dir)
    {
        using var store = New(dir, "r8");
        var project = store.ProjectFor(FolderOf(dir, "alpha"));
        for (int i = 0; i < 350; i++) store.CreateTask(project, "Task " + i);
        for (int i = 0; i < 350; i++) store.AddOrchestratorMessage("you", "Message " + i);
        var owner = Ready(store);
        var snapshot = owner.Snapshot();
        var copy = new Dictionary<string, string>();
        int part = 0;
        foreach (var records in snapshot.Parts)
        {
            Check(records.Count <= SyncWire.MaxRecords && records.All(r => r.Rev == snapshot.At.Rev && SyncId.ToDatabase(r.ChangeId) == snapshot.At.ChangeId && !r.Deleted), "every record stands at the snapshot's position");
            Apply(copy, records);
            part++;
            store.Rename(part, "Changed after it was read " + part);
            store.Rename(350 - part, "Changed before or after " + part);
            store.CreateTask(project, "Added " + part);
            store.Db.Exec("DELETE FROM orchestrator_messages WHERE id IN (?, ?)", part, 350 - part);
            store.AddOrchestratorMessage("you", "Added " + part);
        }
        Check(part >= 4, "in parts: " + part);
        CatchUp(owner, snapshot.At, copy);
        Same(copy, Whole(owner), "whatever changed meanwhile comes after it");
    }

    // ---------------- change lines older than 30 days ----------------
    static void Pruning(string dir)
    {
        using var store = New(dir, "prune");
        var owner = Ready(store);
        var places = new List<SyncPosition>();
        for (int i = 0; i < 2500; i++) { store.AddOrchestratorMessage("you", "M" + i); if (i % 100 == 0) places.Add(store.Position()); }
        store.PruneChanges(DateTime.UtcNow.AddDays(-30));
        Check(places.All(store.HasPosition), "new lines stay");
        store.Db.Exec("UPDATE sync_changes SET at=? WHERE rev <= ?", DateTime.UtcNow.AddDays(-31), places[20].Rev);
        owner.Prepare(Computer());
        Check(places.Take(20).All(p => owner.After(p) == null) && places.Skip(20).All(p => owner.After(p) != null), "the newest old line stays, and nothing below it");
        Check((long)store.Db.Scalar("SELECT COUNT(*) FROM sync_changes WHERE rev < ?", places[20].Rev) == 0 && owner.After(places[20]).Records[0].Rev == places[20].Rev + 1, "so no position has a gap after it");
        store.Db.Exec("UPDATE sync_changes SET at=?", DateTime.UtcNow.AddDays(-31));
        var last = store.Position();
        owner.Prepare(Computer());
        Check(store.Position() == last && (long)store.Db.Scalar("SELECT COUNT(*) FROM sync_changes") == 1 && owner.After(last) != null, "a computer that was quiet for long keeps its position");
    }

    static void Busy(string dir)
    {
        var file = NewFile(dir, "busy");
        using var store = new SkreetStore(file);
        using var other = new SqliteDb(file);
        other.Exec("BEGIN IMMEDIATE");
        var said = Fails(() => new SyncOwner(store, Me).Prepare(Computer()));
        other.Exec("ROLLBACK");
        Check(said is SyncTroubleException && !said.Message.Contains("SELECT") && !said.Message.Contains("UPDATE") && !said.Message.Contains(dir), "a busy database is trouble that passes: " + said?.Message);
        Ready(store);
        Check(store.Tracking, "and the next try works");
    }

    // ---------------- a project's address ----------------
    static void Repos(string dir)
    {
        using var store = New(dir, "repos");
        var repo = Directory.CreateDirectory(FolderOf(dir, "with git")).FullName;
        var plain = Directory.CreateDirectory(Path.Combine(dir, "without git")).FullName;
        void Do(params string[] args) { var r = Git.Run(repo, args); Check(r.Ok, "git " + args[0] + ": " + r.Message); }
        Do("init", "-q");
        long project = store.ProjectFor(repo), gone = store.ProjectFor(Path.Combine(dir, "not there"));
        store.Db.Exec("UPDATE projects SET repo='host.test/kept/one' WHERE id=?", gone);
        string Repo(long id) => store.Db.Scalar("SELECT repo FROM projects WHERE id=?", id) as string;
        var owner = Ready(store);
        Check(Repo(project) == null, "no remote, no address");

        Do("remote", "add", "upstream", "https://fakeuser:FakeOnlyToken7@host.test/team/app.git");
        var at = store.Position();
        owner.RefreshRepos();
        Check(Repo(project) == "host.test/team/app.git", "the only remote, whatever its name: " + Repo(project));
        Check(owner.After(at).Records.Single() is SyncRecord<SyncProject> { Data.Repo: "host.test/team/app.git" }, "getting one is a change");
        at = store.Position();
        owner.RefreshRepos();
        Check(store.Position() == at, "the same again isn't");
        Do("remote", "add", "fork", "git@host.test:me/app.git");
        owner.RefreshRepos();
        Check(Repo(project) == null, "with two, neither is a guess");
        Do("remote", "add", "origin", "https://FakeOnlyToken7@host.test/own/app");
        owner.RefreshRepos();
        Check(Repo(project) == "host.test/own/app", "origin comes first");
        Check(!owner.Snapshot().Parts.SelectMany(p => p).Select(Json).Any(j => j.Contains("FakeOnly") || j.Contains("fakeuser")) && store.Db.Query("SELECT * FROM projects").All(r => !r.Values.Any(v => v is string s && s.Contains("FakeOnly"))),
              "no user name or token is stored or sent");
        foreach (var name in new[] { "origin", "fork", "upstream" }) Do("remote", "remove", name);
        owner.RefreshRepos();
        Check(Repo(project) == null && Repo(gone) == "host.test/kept/one", "no remote any more clears it; a folder that isn't there keeps what was known");
        if (Git.RepoRoot(plain) != null) return;   // the scratch folder is in a repository itself
        store.Db.Exec("UPDATE projects SET repo='host.test/kept/two' WHERE id=?", store.ProjectFor(plain));
        owner.RefreshRepos();
        Check(Repo(store.ProjectFor(plain)) == "host.test/kept/two", "nor does an error from git change it");
    }

    // ---------------- R5 and R11: task numbers ----------------
    static readonly DateTime Now = DateTime.UtcNow;
    static SyncBinding Bound(bool confirmed = true) => new("p", "Personal", SkreetStore.NewUid(), "made up", "hub.test", confirmed);

    static void Pair(SkreetStore hub, SkreetStore pc, string device) =>
        pc.SaveBinding(Bound(), hub.AddComputer(device, "PC", SkreetStore.NewUid(), pc.HighestToReport(), Now, pc.BlocksInUse()));

    static SkreetStore NewHub(string dir, string name)
    {
        var hub = New(dir, name);
        hub.CreateHub(SkreetStore.NewUid(), "Personal", "made up");
        return hub;
    }

    static string Next(SkreetStore s, string dir, string project) => s.CreateTask(s.ProjectFor(FolderOf(dir, project)), "T").Key;

    static void Numbers(string dir)
    {
        using var hub = NewHub(dir, "r5 hub");
        using var a = New(dir, "r5 a");
        using var b = New(dir, "r5 b");
        foreach (var s in new[] { hub, a, b }) Check(Next(s, dir, "app") == "APP-001" && Next(s, dir, "apple") == "APP-002", "one count before pairing");

        a.SaveBinding(Bound(confirmed: false), new SyncKeyBlock(10001, 14999));
        Check(Next(a, dir, "app") == "APP-003" && !a.NeedsBlock(), "a pairing that isn't confirmed changes nothing");
        a.ClearBinding();
        Pair(hub, a, SkreetStore.NewUid());
        Pair(hub, b, SkreetStore.NewUid());
        Check(a.Binding().Block == new SyncKeyBlock(1, 4999) && hub.Hub().Block == new SyncKeyBlock(5001, 9999) && b.Binding().Block == new SyncKeyBlock(10001, 14999), "a block each");
        var keys = new List<string>();
        for (int i = 0; i < 6; i++) foreach (var s in new[] { hub, a, b }) keys.Add(Next(s, dir, i % 2 == 0 ? "app" : "apple"));
        Check(keys.Distinct().Count() == 18 && keys.Take(3).SequenceEqual(["APP-5001", "APP-004", "APP-10001"]), "never the same key on two computers: " + string.Join(" ", keys));
        Check((long)b.Db.Scalar("SELECT COUNT(*) FROM tasks WHERE key IN ('APP-001','APP-002')") == 2, "existing tasks keep theirs");
        Check(Next(b, dir, "beta") == "BET-10001", "the block is for every prefix");
        Check(!hub.NeedsBlock() && !b.NeedsBlock(), "plenty left");

        // A restored backup: the hub knows higher numbers than the counter.
        b.NoteHighestKeys(new Dictionary<string, long> { ["APP"] = 10050, ["BET"] = 700, ["bad"] = 10060, ["X"] = 5, ["TOOLONG"] = 5, ["APP'--"] = 5, ["GAM"] = long.MaxValue, ["DEL"] = -1 });
        Check((long)b.Db.Scalar("SELECT COUNT(*) FROM sync_keys") == 2, "only what can be right is kept");
        b.NoteHighestKeys(new Dictionary<string, long> { ["APP"] = 10020 });
        b.NoteHighestKeys(null);
        Check(Next(b, dir, "app") == "APP-10051" && Next(b, dir, "apple") == "APP-10052", "numbers the hub has seen aren't given out again");
        Check(Next(b, dir, "beta") == "BET-10002", "one outside the block doesn't matter");
        b.Db.Exec("UPDATE projects SET next_number=3 WHERE prefix='APP'");
        b.Db.Exec("DELETE FROM sync_keys");
        Check(Next(b, dir, "app") == "APP-10007", "keys in use are skipped: a counter that starts again finds the first free one");
    }

    static void RunningOut(string dir)
    {
        using var hub = NewHub(dir, "out hub");
        using var pc = New(dir, "out pc");
        var device = SkreetStore.NewUid();
        Next(pc, dir, "app");
        Pair(hub, pc, device);
        pc.Db.Exec("UPDATE projects SET next_number=4900");
        Check(!pc.NeedsBlock() && Next(pc, dir, "app") == "APP-4900" && pc.NeedsBlock(), "it asks when fewer than 100 are left");
        pc.Db.Exec("UPDATE projects SET next_number=4999");
        Check(Next(pc, dir, "app") == "APP-4999", "the last one");
        for (int i = 0; i < 2; i++)
        {
            var said = Fails(() => Next(pc, dir, "app"));
            Check(said is InvalidOperationException && said.Message.StartsWith("This PC has no task numbers left for APP."), "then new tasks wait: " + said?.Message);
        }
        Check(Next(pc, dir, "beta") == "BET-001", "in that project only");
        var more = hub.AnotherBlock(device);
        Check(more == new SyncKeyBlock(10001, 14999) && hub.Computers().Single().Block == more, "the hub gives and remembers another block");
        pc.SaveBlock(more);
        Check(!pc.NeedsBlock() && Next(pc, dir, "app") == "APP-10001" && Next(pc, dir, "beta") == "BET-10001" && pc.HighestToReport() == 14999 && pc.BlocksInUse().SequenceEqual([0L, 2L]), "and it goes on there");
        Check(Fails(() => pc.SaveBlock(new SyncKeyBlock(9, 3))) is ArgumentException && Fails(() => pc.SaveBlock(null)) is ArgumentException && pc.Binding().Block == more, "nonsense isn't a block");
        Check(Fails(() => hub.AnotherBlock(SkreetStore.NewUid())) != null && hub.Hub().NextBlock == 3, "nor is there one for a stranger");

        // The hub takes its next block itself.
        Check(Next(hub, dir, "app") == "APP-5001", "the hub's first");
        hub.Db.Exec("UPDATE projects SET next_number=9999");
        Check(Next(hub, dir, "app") == "APP-9999" && Next(hub, dir, "app") == "APP-15001" && Next(hub, dir, "app") == "APP-15002", "the hub goes on in a new block");
        Check(hub.Hub() is { NextBlock: 4 } h && h.Block == new SyncKeyBlock(15001, 19999) && hub.AnotherBlock(device).Start == 20001, "which nobody else gets");
    }

    static void Blocks(string dir)
    {
        using var hub = NewHub(dir, "blocks");
        SyncKeyBlock Add(string device, long highest, params long[] inUse) => hub.AddComputer(device, "PC", SkreetStore.NewUid(), highest, Now, inUse);
        string first = SkreetStore.NewUid();
        Check(Add(first, 4999, 0).Start == 1 && hub.Hub().Block.Start == 5001, "nothing above 4999: the first PC's own block");
        Check(Add(first, 4999, 0).Start == 1 && hub.Hub().NextBlock == 2, "pairing again keeps it");
        Check(Add(SkreetStore.NewUid(), 0, 1).Start == 15001 && hub.Hub().Block.Start == 10001, "numbers in the hub's block: the hub moves, above everything");
        Check(Add(first, 32000, 0, 6).Start == 1 && Add(SkreetStore.NewUid(), 0).Start == 35001, "blocks that a restored hub forgot aren't given out");
        // Made up by another computer.
        var odd = Add(SkreetStore.NewUid(), long.MaxValue, Enumerable.Range(0, 5000).Select(i => long.MaxValue - i).Append(-5).ToArray());
        Check(odd.Start > 35001 && odd.End > odd.Start && Add(SkreetStore.NewUid(), long.MinValue).Start == odd.Start + 5000, "absurd numbers do no harm");
        var all = hub.Computers().Select(c => c.Block.Start).Append(hub.Hub().Block.Start).ToList();
        Check(all.Distinct().Count() == all.Count, "no block twice: " + string.Join(" ", all));

        // A PC comes to a new hub with numbers in a block that another one was given there. That one moves; the first block never does.
        using var fresh = NewHub(dir, "blocks taken");
        SyncKeyBlock Join(string device, long highest, params long[] inUse) => fresh.AddComputer(device, "PC", SkreetStore.NewUid(), highest, Now, inUse);
        SyncKeyBlock Now2(string device) => fresh.Computers().Single(c => c.DeviceId == device).Block;
        string x = SkreetStore.NewUid(), y = SkreetStore.NewUid(), z = SkreetStore.NewUid();
        Check(Join(x, 300, 0).Start == 1 && Join(y, 300, 0).Start == 10001 && Now2(x).Start == 1, "numbers from before pairing move nobody");
        Check(Join(z, 14999, 2).Start == 15001 && Now2(y).Start == 20001 && Now2(x).Start == 1 && fresh.Hub().Block.Start == 5001, "whoever was given a used block goes on in a new one: " + Now2(y));
    }

    static void ReplacedHub(string dir)
    {
        foreach (var swapped in new[] { false, true })
        {
            var name = "r11 " + swapped;
            using var old = NewHub(dir, name + " old");
            using var a = New(dir, name + " a");
            using var b = New(dir, name + " b");
            string first = SkreetStore.NewUid(), second = SkreetStore.NewUid();
            var keys = new List<string>();
            void Work(params SkreetStore[] all) { for (int i = 0; i < 4; i++) foreach (var s in all) keys.Add(Next(s, dir, i % 2 == 0 ? "app" : "apple")); }
            Pair(old, a, first);
            Pair(old, b, second);
            Work(a, b);
            a.ClearBinding();
            b.ClearBinding();
            Check(b.HighestToReport() == 14999 && b.BlocksInUse().SequenceEqual([2L]), "a PC remembers its blocks without a hub");
            using var hub = NewHub(dir, name + " new");
            foreach (var (pc, device) in swapped ? new[] { (b, second), (a, first) } : new[] { (a, first), (b, second) }) Pair(hub, pc, device);
            var blocks = new[] { a.Binding().Block.Start, b.Binding().Block.Start, hub.Hub().Block.Start };
            Check(blocks.Distinct().Count() == 3 && blocks[1] != 10001 && blocks[2] != 10001, "new blocks after Replace hub: " + string.Join(" ", blocks));
            Work(a, b, hub);
            Check(keys.Distinct().Count() == keys.Count && keys.Count == 20, "no key twice: " + string.Join(" ", keys));
        }
    }
}
