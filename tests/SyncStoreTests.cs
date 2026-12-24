using SkreetOs;

// The database groundwork for sync (Store.Sync.cs, Store.Chats.cs; docs/SYNC.md 12: R9, R11 up to "Replace hub", W1's database part,
// W2). Made-up data in the scratch folder only. Also compiled into the Linux checks (linux/tests).
static class SyncStoreTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync store: " + message);
    }

    static Exception Fails(Action action)
    {
        try { action(); } catch (Exception ex) { return ex; }
        return null;
    }

    public static void Run(string temp)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, "sync store")).FullName;
        Unpaired(dir);
        MigrateVersion4(dir);
        NoBackupNoMigration(dir);
        FailedMigration(dir);
        OlderVersions(dir);
        WriterDuringBackup(dir);
        TwoAtOnce(dir);
        KilledHalfway(dir);
        BackupsStayApart(dir);
        InsertedAndDeleted(dir);
        PreviousBuildWhilePaired(dir);
        OnlySyncedColumns(dir);
        Positions(dir);
        TaskKeys(dir);
        if (Git.Available) RemoteBranches(dir); else Console.WriteLine("  (branch names against remotes skipped: git isn't installed)");
        Chats(dir);
        Titles();
        MatchesRecords(dir);
    }

    // The two halves of the groundwork together: what the change list names is what the record types carry (docs/SYNC.md 4.1).
    static void MatchesRecords(string dir)
    {
        var tables = SkreetStore.Synced.ToDictionary(t => t.Type, t => t.Columns);
        Check(tables.Keys.Append("computer").Append("usage").ToHashSet().SetEquals(SyncData.Types.Values), "the database and the records have the same types");   // a computer and its usage have no table
        // Where a field has another name than its column.
        var names = new Dictionary<string, string>
        {
            ["task.project_uid"] = "project_id", ["task.has_worktree"] = "worktree", ["task.created"] = "created_at", ["task.updated"] = "updated_at", ["task.closed"] = "closed_at",
            ["agent.task_uid"] = "task_id", ["agent.permission_mode"] = "permission", ["agent.updated"] = "updated_at", ["schedule.task_uid"] = "task_id", ["schedule.next_time"] = "fire_at",
            ["need.task_uid"] = "task_id", ["orchestratorMessage.time"] = "at", ["chat.task_uid"] = "task_id", ["chat.project_uid"] = "project_id", ["chat.created"] = "created_at", ["chat.last_active"] = "active_at", ["chat.closed"] = "closed_at"
        };
        foreach (var (record, type) in SyncData.Types.Where(t => t.Value is not ("computer" or "usage")))
        {
            var fields = record.GetProperties().Where(p => p.Name != "EqualityContract").Select(p => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name))
                .Where(f => type + "." + f != "task.waits_on")   // has a table of its own, with its own triggers (DependencyTests)
                .Select(f => names.GetValueOrDefault(type + "." + f, f));
            Check(fields.ToHashSet().SetEquals(tables[type]), $"a change to any field of a {type}, and to nothing else, is a change: {string.Join(",", fields.Order())} / {string.Join(",", tables[type].Order())}");
        }

        // A version 4 database, migrated, one row of each type: every change line becomes a record, and its id leads back to the row.
        var file = NewFile(dir, "records");
        using (var old = Previous.Open(file)) Previous.Work(old, Previous.Task(old, Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First").Id);
        using var store = new SkreetStore(file);
        store.StartTracking();
        var project = store.ProjectFor(FolderOf(dir, "beta"));
        var (task, _) = store.CreateTask(project, "Use password=Fake7secret");
        store.SetPrompt(task, "Look at C:\\marker\\x.png");
        store.AddAgent(task, "claude", null, null, "auto", dir);
        store.AddSchedule(task, DateTime.UtcNow.AddDays(1), "daily", "claude", null, null, "auto");
        store.AddNeedsYou(task, "BET-001", null, null, "Which one?");
        store.AddOrchestratorMessage("you", "Hello");
        store.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude") { TaskId = task });
        var changes = store.ChangesAfter(0);
        Check(changes.Select(c => c.Type).ToHashSet().SetEquals(tables.Keys), "one change of each type: " + Lines(changes));
        Check(changes.All(c => SyncId.ToDatabase(SyncId.FromDatabase(c.Uid)) == c.Uid && SyncId.ToDatabase(SyncId.FromDatabase(c.ChangeId)) == c.ChangeId), "ids go both ways");

        var change = changes.Single(c => c.Type == "task");
        var projectUid = SyncId.FromDatabase((string)store.Db.Scalar("SELECT uid FROM projects WHERE id=?", project));
        var web = System.Text.Json.JsonSerializerOptions.Web;
        var json = System.Text.Json.JsonSerializer.Serialize(new SyncRecord<SyncTask>(SyncId.FromDatabase(change.Uid), Guid.NewGuid(), change.Rev, SyncId.FromDatabase(change.ChangeId), change.Deleted, SyncTask.From(projectUid, store.GetTask(task))), web);
        var back = System.Text.Json.JsonSerializer.Deserialize<SyncRecord<SyncTask>>(json, web);
        Check(store.Db.Scalar("SELECT id FROM tasks WHERE uid=?", SyncId.ToDatabase(back.Uid)) is long row && row == task, "a record's id finds its row after the trip");
        Check(back.Type == change.Type && back.Data.Key == "BET-001" && back.Data.ProjectUid == projectUid && !json.Contains("Fake7") && !json.Contains("marker"), "with its fields, and nothing private: " + json);
        foreach (var bad in new[] { null, "", Guid.NewGuid().ToString(), new string('A', 32) }) Check(Fails(() => SyncId.FromDatabase(bad)) is FormatException, "not an id: " + bad);
    }

    static string NewFile(string dir, string name) => Path.Combine(Directory.CreateDirectory(Path.Combine(dir, name)).FullName, "skreetos.db");
    static string FolderOf(string dir, string name) => Path.Combine(dir, name);
    static long Count(SkreetStore s, string table) => (long)s.Db.Scalar("SELECT COUNT(*) FROM " + table);
    static List<string> Backups(string file) => Path.Combine(Path.GetDirectoryName(file), "backups") is var dir && Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.db").ToList() : new();
    static string Lines(IEnumerable<SyncChange> changes) => string.Join(" ", changes.Select(c => c.Type + (c.Deleted ? "-" : "+")));

    // ---------------- the previous build ----------------
    // The statements it writes with, as they were at schema version 4 (commit a2f6cb8). Kept here as text on purpose: they must
    // not follow changes in Store.cs.
    internal static class Previous
    {
        const int Version = 4;

        public static SqliteDb Open(string file, int Version = Version)
        {
            var db = new SqliteDb(file);
            db.Query("PRAGMA journal_mode=WAL");
            db.Exec("PRAGMA foreign_keys=ON");
            for (var v = Convert.ToInt32(db.Scalar("PRAGMA user_version")); v < Version; v++)   // on a newer database: nothing to do
            {
                var script = OperatingSystem.IsWindows() ? SkreetStore.Migrations[v] : SkreetStore.Migrations[v].Replace("UNIQUE COLLATE NOCASE", "UNIQUE");
                foreach (var stmt in script.Split(';')) if (stmt.Trim() != "") db.Exec(stmt);
                db.Exec("PRAGMA user_version=" + (v + 1));
            }
            if (Convert.ToInt64(db.Scalar("PRAGMA application_id")) == 0) db.Exec("PRAGMA application_id=1399541809");   // Personal
            return db;
        }

        public static long Project(SqliteDb db, string folder, string prefix) =>
            db.Insert("INSERT INTO projects(folder, name, prefix, created_at) VALUES(?,?,?,?)", folder, Path.GetFileName(folder), prefix, DateTime.UtcNow);

        public static (long Id, string Key) Task(SqliteDb db, long project, string title) => db.InTransaction(() =>
        {
            var row = db.Query("SELECT prefix, next_number FROM projects WHERE id=?", project);
            var number = (long)row[0]["next_number"];
            var key = $"{row[0]["prefix"]}-{number:000}";
            var id = db.Insert("INSERT INTO tasks(project_id, key, title, summary, status, priority, order_key, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                               project, key, title, null, "Backlog", "medium", "V", DateTime.UtcNow, DateTime.UtcNow);
            db.Exec("UPDATE projects SET next_number=? WHERE id=?", number + 1, project);
            return (id, key);
        });

        // Everything else it writes and reads.
        public static void Work(SqliteDb db, long task)
        {
            var now = DateTime.UtcNow;
            db.Exec("UPDATE tasks SET prompt=?, updated_at=? WHERE id=?", "Do it", now, task);
            db.Exec("UPDATE tasks SET title=?, summary=COALESCE(?, summary), updated_at=? WHERE id=?", "Renamed", "A summary", now, task);
            db.Exec("UPDATE tasks SET worktree=?, branch=?, base_branch=?, base_commit=?, updated_at=? WHERE id=?", "x", "skreetos/X-1", "main", "0", now, task);
            db.Exec("UPDATE tasks SET status=?, updated_at=?, closed_at=? WHERE id=?", "InProgress", now, null, task);
            var agent = db.Insert("INSERT INTO agents(task_id, provider, model, effort, permission, folder, title, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                                  task, "claude", null, null, "auto", "x", "T", now, now);
            db.Exec("UPDATE agents SET provider_session_id=COALESCE(?, provider_session_id), activity=COALESCE(?, activity), model=COALESCE(?, model), updated_at=? WHERE id=?",
                    "s-1", "Reading", null, now, agent);
            var run = db.Insert("INSERT INTO runs(pane, provider, session_id, state, started_at) VALUES(?,?,?,?,?)", 1, "claude", null, "Starting", now);
            db.Exec("INSERT INTO events(at, kind, run_id, data) VALUES(?,?,?,?)", now, "test", run, null);
            db.Insert("INSERT INTO schedules(task_id, fire_at, repeat, provider, model, effort, permission, created_at) VALUES(?,?,?,?,?,?,?,?)",
                      task, now.AddDays(1), "daily", "claude", null, null, "auto", now);
            db.Insert("INSERT INTO orchestrator_messages(role, text, at) VALUES(?,?,?)", "you", "Hello", now);
            var need = db.Insert("INSERT INTO needs_you(task_id, task_key, agent, reason, text, created) VALUES(?,?,?,?,?,?)", task, "X-1", "a", "decision", "Which one?", now);
            db.Exec("UPDATE needs_you SET resolved=? WHERE id=? AND resolved IS NULL", now, need);
            Check(db.Query("SELECT t.*, p.name AS project_name, p.folder AS project_folder FROM tasks t JOIN projects p ON p.id = t.project_id WHERE t.id = ?", task).Count == 1
                  && db.Query("SELECT * FROM agents WHERE task_id IN (" + task + ") ORDER BY id").Count == 1, "the previous build reads its task");
        }
    }

    // Every row of the version 4 tables, in the version 4 columns.
    static Dictionary<string, List<string>> Rows(SqliteDb db, Dictionary<string, List<string>> columns) => columns.ToDictionary(t => t.Key,
        t => db.Query($"SELECT {string.Join(",", t.Value)} FROM {t.Key} ORDER BY id").Select(r => string.Join("|", r.Values.Select(v => v?.ToString() ?? "null"))).ToList());

    static Dictionary<string, List<string>> Columns(SqliteDb db) =>
        db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").Select(r => (string)r["name"])
          .ToDictionary(t => t, t => db.Query($"PRAGMA table_info({t})").Select(c => (string)c["name"]).ToList());

    static void Same(Dictionary<string, List<string>> a, Dictionary<string, List<string>> b, string message)
    {
        foreach (var (table, rows) in a) Check(b[table].SequenceEqual(rows), $"{message} ({table})");
    }

    // ---------------- W1: nothing changes without a pairing ----------------
    static void Unpaired(string dir)
    {
        var file = NewFile(dir, "unpaired");
        using var store = new SkreetStore(file);
        Check(store.Version == SkreetStore.Migrations.Length && store.HeldBack == null && store.SyncReady, "a new database is up to date");
        Check(Backups(file).Count == 0, "a new database needs no backup");
        var (task, _) = store.CreateTask(store.ProjectFor(FolderOf(dir, "alpha")), "One");
        store.SetPrompt(task, "Do it");
        store.AddAgent(task, "claude", null, null, "auto", dir);
        store.AddOrchestratorMessage("you", "Hello");
        store.ClearOrchestrator();
        store.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude") { TaskId = task }, used: true);
        Check(!store.Tracking && Count(store, "sync_changes") == 0 && store.Position() == null, "no change lines without a pairing");
        Check(store.Db.Query("SELECT 1 FROM sqlite_master WHERE type='trigger'").Count == 0, "and no trigger that could make a write fail");
    }

    // ---------------- W2: version 4, and back to the previous build ----------------
    static void MigrateVersion4(string dir)
    {
        var file = NewFile(dir, "version 4");
        Dictionary<string, List<string>> columns, before;
        using (var old = Previous.Open(file))
        {
            var (id, _) = Previous.Task(old, Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First; with 'odd' text\nand Übung 🎉");
            Previous.Work(old, id);
            Previous.Task(old, 1, "Second");
            columns = Columns(old);
            before = Rows(old, columns);
        }
        Check(before.Count == 8 && before.Values.All(r => r.Count > 0), "every version 4 table has a row to lose: " + string.Join(", ", before.Select(t => t.Key + " " + t.Value.Count)));

        using (var store = new SkreetStore(file))
        {
            Check(store.Version == SkreetStore.Migrations.Length && store.HeldBack == null, "migrated: " + store.HeldBack);
            Same(before, Rows(store.Db, columns), "all rows are intact");
            Check(Count(store, "sync_changes") == 0 && !store.Tracking, "the migration itself turns nothing on");
            Check(store.ListTasks(false).Count == 2 && store.OrchestratorMessages().Count == 1, "and this build reads them");
        }
        var backup = Backups(file).Single();
        Check(WinSqlite.Query(backup, "PRAGMA user_version")[0].Values.Single() == "4", "the backup is the database from before");
        using (var copy = new SqliteDb(backup)) Same(before, Rows(copy, columns), "with every row");

        using (new SkreetStore(file)) { }
        Check(Backups(file).Count == 1, "the next start makes no second backup");

        // The previous build opens it, works in it, and this one carries on from there.
        using (var old = Previous.Open(file))
        {
            Same(before, Rows(old, columns), "the previous build sees every row");
            var (id, key) = Previous.Task(old, 1, "Made by the previous build");
            Check(key == "ALP-003", "and goes on counting: " + key);
            Previous.Work(old, id);
        }
        using (var store = new SkreetStore(file))
        {
            Check(store.ListTasks(false).Count == 3 && store.CreateTask(1, "Back again").Key == "ALP-004", "and this build goes on after it");
            Check(Backups(file).Count == 1 && store.Version == SkreetStore.Migrations.Length, "without migrating again");
        }
    }

    // No checked backup: the database stays at version 4 and works, and a later start does it.
    static void NoBackupNoMigration(string dir)
    {
        var file = NewFile(dir, "no backup");
        using (var old = Previous.Open(file)) Previous.Task(old, Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First");
        var blocked = Path.Combine(Path.GetDirectoryName(file), "backups");
        File.WriteAllText(blocked, "not a folder");
        using (var store = new SkreetStore(file))
        {
            Check(store.Version == 4 && store.HeldBack != null && !store.SyncReady, "no backup, no migration");
            Check(store.CreateTask(1, "Second").Key == "ALP-002" && store.ListTasks(false).Count == 2, "tasks work as before");
            store.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude"));
            store.CloseChat("x");
            store.CloseChatsExcept(Array.Empty<string>());
            Check(store.ChatUidFor("claude", "s") == null, "chats are left alone");
            Check(Fails(store.StartTracking) != null, "and tracking can't start");
            Check(store.Db.Query("SELECT 1 FROM events WHERE kind='migration.held'").Count == 1, "the reason is in the event log");
        }
        File.Delete(blocked);
        using (var store = new SkreetStore(file)) Check(store.SyncReady && store.HeldBack == null && store.ListTasks(false).Count == 2, "the next start migrates");
        Check(Backups(file).Count == 1, "after its backup");
    }

    static void FailedMigration(string dir)
    {
        var file = NewFile(dir, "failed");
        using (var old = Previous.Open(file))
        {
            Previous.Task(old, Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First");
            old.Exec("CREATE TABLE sync_changes(x)");   // in the way of the migration's last steps
        }
        Check(Fails(() => new SkreetStore(file)) != null, "a migration that fails says so");
        Check(Backups(file).Count == 0, "failing at every start doesn't pile up backups");
        using var db = Previous.Open(file);
        Check(Convert.ToInt32(db.Scalar("PRAGMA user_version")) == 4 && db.Query("PRAGMA table_info(tasks)").All(c => (string)c["name"] != "uid")
              && Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM tasks")) == 1, "and leaves nothing half done");
    }

    static int VersionOf(string file) => int.Parse(WinSqlite.Query(file, "PRAGMA user_version")[0].Values.Single());

    // Versions 1 to 3 go through version 4 on the way. A failure or a missing backup must leave those as they were too.
    static void OlderVersions(string dir)
    {
        for (int version = 1; version < 4; version++)
        {
            string Old(string name)
            {
                var made = NewFile(dir, name + " " + version);
                using var old = Previous.Open(made, version);
                Previous.Task(old, Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First");
                return made;
            }
            var file = Old("older");
            using (var store = new SkreetStore(file)) Check(store.SyncReady && store.ListTasks(false).Single().Title == "First", $"version {version} migrates");
            Check(VersionOf(Backups(file).Single()) == version, $"its backup is version {version}");

            file = Old("older failed");
            using (var old = new SqliteDb(file)) old.Exec("CREATE TABLE sync_changes(x)");
            Check(Fails(() => new SkreetStore(file)) != null && VersionOf(file) == version, $"a failure leaves version {version}, not a step in between");
            using (var old = new SqliteDb(file))
            {
                Check((long)old.Scalar("SELECT COUNT(*) FROM tasks") == 1 && old.Scalar("SELECT 1 FROM sqlite_master WHERE name='needs_you'") == null, "with nothing of the later steps");
                old.Exec("DROP TABLE sync_changes");
            }
            using (var store = new SkreetStore(file)) Check(store.SyncReady && VersionOf(Backups(file).Single()) == version, "and the next start does it all, after a backup of the original");

            file = Old("older no backup");
            var blocked = Path.Combine(Path.GetDirectoryName(file), "backups");
            File.WriteAllText(blocked, "not a folder");
            Check(Fails(() => new SkreetStore(file))?.Message.Contains("backup") == true && VersionOf(file) == version, $"without a backup version {version} isn't changed at all");
            File.Delete(blocked);
            using (var store = new SkreetStore(file)) Check(store.SyncReady && store.ListTasks(false).Count == 1, "until there is one");
        }
    }

    // Someone else saves something just as the migration begins: it's in the backup as well, or the migration waits for another start.
    static void WriterDuringBackup(string dir)
    {
        var file = NewFile(dir, "writer");
        using var other = Previous.Open(file);
        var (task, _) = Previous.Task(other, Previous.Project(other, FolderOf(dir, "alpha"), "ALP"), "Before");
        other.Exec("BEGIN IMMEDIATE");
        other.Exec("UPDATE tasks SET title='Saved at the last moment' WHERE id=?", task);
        var opening = Task.Run(() => { using var s = new SkreetStore(file); return (s.HeldBack, s.Version); });
        Thread.Sleep(500);
        Check(!opening.IsCompleted && Backups(file).Count == 0, "no backup while someone is still writing");
        other.Exec("COMMIT");
        Check(opening.GetAwaiter().GetResult() is (null, var version) && version == SkreetStore.Migrations.Length, "then it goes on");
        using (var copy = new SqliteDb(Backups(file).Single())) Check((string)copy.Scalar("SELECT title FROM tasks") == "Saved at the last moment", "the backup has the last change");

        // One that never lets go: this start works on the old version.
        file = NewFile(dir, "busy");
        using var busy = Previous.Open(file);
        Previous.Task(busy, Previous.Project(busy, FolderOf(dir, "alpha"), "ALP"), "First");
        busy.Exec("BEGIN IMMEDIATE");
        using (var store = new SkreetStore(file))
        {
            Check(store.Version == 4 && store.HeldBack?.Contains("busy") == true && Backups(file).Count == 0, "a busy database is left alone: " + store.HeldBack);
            busy.Exec("ROLLBACK");
            Check(store.CreateTask(1, "Second").Key == "ALP-002", "and works");
        }
        using (var store = new SkreetStore(file)) Check(store.SyncReady && store.ListTasks(false).Count == 2, "the next start migrates it");
    }

    static void TwoAtOnce(string dir)
    {
        for (int round = 0; round < 5; round++)
        {
            var file = NewFile(dir, "two at once " + round);
            using (var old = Previous.Open(file)) Previous.Task(old, Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First");
            using var together = new Barrier(4);
            var starts = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() => { together.SignalAndWait(); using var s = new SkreetStore(file); return s.HeldBack; }, TaskCreationOptions.LongRunning)).ToArray();
            Task.WaitAll(starts);
            Check(starts.All(s => s.Result == null) && VersionOf(file) == SkreetStore.Migrations.Length, "every start ends with the new version");
            Check(VersionOf(Backups(file).Single()) == 4, "one of them made the one backup, of the database from before");
        }
        // The file name is never shared, and a file that's there is never replaced.
        var source = Path.Combine(dir, "two at once 0", "skreetos.db");
        var taken = Path.Combine(dir, "two at once 0", "backups", "taken.db");
        File.WriteAllText(taken, "someone's");
        Check(Fails(() => DbBackup.Run(source, taken, overwrite: false)) != null && File.ReadAllText(taken) == "someone's", "a backup already there stays");
        Check(!Directory.EnumerateFiles(Path.GetDirectoryName(taken), "*.tmp").Any(), "and nothing is left behind");
    }

    // The power goes in the middle: the files as they are on disk before the last step, opened as after a restart.
    static void KilledHalfway(string dir)
    {
        var file = NewFile(dir, "killed");
        var after = NewFile(dir, "killed after");
        using (var db = Previous.Open(file))
        {
            var project = Previous.Project(db, FolderOf(dir, "alpha"), "ALP");
            for (int i = 0; i < 50; i++) Previous.Task(db, project, "Task " + i + new string('x', 2000));
            db.Query("PRAGMA cache_size=1");   // so unfinished pages reach the disk
            db.Exec("BEGIN IMMEDIATE");
            foreach (var stmt in SkreetStore.Migrations[4].Split(';')) if (stmt.Trim() != "") db.Exec(stmt);
            db.Exec("UPDATE tasks SET title='half', uid=lower(hex(randomblob(16)))");
            db.Exec("PRAGMA user_version=5");
            foreach (var end in new[] { "", "-wal" })
            {
                using var from = new FileStream(file + end, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = File.Create(after + end);
                from.CopyTo(to);
            }
            db.Exec("ROLLBACK");
        }
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(after), "backups"));
        var left = Path.Combine(Path.GetDirectoryName(after), "backups", "skreetos-before-sync-20260101-000000-00000000.db.tmp");
        File.WriteAllText(left, "half a backup");
        Check(VersionOf(after) == 4, "a migration that never finished never happened");
        using (var store = new SkreetStore(after))
            Check(store.SyncReady && store.ListTasks(false).Count == 50 && store.ListTasks(false).All(t => t.Title.StartsWith("Task ")), "and the next start does it from the beginning");
        Check(VersionOf(Backups(after).Single()) == 4 && !File.Exists(left), "with a whole backup, and the half one gone");
    }

    // A backup put back in place is the old database again, keeps its profile, and an earlier backup isn't touched by a later one.
    static void BackupsStayApart(string dir)
    {
        var file = NewFile(dir, "restore");
        using (var old = Previous.Open(file)) Previous.Task(old, Previous.Project(old, FolderOf(dir, "alpha"), "ALP"), "First");
        using (var store = new SkreetStore(file)) store.CreateTask(1, "After the backup");
        var first = Backups(file).Single();
        var bytes = File.ReadAllBytes(first);
        foreach (var end in new[] { "", "-wal", "-shm" }) File.Delete(file + end);
        File.Copy(first, file);
        using (var old = Previous.Open(file)) Check((long)old.Scalar("SELECT COUNT(*) FROM tasks") == 1 && (long)old.Scalar("PRAGMA application_id") == 1399541809, "restored, and still Personal");
        using (var store = new SkreetStore(file)) Check(store.SyncReady && store.CreateTask(1, "Again").Key == "ALP-002", "it migrates again");
        Check(Backups(file).Count == 2 && File.ReadAllBytes(first).SequenceEqual(bytes), "with a second backup beside the first");
    }

    // ---------------- R9 ----------------
    static void InsertedAndDeleted(string dir)
    {
        using var store = new SkreetStore(NewFile(dir, "r9"));
        var project = store.ProjectFor(FolderOf(dir, "alpha"));
        store.AddOrchestratorMessage("you", "From before pairing");
        store.StartTracking();
        Check(store.Tracking && store.Db.Query("SELECT uid FROM projects UNION ALL SELECT uid FROM orchestrator_messages").All(r => SkreetStore.IsUid(r["uid"] as string)), "existing rows get their id");
        Check(store.Position() == null, "without counting as changes: a snapshot takes those");

        // Inserted and deleted before anything was sent.
        store.AddOrchestratorMessage("you", "Gone before it was sent");
        var uid = (string)store.Db.Scalar("SELECT uid FROM orchestrator_messages ORDER BY id DESC LIMIT 1");
        store.Db.Exec("DELETE FROM orchestrator_messages WHERE uid=?", uid);
        var sent = store.ChangesAfter(0);
        Check(sent.Count == 1 && sent[0].Uid == uid && sent[0].Deleted, "deleted, exactly once: " + Lines(sent));

        // The caller still gets its own row's id and count, not a trigger's.
        var (task, _) = store.CreateTask(project, "One");
        Check(store.GetTask(task)?.Title == "One", "CreateTask returns the task's id");
        var need = store.AddNeedsYou(task, "ALP-001", null, null, "Which one?");
        Check(store.ResolveNeedsYou(need.Id) && !store.ResolveNeedsYou(need.Id), "row counts are the caller's own");
        for (int i = 0; i < 10; i++) store.Rename(task, "Name " + i);
        sent = store.ChangesAfter(sent[^1].Rev);
        Check(Lines(sent) == "need+ task+", "ten edits are one record: " + Lines(sent));
        Check(store.ChangesAfter(sent[^1].Rev).Count == 0, "and nothing is left over");

        // In small batches, each record still comes once.
        var from = sent[^1].Rev;
        var made = Enumerable.Range(0, 7).Select(i => store.CreateTask(project, "T" + i).Id).ToList();
        store.Rename(made[0], "Changed again");
        var seen = new List<SyncChange>();
        while (store.ChangesAfter(from, 3) is { Count: > 0 } batch) { seen.AddRange(batch); from = batch[^1].Rev; }
        Check(seen.Count == 7 && seen.Select(c => c.Uid).Distinct().Count() == 7, "seven tasks in batches of three: " + seen.Count);

        store.ClearOrchestrator();
        Check(Lines(store.ChangesAfter(from)) == "orchestratorMessage-", "clearing the orchestrator chat deletes each message");
        Check(store.Db.Query("SELECT 1 FROM sync_changes WHERE length(uid) <> 32 OR length(change_id) <> 32").Count == 0, "every line names a record");
    }

    static void PreviousBuildWhilePaired(string dir)
    {
        var file = NewFile(dir, "r9 previous");
        using (var store = new SkreetStore(file))
        {
            store.ProjectFor(FolderOf(dir, "alpha"));
            store.StartTracking();
        }
        string gone;
        using (var old = Previous.Open(file))
        {
            var (id, _) = Previous.Task(old, 1, "By the previous build");
            Previous.Work(old, id);
            var message = old.Insert("INSERT INTO orchestrator_messages(role, text, at) VALUES(?,?,?)", "you", "Gone", DateTime.UtcNow);
            gone = (string)old.Scalar("SELECT uid FROM orchestrator_messages WHERE id=?", message);
            old.Exec("DELETE FROM orchestrator_messages WHERE id=?", message);
        }
        using (var store = new SkreetStore(file))
        {
            Check(store.Tracking, "tracking is still on");
            var sent = store.ChangesAfter(0);
            Check(sent.Select(c => c.Uid).Distinct().Count() == sent.Count && sent.All(c => SkreetStore.IsUid(c.Uid)), "each once, each with an id");
            Check(Lines(sent.OrderBy(c => c.Type, StringComparer.Ordinal).ThenBy(c => c.Deleted)) == "agent+ need+ orchestratorMessage+ orchestratorMessage- schedule+ task+", "everything it made: " + Lines(sent));
            Check(sent.Single(c => c.Deleted).Uid == gone, "and what it deleted");
        }
    }

    static void OnlySyncedColumns(string dir)
    {
        using var store = new SkreetStore(NewFile(dir, "columns"));
        var (task, _) = store.CreateTask(store.ProjectFor(FolderOf(dir, "alpha")), "One");
        var agent = store.AddAgent(task, "claude", null, null, "auto", dir);
        var run = store.StartRun(1, "claude", null);
        store.AddSchedule(task, DateTime.UtcNow.AddDays(1), "daily", "claude", null, null, "auto");
        store.StartTracking();
        foreach (var sql in new[]
        {
            "UPDATE tasks SET base_commit='abc'", "UPDATE tasks SET title=title", "UPDATE agents SET provider_session_id='s', folder='f', role='r'",
            "UPDATE projects SET next_number=50", "UPDATE schedules SET permission='x', model='m', effort='e', last_fired_at='now'"
        }) store.Db.Exec(sql);
        store.UpdateRun(run, RunState.Running, "s-1");
        store.Event("test");
        Check(store.Position() == null, "private columns, runs and events aren't changes");
        store.Db.Exec("UPDATE tasks SET worktree='one'");
        var at = store.Position();
        Check(at != null, "getting a worktree is a change");
        store.Db.Exec("UPDATE tasks SET worktree='two'");
        Check(store.Position() == at, "where it is isn't");
        store.UpdateAgent(agent, activity: "Reading");
        Check(Lines(store.ChangesAfter(at.Rev)) == "agent+", "an agent's activity is");
    }

    static void Positions(string dir)
    {
        var file = NewFile(dir, "positions");
        var restored = NewFile(dir, "positions restored");
        SyncPosition last;
        using (var store = new SkreetStore(file))
        {
            var project = store.ProjectFor(FolderOf(dir, "alpha"));
            store.StartTracking();
            store.CreateTask(project, "One");
            var at = store.Position();
            store.StartTracking();
            Check(store.Position() == at && store.HasPosition(at), "starting twice changes nothing");
            Check(!store.HasPosition(at with { ChangeId = SkreetStore.NewUid() }) && !store.HasPosition(at with { Rev = at.Rev + 1 }) && !store.HasPosition(null), "a position is the exact pair");
            DbBackup.Run(file, restored);
            store.CreateTask(project, "Two");
            last = store.Position();

            // Changes made while it was off are in no line, so an old position must not look valid afterwards.
            var uid = store.Db.Scalar("SELECT uid FROM tasks ORDER BY id LIMIT 1");
            store.StopTracking();
            Check(!store.Tracking && store.Db.Query("SELECT 1 FROM sqlite_master WHERE type='trigger'").Count == 0, "off again");
            store.CreateTask(project, "While it was off");
            store.StartTracking();
            Check(!store.HasPosition(last), "a gap means starting over");
            Check(store.Db.Scalar("SELECT uid FROM tasks ORDER BY id LIMIT 1").Equals(uid), "ids stay for good");
            store.CreateTask(project, "Three");
            Check(store.Position().Rev > last.Rev, "rev never goes back");
        }
        using (var store = new SkreetStore(restored))
        {
            Check(store.Tracking, "a restored backup still tracks");
            while (store.Position().Rev < last.Rev) store.AddOrchestratorMessage("you", "Later");
            Check(store.Position().Rev == last.Rev && !store.HasPosition(last), "the same rev after a restored backup is another change");
        }
    }

    // ---------------- R11, before any hub ----------------
    static void TaskKeys(string dir)
    {
        using (var store = new SkreetStore(NewFile(dir, "r11")))
        {
            long app = store.ProjectFor(FolderOf(dir, "app")), apple = store.ProjectFor(FolderOf(dir, "apple"));
            var keys = Enumerable.Range(0, 6).Select(i => store.CreateTask(i % 2 == 0 ? app : apple, "T" + i).Key).ToList();
            Check(keys.SequenceEqual(Enumerable.Range(1, 6).Select(n => $"APP-{n:000}")), "app and apple share one count: " + string.Join(",", keys));
            Check(store.CreateTask(store.ProjectFor(FolderOf(dir, "Applet")), "Late").Key == "APP-007", "so does a project that comes later");
            Check(store.CreateTask(store.ProjectFor(FolderOf(dir, "beta")), "Other").Key == "BET-001", "another prefix has its own");
            Check(Fails(() => store.CreateTask(9999, "x")) is ArgumentException, "no such project");
        }

        // A database where the previous build got stuck: apple is at APP-001, which app already used.
        var file = NewFile(dir, "r11 stuck");
        using (var old = Previous.Open(file))
        {
            long app = Previous.Project(old, FolderOf(dir, "app"), "APP"), apple = Previous.Project(old, FolderOf(dir, "apple"), "APP");
            Previous.Task(old, app, "First");
            Check(Fails(() => Previous.Task(old, apple, "Stuck")) != null, "the previous build fails here");
            old.Exec("INSERT INTO tasks(project_id, key, title, status, order_key, created_at, updated_at) VALUES(?, 'APP-003', 'Ahead of the count', 'Backlog', 'W', 'x', 'x')", app);
        }
        using (var store = new SkreetStore(file))
        {
            Check(store.CreateTask(2, "A").Key == "APP-002" && store.CreateTask(2, "B").Key == "APP-004" && store.CreateTask(1, "C").Key == "APP-005", "it goes on, over keys that are taken");
            Check(store.Db.Query("SELECT key FROM tasks WHERE title IN ('First','Ahead of the count') ORDER BY key").Select(r => (string)r["key"]).SequenceEqual(new[] { "APP-001", "APP-003" }), "existing tasks keep their keys");
        }
    }

    static void RemoteBranches(string dir)
    {
        var oldRoot = Git.WorktreeRoot;
        Git.WorktreeRoot = Path.Combine(dir, "worktrees");
        try
        {
            var repo = Directory.CreateDirectory(Path.Combine(dir, "repo")).FullName;
            void Do(params string[] args) { var r = Git.Run(repo, args); Check(r.Ok, "git " + string.Join(" ", args) + ": " + r.Message); }
            Do("init", "-q", "-b", "main");
            Do("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "first");
            Check(Git.CreateWorktree(repo, "APP-001").Branch == "skreetos/APP-001", "a free name is used as it is");
            // What a fetch leaves behind when other computers have pushed.
            Do("update-ref", "refs/remotes/origin/skreetos/APP-002", "HEAD");
            Do("update-ref", "refs/remotes/team/fork/skreetos/APP-002-2", "HEAD");
            Do("update-ref", "refs/remotes/origin/skreetos/APP-0030", "HEAD");
            Check(Git.CreateWorktree(repo, "APP-002").Branch == "skreetos/APP-002-3", "names taken on any remote are skipped");
            Check(Git.CreateWorktree(repo, "APP-003").Branch == "skreetos/APP-003", "a longer key isn't this one");
            Check(Git.CreateWorktree(repo, "APP-001").Branch == "skreetos/APP-001-2", "local branches still count");
            Check(Fails(() => Git.RemoteBranchExists(Path.Combine(dir, "nowhere"), "x")) != null, "no answer from git doesn't mean the name is free");
        }
        finally { Git.WorktreeRoot = oldRoot; }
    }

    // ---------------- chats ----------------
    static void Chats(string dir)
    {
        using var store = new SkreetStore(NewFile(dir, "chats"));
        var folder = FolderOf(dir, "alpha");
        var project = store.ProjectFor(folder);
        var (task, _) = store.CreateTask(project, "One");
        var agent = store.AddAgent(task, "claude", null, null, "auto", folder);
        string a = SkreetStore.NewUid(), b = SkreetStore.NewUid();
        Dictionary<string, object> Row(string uid) => store.Db.Query("SELECT * FROM chats WHERE uid=?", uid).Single();
        store.StartTracking();

        // First without a CLI session, as when an agent has only just been started.
        store.SaveChat(new ChatRow(a, "claude") { Name = "ALP-001", Title = "Fix it", TaskId = task, AgentId = agent, Folder = folder }, used: true);
        Check((long)Row(a)["task_id"] == task && (long)Row(a)["project_id"] == project && Row(a)["session_id"] == null, "a new chat, with its task and project");
        Check((string)store.Db.Scalar("SELECT chat_uid FROM agents WHERE id=?", agent) == a, "its agent names it");
        store.SaveChat(new ChatRow(a, "claude") { SessionId = "s-1", Model = "opus", Title = "Another title" }, used: true);
        store.SaveChat(new ChatRow(a, "claude") { SessionId = "s-2" });
        var row = Row(a);
        Check((string)row["session_id"] == "s-2" && (string)row["model"] == "opus" && (string)row["title"] == "Fix it" && (long)row["task_id"] == task && row["name"] == null,
              "a new session is the same chat, and what isn't known now stays");
        Check(Count(store, "chats") == 1 && store.ChatUidFor("claude", "s-2") == a && store.ChatUidFor("codex", "s-2") == null && store.ChatUidFor("claude", null) == null, "found by its session");

        var at = store.Position();
        store.SaveChat(new ChatRow(a, "claude") { SessionId = "s-2" });
        Check(store.Position() == at, "saving the same again isn't a change");
        store.SaveChat(new ChatRow(a, "claude") { SessionId = "s-3" });
        Check(store.Position() == at, "nor is its CLI session id, which never syncs");

        store.CloseChat(a);
        Check(Row(a)["closed_at"] != null && Lines(store.ChangesAfter(at.Rev)) == "chat+", "closed");
        store.SaveChat(new ChatRow(a, "claude"));
        Check(Row(a)["closed_at"] == null, "and open again");
        store.SaveChat(new ChatRow(b, "codex") { Folder = folder, TaskId = 9999 });
        Check(Row(b)["task_id"] == null && (long)Row(b)["project_id"] == project, "a task that isn't there doesn't stop the chat being saved");
        store.CloseChatsExcept(new[] { b });
        Check(Equals(Row(a)["closed_at"], Row(a)["active_at"]) && Row(b)["closed_at"] == null, "a chat that didn't come back closed when it was last used");
        foreach (var bad in new[] { null, "", "../x", new string('A', 32), a + "0" })
            Check(!SkreetStore.IsUid(bad) && Fails(() => store.SaveChat(new ChatRow(bad, "claude"))) != null, "not an id: " + bad);
        Check(SkreetStore.ChatUidOf(new PaneState { ChatId = a }) == a && SkreetStore.IsUid(SkreetStore.ChatUidOf(new PaneState { ChatId = "edited" })), "a pane's saved id, or a new one if it isn't one");
    }

    static void Titles()
    {
        Check(ChatRow.TitleOf("Look at these files.\n\nAttached files:\n- C:\\Users\\someone\\photo.jpg") == "Look at these files.", "no paths of attached files");
        Check(ChatRow.TitleOf("Task ALP-001 (tracked in SkreetOs's task queue).\n\nFix  the\nmenu") == "Fix the menu", "no task line, and one line");
        Check(ChatRow.TitleOf("What is this?\n\n🖼 IMG_1.jpg") == "What is this?", "nor the names of attached pictures");
        Check(ChatRow.TitleOf(ContextStore.Prepend("- A private fact", "Task ALP-001 (tracked in SkreetOs's task queue).\n\nHello")) == "Hello", "nor saved facts");
        Check(ChatRow.TitleOf(null) == null && ChatRow.TitleOf(" \n ") == null, "nothing");
        Check(ChatRow.TitleOf(new string('a', 130) + " FAKE-" + new string('k', 60) + " more") == new string('a', 130), "a long title never ends in half a word");
        Check(ChatRow.TitleOf(new string('k', 400)) == null, "one endless word gives no title");
    }
}
