using System.Text;
using System.Text.Json;
using SkreetOs;

// The copies of other computers' records (src/Sync/SyncReplica.cs; docs/SYNC.md 12: R1 and R2 for the copy, R3's receiving half, R4, R7's
// relay, P8 for replica.db). Made-up data in the scratch folder only. Also compiled into the Linux checks (linux/tests).
static class SyncReplicaTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync copy: " + message);
    }

    static Exception Fails(Action action)
    {
        try { action(); } catch (Exception ex) { return ex; }
        return null;
    }
    static void Refused(string code, Action action, string message)
    {
        var ex = Fails(action);
        Check(ex is SyncRefusedException refused && refused.Code == code, $"{message}: refused, not {ex}");
    }
    static void Trouble(Action action, string message)
    {
        var ex = Fails(action);
        Check(ex is SyncTroubleException && !ex.Message.Contains(" · "), $"{message}: tried again later, in plain words, not {ex}");
    }

    static readonly DateTime Now = new(2026, 5, 4, 10, 0, 0, DateTimeKind.Utc);
    static readonly string Hub = SkreetStore.NewUid();
    static readonly string[] Tables = { "owners", "records", "lines", "highest_keys", "staging", "staged" };
    static string dir;

    static string NewFile(string name) => Path.Combine(dir, name, "sync", "replica.db");
    static SyncReplica Open(string file) => SyncReplica.Open(file, Profile.Personal, Hub);
    static string Json(IEnumerable<ISyncRecord> records) =>
        string.Join("\n", records.OrderBy(r => r.Type, StringComparer.Ordinal).ThenBy(r => SyncId.ToDatabase(r.Uid), StringComparer.Ordinal).Select(r => JsonSerializer.Serialize(r, r.GetType(), JsonSerializerOptions.Web)));

    // The copy's files as bytes, also while it's open. The -shm file is only SQLite's index of the -wal file.
    static Dictionary<string, byte[]> Bytes(string file) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(file)).Where(f => !f.EndsWith("-shm")).ToDictionary(f => Path.GetFileName(f), f =>
        {
            using var from = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var to = new MemoryStream();
            from.CopyTo(to);
            return to.ToArray();
        });
    static bool Same(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b) => a.All(f => b.TryGetValue(f.Key, out var other) && f.Value.SequenceEqual(other));
    static void CopyFiles(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to));
        foreach (var (name, bytes) in Bytes(from)) File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(to), name), bytes);
    }

    // Everything in the copy, read over another connection.
    static string Dump(string file)
    {
        using var db = new SqliteDb(file);
        return string.Join("\n", Tables.SelectMany(t => db.Query("SELECT * FROM " + t + " ORDER BY 1, 2, 3").Select(r => t + "|" + string.Join("|", r.Where(c => c.Key != "copy").Select(c => c.Value)))));
    }

    // ---------------- a made-up owner ----------------
    sealed class FakeOwner : ISyncSource
    {
        public Guid Owner { get; } = Guid.NewGuid();
        public readonly Dictionary<(string Type, Guid Uid), ISyncRecord> Now = new();
        public readonly List<(long Rev, Guid ChangeId, string Type, Guid Uid, bool Deleted)> Lines = new();
        long rev;

        public SyncPosition Position => Lines.Count == 0 ? null : new(Lines[^1].Rev, SyncId.ToDatabase(Lines[^1].ChangeId));

        public ISyncRecord Set(SyncData data, Guid? uid = null)
        {
            var type = SyncData.Types[data.GetType()];
            var id = uid ?? Guid.NewGuid();
            var change = Guid.NewGuid();
            Lines.Add((++rev, change, type, id, false));
            return Now[(type, id)] = (ISyncRecord)Activator.CreateInstance(typeof(SyncRecord<>).MakeGenericType(data.GetType()), id, Owner, rev, change, false, data);
        }

        public void Drop(ISyncRecord r) { Now.Remove((r.Type, r.Uid)); Lines.Add((++rev, Guid.NewGuid(), r.Type, r.Uid, true)); }

        public SyncBatch After(SyncPosition p, SyncPosition seen = null)
        {
            if (p == null || !Lines.Any(l => l.Rev == p.Rev && SyncId.ToDatabase(l.ChangeId) == p.ChangeId)) return null;
            var last = new Dictionary<(string, Guid), long>();
            foreach (var l in Lines) last[(l.Type, l.Uid)] = l.Rev;
            var take = Lines.Where(l => l.Rev > p.Rev && last[(l.Type, l.Uid)] == l.Rev).Take(SyncWire.MaxRecords).ToList();
            return new SyncBatch(p, take.Count == 0 ? p : new(take[^1].Rev, SyncId.ToDatabase(take[^1].ChangeId)),
                take.Select(l => l.Deleted ? SyncWire.Make(l.Type, l.Uid, Owner, l.Rev, l.ChangeId, true, null) : Now[(l.Type, l.Uid)]).ToList());
        }

        public SyncSnapshot Snapshot() => new(Position, Now.Values.ToList().Chunk(100));

        // A backup of it, and going back to that: another history from there on.
        public (List<ISyncRecord> Records, int Lines, long Rev) Save() => (Now.Values.ToList(), Lines.Count, rev);
        public void Restore((List<ISyncRecord> Records, int Lines, long Rev) old)
        {
            Now.Clear();
            foreach (var r in old.Records) Now[(r.Type, r.Uid)] = r;
            Lines.RemoveRange(old.Lines, Lines.Count - old.Lines);
            rev = old.Rev;
        }
    }

    static SyncTask NewTask(string key, string title = "A task", string prompt = null, string status = "Running", bool worktree = false) =>
        new(Guid.NewGuid(), key, title, null, prompt, status, "medium", false, "a", null, null, worktree, Now, Now, status == "Resolved" ? Now : null);
    static string Repeat(string text, int times) => string.Concat(Enumerable.Repeat(text, times));

    static void Snapshot(SyncReplica copy, ISyncSource from)
    {
        var s = from.Snapshot();
        var id = SkreetStore.NewUid();
        copy.BeginSnapshot(from.Owner, id, s.At);
        long count = 0;
        foreach (var part in s.Parts) { copy.AddToSnapshot(from.Owner, id, part); count += part.Count; }
        copy.EndSnapshot(from.Owner, id, count, Now);
    }

    // What a session does: go on from where the copy is, or start over.
    static void Sync(SyncReplica copy, ISyncSource from)
    {
        while (true)
        {
            var batch = from.After(copy.Position(from.Owner));
            if (batch == null) { Snapshot(copy, from); continue; }
            Check(batch.Records.Count <= SyncWire.MaxRecords, "a batch isn't too long");
            if (batch.From == batch.To) { Check(batch.Records.Count == 0, "nothing new is empty"); return; }
            copy.Apply(from.Owner, batch, Now);
        }
    }

    static void Equal(SyncReplica copy, FakeOwner owner, string message)
    {
        Check(copy.Position(owner.Owner) == owner.Position, message + ": same position");
        Check(Json(copy.Records(owner.Owner)) == Json(owner.Now.Values), message + ": same records");
    }

    public static async Task Run(string temp)
    {
        dir = Directory.CreateDirectory(Path.Combine(temp, "sync copies")).FullName;
        AllTypes();
        Batches();
        Refusals();
        Snapshots();
        HalfABatch();
        HalfASnapshot();
        Killed();
        OtherFiles();
        Damaged();
        Busy();
        NothingStarts();
        Relaying();
        Limits();
        OldLines();
        Removing();
        RandomChanges();
        await ManyThreads();
        if (!OperatingSystem.IsWindows()) Modes();
    }

    static void AllTypes()
    {
        const string odd = "It's \"odd\" 🖼 \0 ; • é\r\n";
        var owner = new FakeOwner();
        foreach (var data in new SyncData[]
        {
            new SyncComputer("Home " + odd, "Windows", "1.2", new SyncKeyBlock(1, 4999), [new SyncInstalledAgent("claude", "Claude")]), new SyncProject("app", "APP", "app", "host.test/team/app"),
            NewTask("APP-001", odd, odd), new SyncAgent(Guid.NewGuid(), null, "claude", null, "high", "auto", odd, odd, Now), new SyncSchedule(Guid.NewGuid(), Now, "daily", "claude", true),
            new SyncNeed(null, "claude", "why", odd, Now, Now), new SyncOrchestratorMessage("you", odd, Now.AddTicks(1234567)), new SyncChat("1", "codex", null, odd, Guid.NewGuid(), null, Now, Now, null),
            new SyncUsage(true, odd, Now, [new SyncPlanUsage("claude", odd, 12.5, Now)], [new SyncTokenUsage("claude", "Today", 5)], [new SyncDayUsage(DateOnly.FromDateTime(Now), 5)], [new SyncModelUsage(odd, 5)])
        }) owner.Set(data);
        Check(owner.Now.Count == SyncData.Types.Count, "each type is tried");
        var file = NewFile("types");
        using (var copy = Open(file))
        {
            Check(copy.Position(owner.Owner) == null && copy.Owners().Count == 0 && copy.Summary(owner.Owner) is (null, { Count: 0 }), "nothing there yet");
            Check(copy.Source(owner.Owner).After(owner.Position) == null && copy.Source(owner.Owner).Snapshot() == null, "and nothing to pass on");
            Snapshot(copy, owner);
            Equal(copy, owner, "a snapshot of each type");
        }
        using (var copy = Open(file))
        {
            Equal(copy, owner, "after a restart");
            var (at, counts) = copy.Summary(owner.Owner);
            Check(copy.Owners().Single() == owner.Owner && at == Now && counts.Count == SyncData.Types.Count && counts.Values.All(n => n == 1), "and its summary");
            copy.Synced(owner.Owner, Now.AddMinutes(5));
            copy.Synced(Guid.NewGuid(), Now);
            Check(copy.Summary(owner.Owner).Synced == Now.AddMinutes(5) && copy.Owners().Count == 1, "up to date later on");
        }
    }

    static void Batches()
    {
        var owner = new FakeOwner();
        var first = owner.Set(NewTask("APP-001", "One"));
        using var copy = Open(NewFile("batches"));
        Snapshot(copy, owner);
        var start = owner.Position;
        for (int i = 0; i < 10; i++) owner.Set(NewTask("APP-001", "Name " + i), first.Uid);
        owner.Drop(owner.Set(NewTask("APP-007")));
        var batch = owner.After(start);
        Check(batch.Records.Count == 2, "ten changes are one record");
        copy.Apply(owner.Owner, batch, Now);
        Equal(copy, owner, "a batch");
        var kept = Json(copy.Records(owner.Owner));
        copy.Apply(owner.Owner, batch, Now.AddHours(1));
        Check(Json(copy.Records(owner.Owner)) == kept && copy.Summary(owner.Owner).Synced == Now, "sent twice, kept once");
        copy.Apply(owner.Owner, new(owner.Position, owner.Position, []), Now);

        var before = owner.Position;
        owner.Set(NewTask("APP-002"));
        var middle = owner.Position;
        owner.Set(NewTask("APP-003"));
        Trouble(() => copy.Apply(owner.Owner, owner.After(middle), Now), "a gap");
        Trouble(() => copy.Apply(owner.Owner, new(new(before.Rev, SkreetStore.NewUid()), owner.Position, owner.After(before).Records), Now), "the same number in another history");
        Trouble(() => copy.Apply(Guid.NewGuid(), new(before, owner.Position, []), Now), "no copy to go on from");
        Check(copy.Position(owner.Owner) == before && Json(copy.Records(owner.Owner)) == kept, "and nothing of it is kept");
        Sync(copy, owner);
        Equal(copy, owner, "after a gap");

        // A position on a line that no record came with.
        var from = owner.Position;
        var end = new SyncPosition(from.Rev + 5, SkreetStore.NewUid());
        copy.Apply(owner.Owner, new(from, end, []), Now);
        var source = copy.Source(owner.Owner);
        Check(copy.Position(owner.Owner) == end && source.After(from) is { Records.Count: 0 } passed && passed.To == end && source.After(end) is { Records.Count: 0 } none && none.To == end, "a position without a record is a position");
    }

    static void Refusals()
    {
        var owner = new FakeOwner();
        owner.Set(NewTask("APP-001"));
        var file = NewFile("refusals");
        using var copy = Open(file);
        Snapshot(copy, owner);
        var from = owner.Position;
        var before = Dump(file);
        SyncRecord<SyncTask> Rec(long rev, Guid? who = null) => new(Guid.NewGuid(), who ?? owner.Owner, rev, Guid.NewGuid(), false, NewTask("APP-900", "marker"));
        SyncPosition At(long rev) => new(rev, SkreetStore.NewUid());

        Refused(SyncCode.NotOwner, () => copy.Apply(owner.Owner, new(from, At(9), [Rec(2), Rec(3, Guid.NewGuid())]), Now), "a record of someone else's");
        Refused(SyncCode.NotOwner, () => copy.Apply(Guid.Empty, new(from, At(9), [Rec(2, Guid.Empty)]), Now), "nobody's record");
        foreach (var (batch, why) in new (SyncBatch, string)[]
        {
            (new(from, At(9), [Rec(2), Rec(from.Rev)]), "at the start"), (new(from, At(9), [Rec(2), Rec(10)]), "past the end"), (new(from, At(9), [Rec(9)]), "the end's number with another change"),
            (new(from, At(9), [Rec(2), Rec(2)]), "two changes with one number"), (new(from, At(from.Rev), []), "not a step forward"), (new(from, from, [Rec(2)]), "a record that goes nowhere"),
            (new(from, At(9), null), "no list"), (new(from, At(9), [null]), "no record"), (new(from, null, []), "no end"), (new(null, At(9), []), "no start"), (new(from, new(9, "x"), []), "not a change's id")
        }) Refused(SyncCode.Malformed, () => copy.Apply(owner.Owner, batch, Now), why);
        Check(Dump(file) == before, "refused batches leave nothing");

        copy.BeginSnapshot(owner.Owner, "s1", At(5));
        before = Dump(file);
        Refused(SyncCode.NotOwner, () => copy.AddToSnapshot(owner.Owner, "s1", [Rec(2), Rec(2, Guid.NewGuid())]), "a snapshot with someone else's record");
        Refused(SyncCode.Malformed, () => copy.AddToSnapshot(owner.Owner, "s1", [Rec(2), Rec(6)]), "a snapshot with a later record");
        Refused(SyncCode.Malformed, () => copy.BeginSnapshot(owner.Owner, "s2", null), "a snapshot without a position");
        Trouble(() => copy.AddToSnapshot(owner.Owner, "s2", [Rec(2)]), "another snapshot's part");
        Trouble(() => copy.EndSnapshot(owner.Owner, "s2", 0, Now), "another snapshot's end");
        Trouble(() => copy.EndSnapshot(owner.Owner, "s1", 1, Now), "a missing part");
        Check(Dump(file) == before, "refused parts leave nothing");
        Equal(copy, owner, "after refusals");
    }

    static void Snapshots()
    {
        var owner = new FakeOwner();
        for (int i = 1; i <= 5; i++) owner.Set(NewTask("APP-00" + i));
        var old = owner.Save();
        var file = NewFile("snapshots");
        var copy = Open(file);
        Snapshot(copy, owner);
        owner.Drop(owner.Set(NewTask("APP-040")));
        Sync(copy, owner);
        var numbered = owner.Set(NewTask("APP-041"));
        Sync(copy, owner);
        owner.Drop(numbered);
        owner.Set(NewTask("LONG-NAME-12"));
        owner.Set(NewTask("no number"));
        Sync(copy, owner);
        var late = owner.Position;
        void Keys(string expected, string message)
        {
            var keys = string.Join(" ", copy.HighestKeys(owner.Owner).OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + "=" + k.Value));
            Check(keys == expected, message + ": " + keys);
        }
        Keys("APP=41 LONG-NAME=12", "the highest numbers, also of deleted tasks");

        // Broken off: the old copy and its lines stay.
        copy.BeginSnapshot(owner.Owner, "half", owner.Position);
        copy.AddToSnapshot(owner.Owner, "half", [owner.Now.Values.First()]);
        Equal(copy, owner, "while a snapshot is under way");
        copy.Dispose();
        Check(Dump(file).Contains("staged|"), "it was half there");
        copy = Open(file);
        Check(!Dump(file).Contains("stag") && copy.Source(owner.Owner).After(new(5, SyncId.ToDatabase(owner.Lines[4].ChangeId))) != null, "gone after a restart, and the lines are still there");
        Equal(copy, owner, "after a broken snapshot");
        Trouble(() => copy.EndSnapshot(owner.Owner, "half", 1, Now), "its end arrives after all");

        // skreetos.db restored from a backup: a lower position, and the numbers that were used stay known.
        owner.Restore(old);
        for (int i = 0; i < 2; i++) owner.Set(NewTask("APP-006", "Again " + i));
        Check(owner.Position.Rev < late.Rev && owner.After(late) == null, "the old position means nothing to it");
        copy.BeginSnapshot(owner.Owner, "half", owner.Position);
        copy.AddToSnapshot(owner.Owner, "half", [owner.Now.Values.First()]);
        Sync(copy, owner);
        Equal(copy, owner, "a restored owner");
        Keys("APP=41 LONG-NAME=12", "its numbers stay");
        Check(copy.Source(owner.Owner).After(late) == null && copy.Source(owner.Owner).After(owner.Position) != null, "and the old lines don't");

        // An owner with nothing at all has a complete, empty copy.
        copy.BeginSnapshot(owner.Owner, "empty", owner.Position);
        copy.EndSnapshot(owner.Owner, "empty", 0, Now);
        Check(copy.Position(owner.Owner) == owner.Position && copy.Records(owner.Owner).Count == 0 && !copy.Source(owner.Owner).Snapshot().Parts.Any(), "an empty copy is whole");
        copy.Dispose();
        Check(Fails(() => copy.Owners()) is ObjectDisposedException, "closed is closed");
    }

    // ---------------- R2 ----------------
    // Lets each step of action fail once, as a full disk would, each time from the same start. Nothing may be half there afterwards, and
    // the next try has to complete it.
    static void EachStep(string name, Action<SyncReplica> prepare, Action<SyncReplica> action, int steps)
    {
        string start = NewFile(name), whole = NewFile(name + " whole");
        using (var copy = Open(start)) prepare(copy);
        CopyFiles(start, whole);
        using (var copy = Open(whole)) action(copy);
        string before = Dump(start), after = Dump(whole);
        Check(before != after, name + ": it does something");
        int failed = 0;
        foreach (var table in Tables)
            foreach (var step in new[] { "INSERT", "UPDATE", "DELETE", "INSERT 12", "INSERT 14" })   // the last two: at one record in the middle
            {
                var parts = step.Split(' ');
                if (parts.Length == 2 && table is not ("records" or "lines" or "staged")) continue;
                var file = NewFile($"{name} {table} {step}");
                CopyFiles(start, file);
                using (var db = new SqliteDb(file))
                    db.Exec($"CREATE TRIGGER fail BEFORE {parts[0]} ON {table} {(parts.Length == 2 ? "WHEN NEW.rev = " + parts[1] : "")} BEGIN SELECT RAISE(ABORT, 'made to fail'); END");
                Exception ex;
                using (var copy = Open(file)) ex = Fails(() => action(copy));
                using (var db = new SqliteDb(file)) db.Exec("DROP TRIGGER fail");
                if (ex == null) continue;   // not one of its steps
                failed++;
                Check(ex is SyncTroubleException { Message: "SkreetOs couldn't save the copy; the disk may be full." }, $"{name}, {step} {table}: said plainly, not {ex}");
                using (Open(file)) { }
                Check(Dump(file) == before, $"{name}, {step} {table}: nothing is half there");
                using (var copy = Open(file)) action(copy);
                Check(Dump(file) == after, $"{name}, {step} {table}: and the next try completes it");
            }
        Check(failed == steps, $"{name}: {failed} steps failed");
    }

    // Ten tasks, then three changes (11 to 13) and a deletion (14).
    static (FakeOwner Owner, SyncPosition Start, List<ISyncRecord> Old) Changes()
    {
        var owner = new FakeOwner();
        var tasks = Enumerable.Range(1, 10).Select(i => owner.Set(NewTask("APP-" + i.ToString("000")))).ToList();
        var start = owner.Position;
        for (int i = 0; i < 3; i++) owner.Set(NewTask("APP-02" + i, "Changed"), tasks[i].Uid);
        owner.Drop(tasks[5]);
        return (owner, start, tasks);
    }

    static void HalfABatch()
    {
        var (owner, start, old) = Changes();
        var batch = new SyncBatch(start, new(20, SkreetStore.NewUid()), owner.After(start).Records);   // its end gets a line of its own
        // Records: any, the middle, deleting. Lines: any, two in the middle. Owners, highest_keys.
        EachStep("half batch", copy => Snapshot(copy, owner, start, old), copy => copy.Apply(owner.Owner, batch, Now), steps: 8);
    }

    static void Snapshot(SyncReplica copy, FakeOwner owner, SyncPosition at, List<ISyncRecord> records)
    {
        copy.BeginSnapshot(owner.Owner, "old", at);
        copy.AddToSnapshot(owner.Owner, "old", records);
        copy.EndSnapshot(owner.Owner, "old", records.Count, Now);
    }

    static void HalfASnapshot()
    {
        var (owner, _, _) = Changes();
        // An older copy with a higher number: numbers that were seen stay, also from a snapshot that breaks off.
        var old = new SyncRecord<SyncTask>(Guid.NewGuid(), owner.Owner, 1, Guid.NewGuid(), false, NewTask("APP-999", "Old"));
        // Adding and deleting in records, lines and staged, with four in the middle; all three of staging; owners.
        EachStep("half snapshot", copy => Snapshot(copy, owner, new(1, SkreetStore.NewUid()), [old]), copy => Snapshot(copy, owner), steps: 13);
    }

    // The files as a process that dies leaves them: unfinished pages have reached the disk, and nothing was rolled back.
    static void Killed()
    {
        string file = NewFile("killed"), after = NewFile("killed after");
        var owner = new FakeOwner();
        for (int i = 0; i < 50; i++) owner.Set(NewTask("APP-" + (100 + i), prompt: Repeat("some words ", 200)));
        using (var copy = Open(file)) Snapshot(copy, owner);
        using (var db = new SqliteDb(file))
        {
            db.Query("PRAGMA cache_size=1");
            db.Exec("BEGIN IMMEDIATE");
            db.Exec("UPDATE records SET data='half', rev=99");
            db.Exec("UPDATE owners SET rev=99");
            CopyFiles(file, after);
            db.Exec("ROLLBACK");
        }
        Check(new FileInfo(after + "-wal").Length > 50_000, "half of it was on the disk");
        owner.Set(NewTask("APP-200"));
        using var again = Open(after);
        Check(again.Position(owner.Owner)?.Rev == 50, "what never finished never happened");
        Sync(again, owner);
        Equal(again, owner, "after a crash");
    }

    // ---------------- P8 and damage ----------------
    static void Untouched(string file, Profile kind, string hub, string says, bool deletes = false)
    {
        var before = Bytes(file);
        for (int i = 0; i < 2; i++)
        {
            var ex = Fails(() => SyncReplica.Open(file, kind, hub).Dispose());
            Check(ex is SyncRefusedException { Code: SyncCode.Database } && ex.Message.Contains(says) && ex.Message.Contains(file) && ex.Message.Contains("Nothing was synced"), $"not opened because it {says}, not {ex}");
            Check(Same(before, Bytes(file)), "and not changed: " + says);
        }
        if (deletes)
        {
            SyncReplica.Delete(file, kind, hub);
            Check(!File.Exists(file) && !File.Exists(file + "-wal") && !File.Exists(file + "-shm"), "Replace hub may delete it");
        }
        else Check(Fails(() => SyncReplica.Delete(file, kind, hub)) is SyncRefusedException && Same(before, Bytes(file)), "nor deleted: " + says);
    }

    static void OtherFiles()
    {
        foreach (var kind in new[] { Profile.Personal, Profile.Work })
        {
            var f = NewFile("mark " + kind);
            SyncReplica.Open(f, kind, Hub).Dispose();
            using var db = new SqliteDb(f);
            Check(Profiles.StampOf(db) == kind, "the same marks as skreetos.db: " + kind);
        }

        // Another kind or another hub, closed properly and after a crash, when part of it is still in the -wal file.
        var owner = new FakeOwner();
        owner.Set(NewTask("APP-001"));
        string work = NewFile("work"), crashed = NewFile("work crashed"), otherHub = NewFile("other hub crashed");
        using (var copy = SyncReplica.Open(work, Profile.Work, Hub))
        {
            Snapshot(copy, owner);
            CopyFiles(work, crashed);
            CopyFiles(work, otherHub);
        }
        Check(new FileInfo(crashed + "-wal").Length > 0, "a crash leaves a -wal file");
        Untouched(work, Profile.Personal, Hub, "belongs to Work, and this SkreetOs is Personal");
        Untouched(crashed, Profile.Personal, Hub, "belongs to Work");
        Untouched(otherHub, Profile.Work, SkreetStore.NewUid(), "holds copies from another Work hub", deletes: true);
        foreach (var file in new[] { work, crashed }) using (var copy = SyncReplica.Open(file, Profile.Work, Hub)) Equal(copy, owner, "its own profile still opens it");
        Untouched(work, Profile.Work, SkreetStore.NewUid(), "holds copies from another Work hub", deletes: true);

        // The other profile's, and damaged: still not this one's to delete.
        Scribble(crashed);
        Untouched(crashed, Profile.Personal, Hub, "belongs to Work");

        // No stamp, or not a copy at all.
        var bare = NewFile("bare");
        Directory.CreateDirectory(Path.GetDirectoryName(bare));
        using (var db = new SqliteDb(bare)) db.Exec("CREATE TABLE something(x)");
        Untouched(bare, Profile.Personal, Hub, "can't tell which profile");
        using (var db = new SqliteDb(bare)) db.Exec("PRAGMA application_id=12345");
        Untouched(bare, Profile.Personal, Hub, "can't tell which profile");
        var unstamped = NewFile("unstamped");
        Open(unstamped).Dispose();
        using (var db = new SqliteDb(unstamped)) db.Exec("DELETE FROM stamp");
        Untouched(unstamped, Profile.Personal, Hub, "can't tell which profile");
        var tasks = NewFile("tasks");
        new SkreetStore(tasks).Dispose();
        Untouched(tasks, Profile.Personal, Hub, "can't tell which profile");

        var never = NewFile("never there");
        SyncReplica.Delete(never, Profile.Personal, Hub);
        Check(!Directory.Exists(Path.GetDirectoryName(never)), "deleting nothing makes nothing");
    }

    // Everything after the file's header, so the mark is still there.
    static void Scribble(string file)
    {
        using var f = new FileStream(file, FileMode.Open, FileAccess.ReadWrite);
        f.Position = 100;
        f.Write(Enumerable.Repeat((byte)0xA5, (int)f.Length - 100).ToArray());
    }

    static void Damaged()
    {
        var owner = new FakeOwner();
        for (int i = 0; i < 40; i++) owner.Set(NewTask("APP-" + (100 + i), prompt: Repeat("some words ", 100)));
        void MadeAgain(string name, Action<string> damage)
        {
            var file = NewFile("damaged " + name);
            using (var copy = Open(file)) Snapshot(copy, owner);
            damage(file);
            using (var copy = Open(file))
            {
                Check(copy.Position(owner.Owner) == null && copy.Owners().Count == 0, name + ": made again");
                Sync(copy, owner);
                Equal(copy, owner, name);
            }
            damage(file);
            SyncReplica.Delete(file, Profile.Personal, Hub);
            Check(!File.Exists(file), name + ": or deleted");
        }
        MadeAgain("text", f => File.WriteAllText(f, Repeat("not a database ", 100)));
        MadeAgain("short", f => File.WriteAllText(f, "x"));
        MadeAgain("empty", f => File.WriteAllBytes(f, []));
        MadeAgain("scribbled", Scribble);
        MadeAgain("cut off", f => { using var s = new FileStream(f, FileMode.Open); s.SetLength(s.Length / 2); });
        MadeAgain("later pages", f => { using var s = new FileStream(f, FileMode.Open); s.Position = s.Length / 2; s.Write(new byte[s.Length / 2]); });
        MadeAgain("newer version", f => { using var db = new SqliteDb(f); db.Exec("PRAGMA user_version=4"); });

        // From the version before chat text (1) and the one before tasks that wait on others (2): the records and messages stay to look at, and the
        // owner is asked for everything again, once.
        foreach (var version in new[] { 1, 2 })
        {
            var before = NewFile("version " + version);
            var chat = ((ISyncRecord)owner.Set(new SyncChat("1", "codex", null, "Talk", null, null, Now, Now, null))).Uid;
            void Say(SyncReplica copy) => copy.SaveText(owner.Owner, chat, Guid.NewGuid(), 0, [new SyncMessage("user", null, "Hello", Now, null)], start: true, more: false, Now);
            bool Said(SyncReplica copy) => copy.Text(owner.Owner, chat, 10) is { First: 0, Messages: [{ Text: "Hello" }] };
            using (var copy = Open(before)) { Snapshot(copy, owner); if (version == 2) Say(copy); }
            using (var db = new SqliteDb(before)) foreach (var sql in version == 1 ? new[] { "DROP TABLE texts", "DROP TABLE messages", "PRAGMA user_version=1" } : new[] { "PRAGMA user_version=2" }) db.Exec(sql);
            using (var copy = Open(before))
            {
                Check(Json(copy.Records(owner.Owner)) == Json(owner.Now.Values), $"the records of version {version} stay");
                if (version == 1) Say(copy);
                Check(Said(copy), "and its messages");
                Check(owner.After(copy.Position(owner.Owner)) == null && copy.Source(owner.Owner).After(owner.Position) == null, "but its owner sends everything again, and so does whoever passes it on");
                Sync(copy, owner);
                Equal(copy, owner, $"version {version} after that");
                Check(Said(copy), "with its messages");
            }
            using (var copy = Open(before)) Check(copy.Position(owner.Owner) == owner.Position, "once, not at each start");
        }

        // Noticed while it's in use: the next session gets a new copy, without a restart.
        var used = NewFile("damaged in use");
        using var open = Open(used);
        Snapshot(open, owner);
        using (var db = new SqliteDb(used)) db.Exec("UPDATE records SET data='{' WHERE uid = (SELECT MIN(uid) FROM records)");
        Trouble(() => open.Records(owner.Owner), "damage while it's in use");
        Check(open.Position(owner.Owner) == null, "it starts again by itself");
        Sync(open, owner);
        Equal(open, owner, "after damage in use");
    }

    static void Busy()
    {
        var owner = new FakeOwner();
        owner.Set(NewTask("APP-001"));
        var file = NewFile("busy");
        using var copy = Open(file);
        Snapshot(copy, owner);
        var before = Dump(file);
        owner.Set(NewTask("APP-002"));
        using (var other = new SqliteDb(file))
        {
            other.Exec("BEGIN IMMEDIATE");
            Trouble(() => Sync(copy, owner), "a busy file");
            other.Exec("ROLLBACK");
        }
        Check(Dump(file) == before, "busy isn't damaged");
        Sync(copy, owner);
        Equal(copy, owner, "after it was busy");
    }

    // ---------------- R4 ----------------
    static void NothingStarts()
    {
        using var store = new SkreetStore(Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "beside")).FullName, "skreetos.db"));
        var project = store.ProjectFor(Path.Combine(dir, "alpha"));
        var mine = store.CreateTask(project, "Mine");
        Check(SyncReplica.FileFor(store) == Path.Combine(dir, "beside", "sync", "replica.db"), "where copies are");
        using var copy = Open(SyncReplica.FileFor(store));
        var owner = new FakeOwner();
        for (int i = 1; i <= 20; i++)
        {
            var task = owner.Set(NewTask($"ALP-{i:000}", "Theirs", status: i % 2 == 0 ? "Resolved" : "Running", worktree: true));
            owner.Set(new SyncSchedule(task.Uid, Now.AddYears(-1), i % 3 == 0 ? "daily" : "none", "claude", true));
        }
        Sync(copy, owner);
        Equal(copy, owner, "beside the tasks");
        var later = DateTime.UtcNow.AddYears(1);
        Check(store.ClaimDue(later).Count == 0 && store.NextFire() == null, "no schedule of another computer starts");
        Check(store.TaskNamedIn("Continue ALP-003") == null && store.TaskNamedIn("Continue ALP-001")?.Id == mine.Id, "no prompt goes to another computer's task");
        Check(store.TasksWithWorktrees().Count == 0 && new WorktreeJanitor().Due(store.TasksWithWorktrees(), later).Count == 0, "no worktree of another computer is cleaned up");
        Check(store.CreateTask(project, "Next").Key == "ALP-002" && store.Counts() == (2, 0) && store.ListTasks(false).Count == 2 && store.ListTasks(true).Count == 0, "new tasks and lists are as before");
        Equal(copy, owner, "and the copy is as it was");
    }

    // ---------------- R7 ----------------
    static void Relaying()
    {
        var owner = new FakeOwner();
        for (int i = 0; i < 450; i++) owner.Set(NewTask("APP-" + (100 + i)));
        using var hub = Open(NewFile("relay hub"));
        using var pc = Open(NewFile("relay pc"));
        Sync(hub, owner);
        var source = hub.Source(owner.Owner);
        Check(source.Owner == owner.Owner && source.After(null) == null, "whose it is");

        // Changes come in while the parts are read: changed, new and deleted, before and after what was read already.
        var s = source.Snapshot();
        pc.BeginSnapshot(owner.Owner, "s", s.At);
        long count = 0;
        int parts = 0;
        foreach (var part in s.Parts)
        {
            pc.AddToSnapshot(owner.Owner, "s", part);
            count += part.Count;
            parts++;
            int n = 0;
            foreach (var r in owner.Now.Values.OrderBy(r => r.Uid).Where((_, i) => i % 9 == 0).ToList())
                if (n++ % 2 == 0) owner.Drop(r); else owner.Set(NewTask("APP-900", "Changed"), r.Uid);
            owner.Set(NewTask("APP-901", "New"));
            Sync(hub, owner);
        }
        pc.EndSnapshot(owner.Owner, "s", count, Now);
        Check(parts > 1 && pc.Position(owner.Owner) == s.At, "the position from before the first part");
        Sync(pc, source);
        Equal(pc, owner, "passed on while it changed");

        for (int i = 0; i < 30; i++) owner.Set(NewTask("APP-950", "Later " + i));
        Sync(hub, owner);
        Sync(pc, source);
        Equal(pc, owner, "passed on by changes");

        // The first copy is replaced while the second reads it.
        var saved = owner.Save();
        owner.Set(NewTask("APP-960", "Lost by the backup"));
        Sync(hub, owner);
        using var second = Open(NewFile("relay second"));
        Sync(second, source);
        var before = Json(second.Records(owner.Owner));
        var old = source.Snapshot();
        second.BeginSnapshot(owner.Owner, "s", old.At);
        using (var reading = old.Parts.GetEnumerator())
        {
            Check(reading.MoveNext(), "a first part");
            second.AddToSnapshot(owner.Owner, "s", reading.Current);
            owner.Restore(saved);
            owner.Set(NewTask("APP-961", "After the backup"));
            Snapshot(hub, owner);
            Trouble(() => reading.MoveNext(), "a copy that was replaced");
        }
        Check(Json(second.Records(owner.Owner)) == before, "two copies aren't mixed");
        Sync(second, source);
        Sync(pc, source);
        Equal(second, owner, "the reader starts over");
        Equal(pc, owner, "and so does one that was up to date");

        var last = source.Snapshot();
        hub.Remove(owner.Owner);
        Trouble(() => last.Parts.Count(), "a copy that was removed");
        Check(source.After(owner.Position) == null && source.Snapshot() == null, "nothing to pass on any more");
    }

    static void Limits()
    {
        var owner = new FakeOwner();
        owner.Set(NewTask("APP-001"));
        using var hub = Open(NewFile("limits"));
        Sync(hub, owner);
        var start = owner.Position;
        for (int i = 0; i < 40; i++) owner.Set(NewTask("APP-" + (100 + i), prompt: Repeat("word ", 3000 + i)));
        owner.Set(NewTask("APP-300", prompt: Repeat("word ", 80_000)));   // larger than a whole message by itself
        owner.Set(NewTask("APP-301"));
        Sync(hub, owner);
        var source = hub.Source(owner.Owner);
        var sizes = new List<(int Count, int Bytes)>();
        for (var p = start; source.After(p) is { } b && b.From != b.To; p = b.To)
        {
            Check(b.To == new SyncPosition(b.Records[^1].Rev, SyncId.ToDatabase(b.Records[^1].ChangeId)), "a batch ends at its last record");
            sizes.Add((b.Records.Count, b.Records.Sum(SyncWire.Size)));
        }
        sizes.AddRange(source.Snapshot().Parts.Select(part => (part.Count, part.Sum(SyncWire.Size))));
        Check(sizes.All(s => s.Count == 1 || s.Bytes <= SyncWire.MaxBytes) && sizes.Count(s => s.Bytes > SyncWire.MaxBytes) == 2 && sizes.Sum(s => s.Count) == 42 + 43, "no message is too large: " + string.Join(" ", sizes));
    }

    static void OldLines()
    {
        var owner = new FakeOwner();
        using var hub = Open(NewFile("old lines"));
        owner.Set(NewTask("APP-001"));
        Snapshot(hub, owner);
        var at = new List<SyncPosition> { owner.Position };
        foreach (int day in new[] { 1, 2, 10, 20, 35 })
        {
            owner.Set(NewTask("APP-002"));
            hub.Apply(owner.Owner, owner.After(at[^1]), Now.AddDays(day));
            at.Add(owner.Position);
        }
        var source = hub.Source(owner.Owner);
        // On day 35 those of day 0 to 2 are too old. The newest of them stays, so whoever was there can go on.
        var left = string.Join(" ", at.Select(p => source.After(p)?.Records.Count.ToString() ?? "-"));
        Check(left == "- - 3 2 1 0", "only the oldest go: " + left);
        hub.Synced(owner.Owner, Now.AddDays(100));
        Check(source.After(at[^2]) == null && source.After(at[^1]) is { Records.Count: 0 }, "the position itself is never too old");
        Equal(hub, owner, "records don't go with their lines");
    }

    static void Removing()
    {
        const string gone = "markergone", stays = "markerstays";
        var file = NewFile("removing");
        FakeOwner lost = new(), kept = new(), third = new();
        using var copy = Open(file);
        // Mixed together, changed often, in rows of very different lengths, so pages split and rows move.
        var random = new Random(7);
        foreach (var o in new[] { lost, kept, third }) { o.Set(NewTask("APP-001")); Snapshot(copy, o); }
        for (int round = 0; round < 12; round++)
            foreach (var (o, word) in new[] { (lost, gone), (kept, stays), (third, gone) })
            {
                for (int i = 0; i < 25; i++)
                    o.Set(NewTask($"{(o == kept ? "KEEP" : "GONE")}-{i:000}", word, Repeat(word + " ", random.Next(1, 400))), i % 2 == 0 ? o.Now.Values.ElementAt(random.Next(o.Now.Count)).Uid : null);
                o.Drop(o.Now.Values.ElementAt(random.Next(o.Now.Count)));
                Sync(copy, o);
            }
        void Half()
        {
            copy.BeginSnapshot(lost.Owner, "half", lost.Position);
            copy.AddToSnapshot(lost.Owner, "half", lost.Now.Values.Take(20).ToList());
        }
        bool Has(string word) => Bytes(file).Values.Any(b => b.AsSpan().IndexOf(Encoding.UTF8.GetBytes(word)) >= 0);
        Half();
        Check(Has(gone) && Has(stays), "the words are in the file");

        copy.Remove(lost.Owner);
        Check(copy.Position(lost.Owner) == null && copy.HighestKeys(lost.Owner).Count == 0 && copy.Records(lost.Owner).Count == 0 && copy.Owners().Count == 2 && !Has(SyncId.ToDatabase(lost.Owner)), "removed with everything of it");
        Trouble(() => copy.AddToSnapshot(lost.Owner, "half", []), "also what was half there");
        Equal(copy, third, "the others stay");
        // third has the same word, so only now can it be gone. An owner that only ever sent half a snapshot goes too.
        Half();
        copy.KeepOnly([kept.Owner, Guid.NewGuid()]);
        Check(copy.Owners().Single() == kept.Owner && !Dump(file).Contains("stag"), "only who may stay");
        foreach (var word in new[] { gone, "GONE-", SyncId.ToDatabase(lost.Owner), SyncId.ToDatabase(third.Owner) }) Check(!Has(word), "nothing of it is left in the files: " + word);
        Check(Has(stays), "and the rest is");
        Equal(copy, kept, "who stayed");
        copy.KeepOnly([]);
        Check(copy.Owners().Count == 0 && !Has(stays), "nobody may stay");
    }

    // ---------------- R1 for the copy ----------------
    static void RandomChanges()
    {
        const int seed = 20260504;
        var random = new Random(seed);
        string hubFile = NewFile("random hub"), pcFile = NewFile("random pc");
        SyncReplica hub = Open(hubFile), pc = Open(pcFile);
        var owners = new[] { new FakeOwner(), new FakeOwner() };
        var saved = owners.ToDictionary(o => o, o => { o.Set(NewTask("APP-001")); return o.Save(); });
        var highest = owners.ToDictionary(o => o, o => 1L);
        int changes = 0, repeats = 0, restarts = 0, restores = 0, broken = 0;

        // Only what reached the hub counts: a number that was replaced before it was sent was never seen there.
        void See(FakeOwner o, IEnumerable<ISyncRecord> records)
        {
            foreach (var r in records) if (r.Body is SyncTask t) highest[o] = Math.Max(highest[o], long.Parse(t.Key[4..]));
        }

        // A session that ends after a few steps. o: the owner itself is sending, not the hub.
        void Session(SyncReplica to, ISyncSource from, FakeOwner o)
        {
            for (int step = random.Next(1, 6); step > 0; step--)
            {
                if (from.After(to.Position(from.Owner)) is { } b)
                {
                    if (b.From == b.To) return;
                    to.Apply(from.Owner, b, Now);
                    if (o != null) See(o, b.Records);
                    if (random.Next(3) == 0) { repeats++; to.Apply(from.Owner, b, Now); }
                    continue;
                }
                if (from.Snapshot() is not { } s) return;
                to.BeginSnapshot(from.Owner, "s", s.At);
                long count = 0;
                foreach (var part in s.Parts)
                {
                    to.AddToSnapshot(from.Owner, "s", part);
                    count += part.Count;
                    if (o != null) See(o, part);
                    if (random.Next(4) == 0) { broken++; return; }
                }
                to.EndSnapshot(from.Owner, "s", count, Now);
            }
        }

        while (changes < 4000)
        {
            var o = owners[random.Next(owners.Length)];
            for (int n = random.Next(1, 60); n > 0; n--, changes++)
            {
                var any = o.Now.Count == 0 ? null : o.Now.Values.ElementAt(random.Next(o.Now.Count));
                var key = $"APP-{random.Next(1, 100_000):000}";
                if (any != null && random.Next(4) == 0) o.Drop(any);
                else if (any is { Type: "task" } && random.Next(2) == 0) o.Set(NewTask(key, "Changed " + changes), any.Uid);
                else if (random.Next(3) == 0) o.Set(new SyncOrchestratorMessage("you", "Message " + changes, Now.AddSeconds(changes)));
                else o.Set(NewTask(key, "New " + changes));
            }
            Session(hub, o, o);
            Session(pc, hub.Source(o.Owner), null);
            if (random.Next(10) == 0) { restarts++; hub.Dispose(); hub = Open(hubFile); }
            if (random.Next(10) == 0) { restarts++; pc.Dispose(); pc = Open(pcFile); }
            if (random.Next(15) == 0) saved[o] = o.Save();
            if (random.Next(25) == 0) { restores++; o.Restore(saved[o]); o.Set(NewTask("APP-002", "After the backup")); }
        }
        foreach (var o in owners)
        {
            Sync(hub, o);
            See(o, o.Now.Values);
            Sync(pc, hub.Source(o.Owner));
            Equal(hub, o, $"random changes (seed {seed}), the hub");
            Equal(pc, o, $"random changes (seed {seed}), passed on");
            Check(hub.HighestKeys(o.Owner)["APP"] >= highest[o], "the highest number that was ever there");
        }
        Check(repeats > 20 && restarts > 5 && restores > 1 && broken > 0, $"everything was tried: {repeats} repeats, {restarts} restarts, {restores} restores, {broken} broken off");
        hub.Dispose();
        pc.Dispose();
    }

    static async Task ManyThreads()
    {
        using var copy = Open(NewFile("threads"));
        var owners = Enumerable.Range(0, 3).Select(_ => new FakeOwner()).ToList();
        await Task.WhenAll(owners.Select(o => Task.Run(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                for (int n = 0; n < 5; n++) o.Set(NewTask("APP-" + (100 + i)));
                if (i % 10 == 9) Snapshot(copy, o);
                Sync(copy, o);
                foreach (var other in copy.Owners()) { copy.Summary(other); copy.Source(other).After(copy.Position(other)); }
            }
        })));
        foreach (var o in owners) Equal(copy, o, "from several threads");
    }

    static void Modes()
    {
        const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (OperatingSystem.IsWindows()) return;
        var file = NewFile("modes");
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(file)).FullName;
        File.SetUnixFileMode(folder, mine | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        for (int i = 0; i < 2; i++)
        {
            using (var copy = Open(file))
            {
                copy.BeginSnapshot(Guid.NewGuid(), "s", new(1, SkreetStore.NewUid()));
                Check(File.GetUnixFileMode(folder) == (mine | UnixFileMode.UserExecute), "only its owner opens the folder");
                foreach (var f in Directory.EnumerateFiles(folder)) Check(File.GetUnixFileMode(f) == mine, "or reads " + Path.GetFileName(f));
            }
            File.SetUnixFileMode(file, mine | UnixFileMode.OtherRead);
        }
    }
}
