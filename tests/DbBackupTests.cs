using SkreetOs;

// The daily copy of skreetos.db (DbBackup.cs): made while the database is in use, checked before it replaces the old
// copy, and a failed backup leaves the old copy alone. Scratch databases only.
static class DbBackupTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static Exception Fails(Action action)
    {
        try { action(); } catch (Exception ex) { return ex; }
        return null;
    }

    static string Titles(string file) =>
        string.Join(",", WinSqlite.Query(file, "SELECT title FROM tasks ORDER BY id").Select(r => r["title"]));

    public static void Run(string temp)
    {
        Check(!new AppConfig().DailyBackup, "Off by default");
        Due();

        var dir = Directory.CreateDirectory(Path.Combine(temp, "db backup")).FullName;
        var source = Path.Combine(dir, "skreetos.db");
        var target = Path.Combine(dir, "backups", "it's a copy.db");
        Check(DbBackup.LastBackup(target) == null, "No copy yet");

        using (var store = new SkreetStore(source))
        {
            var project = store.ProjectFor(dir);
            store.CreateTask(project, "First");
            DbBackup.Run(source, target);
            Check(Titles(target) == "First", "Copy has the data, which is still in the write-ahead log");
            Check(WinSqlite.Query(target, "PRAGMA user_version")[0].Values.Single() == SkreetStore.Migrations.Length.ToString(), "Copy keeps the schema version");
            Check(DbBackup.LastBackup(target) is DateTime made && Math.Abs((DateTime.UtcNow - made).TotalMinutes) < 5
                && !DbBackup.IsDue(made, made), "Backup time");

            // Mid-transaction: the copy has only what was committed, and the app's write isn't disturbed.
            store.CreateTask(project, "Second");
            store.Db.InTransaction(() =>
            {
                store.Db.Exec("UPDATE tasks SET title='Half-done' WHERE title='First'");
                Task.Run(() => DbBackup.Run(source, target)).GetAwaiter().GetResult();
                return 0;
            });
            Check(Titles(target) == "First,Second", "Only committed data is copied: " + Titles(target));
            Check(Titles(source) == "Half-done,Second", "The open write still went through");

            UnderLoad(store, source, target);
        }

        // The copy opens as a normal SkreetOs database.
        var restored = Path.Combine(dir, "restored", "skreetos.db");
        Directory.CreateDirectory(Path.GetDirectoryName(restored));
        File.Copy(target, restored);
        using (var store = new SkreetStore(restored))
            Check(store.ListTasks(false).Count == 2, "The copy can be used as the database");

        FailuresKeepTheOldCopy(dir, source, target);
    }

    static void Due()
    {
        var noon = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();
        Check(DbBackup.IsDue(null, noon), "Due without a copy");
        Check(!DbBackup.IsDue(noon.AddHours(-11), noon), "Not twice in a day");
        Check(DbBackup.IsDue(noon.AddHours(-13), noon), "Due on a new day");
        Check(DbBackup.IsDue(noon.AddDays(3), noon), "A copy from the future doesn't block backups");
    }

    // Copies made while another thread keeps writing are all sound.
    static void UnderLoad(SkreetStore store, string source, string target)
    {
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) { store.Event("test", null, new string('x', 500)); started.Set(); }
        });
        try
        {
            Check(started.Wait(10000), "Writer started");
            for (int i = 0; i < 5; i++) { DbBackup.Run(source, target); DbBackup.Verify(target); }
        }
        finally { stop.Cancel(); writer.GetAwaiter().GetResult(); }
        Check(int.Parse(WinSqlite.Query(target, "SELECT COUNT(*) AS n FROM events")[0]["n"]) > 0, "Copy made while writing");
    }

    static void FailuresKeepTheOldCopy(string dir, string source, string target)
    {
        var good = File.ReadAllBytes(target);
        void Kept(string what, string badSource)
        {
            Check(Fails(() => DbBackup.Run(badSource, target)) != null, what + " is an error");
            Check(File.ReadAllBytes(target).AsSpan().SequenceEqual(good), what + " keeps the old copy");
            Check(!File.Exists(target + ".tmp"), what + " leaves no half-made copy");
        }

        var missing = Path.Combine(dir, "missing.db");
        Kept("A missing database", missing);
        Check(!File.Exists(missing), "A missing database isn't created");

        var garbage = Path.Combine(dir, "garbage.db");
        File.WriteAllText(garbage, new string('?', 8192));
        Kept("A damaged database", garbage);

        // SQLite copies an empty database happily: only our own check stops it.
        var empty = Path.Combine(dir, "empty.db");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Kept("An empty database", empty);

        // A copy damaged on its way to disk fails the check.
        var damaged = Path.Combine(dir, "damaged.db");
        var bytes = (byte[])good.Clone();
        Array.Fill(bytes, (byte)0xFF, 4096, bytes.Length - 4096);   // everything after the first page
        File.WriteAllBytes(damaged, bytes);
        Check(Fails(() => DbBackup.Verify(damaged)) != null, "A damaged copy fails the check");

        // A copy another program holds open can't be replaced: an error, and it stays as it was.
        using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read)) Kept("A locked copy", source);

        // Left over from a backup that was cut short.
        File.WriteAllText(target + ".tmp", "half a copy");
        DbBackup.Run(source, target);
        Check(Titles(target) == "Half-done,Second" && !File.Exists(target + ".tmp"), "Recovers from an interrupted backup");
    }
}
