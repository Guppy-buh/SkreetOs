using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SkreetOs
{
    // Where a copy of this computer's records ends. rev alone isn't enough: after a restored backup the same rev can stand
    // for another change (docs/SYNC.md 7.3).
    public sealed record SyncPosition(long Rev, string ChangeId);

    // One line of sync_changes: which record changed, never what's in it.
    public sealed record SyncChange(long Rev, string ChangeId, string Type, string Uid, bool Deleted);

    // The database side of sync (docs/SYNC.md 6 and 7; migrations 5 and 7 in Store.cs). There is no network here. Tracking
    // is turned on by the first sending of records (Sync/SyncOwner.cs), not by pairing. Until then there are no triggers and no change
    // lines, so every write is as before.
    public sealed partial class SkreetStore
    {
        // The migration that sync needs. An older database gets a checked backup first, and stays as it is without one.
        public const int SyncSchema = 5;

        // Why the database was left on its old version, or null. Tasks and history work on it; only sync needs the new one.
        public string HeldBack { get; private set; }

        public bool SyncReady => Version >= SyncSchema;

        // The migration that sending records needs.
        public const int RecordsSchema = 7;
        public bool RecordsReady => Version >= RecordsSchema;
        internal string FilePath => file;

        // The global id of a record: 32 lowercase hex digits, the same form the insert triggers make.
        public static string NewUid() => Guid.NewGuid().ToString("N");
        public static bool IsUid(string s) => s?.Length == 32 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        // ---------------- the backup before migration 5 ----------------
        // A new file beside the daily backup, never over an older one. Returns its path; throws, leaving no file, when it can't
        // be made or isn't the same as the database. Call it with the write lock held (Migrate), so both stay the same.
        string BackUpBeforeSync()
        {
            // The random part keeps two attempts in one second apart, so neither can replace or remove the other's file.
            var name = "skreetos-before-sync-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + NewUid().Substring(0, 8);
            var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file)), "backups");
            var target = Path.Combine(dir, name + ".db");
            // Left by a SkreetOs that was closed in the middle of this. The write lock means nobody is writing one now.
            if (Directory.Exists(dir)) foreach (var old in Directory.EnumerateFiles(dir, "skreetos-before-sync-*.tmp")) DeleteQuietly(old);
            DbBackup.Run(file, target, overwrite: false);   // one consistent copy, integrity checked. If this throws, there's no file of ours
            try
            {
                string Copy(string sql) => WinSqlite.Query(target, sql).FirstOrDefault()?.Values.FirstOrDefault();
                foreach (var pragma in new[] { "user_version", "application_id" })
                    if (Copy("PRAGMA " + pragma) != Convert.ToString(Db.Scalar("PRAGMA " + pragma))) throw new InvalidDataException($"The backup has another {pragma}.");
                foreach (var row in Db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"))
                {
                    var count = "SELECT COUNT(*) FROM " + WinSqlite.QuoteName((string)row["name"]);
                    if (Copy(count) != Convert.ToString(Db.Scalar(count))) throw new InvalidDataException($"The backup is missing rows in {row["name"]}.");
                }
                return target;
            }
            catch { DeleteQuietly(target); throw; }
        }

        static void DeleteQuietly(string path)
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // ---------------- change tracking ----------------
        // Each synced table, its record type, and the columns whose changes matter to another computer. Anything else (folders
        // of agents, CLI session ids, base commits, counters) is private: it isn't sent, so changing it isn't a change.
        internal static readonly (string Table, string Type, string[] Columns)[] Synced =
        {
            ("projects", "project", new[] { "name", "prefix", "folder", "repo" }),
            ("tasks", "task", new[] { "project_id", "key", "title", "summary", "prompt", "status", "priority", "pinned", "order_key", "branch", "base_branch", "worktree", "created_at", "updated_at", "closed_at" }),
            ("agents", "agent", new[] { "task_id", "chat_uid", "provider", "model", "effort", "permission", "title", "activity", "updated_at" }),
            ("schedules", "schedule", new[] { "task_id", "fire_at", "repeat", "provider", "enabled" }),
            ("needs_you", "need", new[] { "task_id", "agent", "reason", "text", "created", "resolved" }),
            ("orchestrator_messages", "orchestratorMessage", new[] { "role", "text", "at" }),
            ("chats", "chat", new[] { "name", "provider", "model", "title", "task_id", "project_id", "created_at", "active_at", "closed_at" })
        };

        const string RandomUid = "lower(hex(randomblob(16)))";

        // In the database rather than in this code, so a write that forgets about sync, or a previous build, is caught too.
        static IEnumerable<(string Name, string Sql)> Triggers()
        {
            static string Line(string type, string uid, int deleted) =>
                $"INSERT INTO sync_changes(change_id, type, uid, deleted, at) SELECT {RandomUid}, '{type}', {uid}, {deleted}, strftime('%Y-%m-%dT%H:%M:%fZ','now')";
            foreach (var (table, type, columns) in Synced)
            {
                // The new row gets its uid here, so every line names a row even if it's deleted before it's sent.
                var name = $"sync_{table}_insert";
                yield return (name, $"CREATE TRIGGER {name} AFTER INSERT ON {table} BEGIN " +
                    $"UPDATE {table} SET uid = {RandomUid} WHERE id = NEW.id AND uid IS NULL; " +
                    $"{Line(type, "uid", 0)} FROM {table} WHERE id = NEW.id; END");
                // Only whether a task has a worktree is sent, not where it is.
                var changed = string.Join(" OR ", columns.Select(c => c == "worktree" ? "(OLD.worktree IS NULL) <> (NEW.worktree IS NULL)" : $"OLD.{c} IS NOT NEW.{c}"));
                name = $"sync_{table}_update";
                yield return (name, $"CREATE TRIGGER {name} AFTER UPDATE OF {string.Join(", ", columns)} ON {table} WHEN {changed} BEGIN {Line(type, "NEW.uid", 0)}; END");
                name = $"sync_{table}_delete";
                yield return (name, $"CREATE TRIGGER {name} AFTER DELETE ON {table} BEGIN {Line(type, "OLD.uid", 1)}; END");
            }
            // What a task waits for is part of its record. Deleted with the task itself: then its own line says so, and this finds no row.
            foreach (var (when, row) in new[] { ("insert", "NEW"), ("delete", "OLD") })
            {
                var name = "sync_task_dependencies_" + when;
                yield return (name, $"CREATE TRIGGER {name} AFTER {when.ToUpperInvariant()} ON task_dependencies BEGIN {Line("task", "uid", 0)} FROM tasks WHERE id = {row}.task_id; END");
            }
        }

        Dictionary<string, string> CurrentTriggers() =>
            Db.Query("SELECT name, sql FROM sqlite_master WHERE type='trigger' AND name GLOB 'sync_*'").ToDictionary(r => (string)r["name"], r => (string)r["sql"]);

        // True when every trigger is there exactly as this build makes it.
        public bool Tracking
        {
            get
            {
                var there = CurrentTriggers();
                var wanted = Triggers().ToList();
                return there.Count == wanted.Count && wanted.All(t => there.TryGetValue(t.Name, out var sql) && sql == t.Sql);
            }
        }

        // For sending records: gives every existing row its uid, then logs each change. Rows keep the uid they have. Does nothing when
        // it's already on. Otherwise older lines go, because changes made while it was off are missing from them: whoever had a
        // copy gets a new one. rev still never goes back (AUTOINCREMENT).
        public void StartTracking()
        {
            if (!RecordsReady) throw new InvalidOperationException("The database isn't ready for sync. " + HeldBack);
            if (Tracking) return;
            // Most ids a few at a time, so the window never waits for all of them. What is added meanwhile gets its id below.
            foreach (var (table, _, _) in Synced)
                while (Db.Exec($"UPDATE {table} SET uid = {RandomUid} WHERE id IN (SELECT id FROM {table} WHERE uid IS NULL LIMIT 500)") > 0) { }
            Db.InTransaction(() =>
            {
                if (Tracking) return 0;
                DropTracking();
                foreach (var (table, _, _) in Synced) Db.Exec($"UPDATE {table} SET uid = {RandomUid} WHERE uid IS NULL");
                foreach (var (_, sql) in Triggers()) Db.Exec(sql);   // not through Migrate, which splits at every ;
                return 0;
            });
        }

        // For unpairing: writes are as they were before pairing. The uids stay.
        public void StopTracking()
        {
            if (SyncReady) Db.InTransaction(() => { DropTracking(); return 0; });
        }

        void DropTracking()
        {
            foreach (var name in CurrentTriggers().Keys) Db.Exec("DROP TRIGGER " + WinSqlite.QuoteName(name));
            Db.Exec("DELETE FROM sync_changes");
        }

        // The newest change, or null when nothing has changed since tracking began.
        public SyncPosition Position() =>
            Db.Query("SELECT rev, change_id FROM sync_changes ORDER BY rev DESC LIMIT 1").Select(r => new SyncPosition((long)r["rev"], (string)r["change_id"])).FirstOrDefault();

        // The type of a line that is only a place in the list, for a database where nothing has changed yet. It's never sent.
        internal const string StartLine = "start";

        // Where a snapshot begins: a line made for it. Its own each time, because a hub passes the copy on: a PC that has an earlier copy ending
        // at the newest change would look up to date there, also when the hub needed this one for what that copy lacks (docs/SYNC.md 21).
        internal SyncPosition SnapshotPosition() => Db.InTransaction(() =>
        {
            AddChange(StartLine, NewUid());
            return Position();
        });

        void AddChange(string type, string uid) =>
            Db.Exec("INSERT INTO sync_changes(change_id, type, uid, deleted, at) VALUES(?,?,?,0,?)", NewUid(), type, uid, DateTime.UtcNow);

        // The computer record as last sent, as JSON, or null. It has no table of its own, so saving another one logs the change here.
        internal string Self() => Db.Scalar("SELECT computer FROM sync_self") as string;
        internal void SaveSelf(string uid, string computer)
        {
            if (Self() == computer) return;
            Db.InTransaction(() =>
            {
                Db.Exec("INSERT INTO sync_self(id, computer) VALUES(1,?) ON CONFLICT(id) DO UPDATE SET computer=excluded.computer", computer);
                AddChange("computer", uid);
                return 0;
            });
        }

        // The usage record as last saved, as JSON, or null (SyncPc.ShareUsage). Only in memory: every scan makes it again, so it needs no table, and
        // after a start nothing is sent until the first scan. A change is logged only while tracking is on, so a PC that isn't paired adds no lines;
        // when tracking starts, the first snapshot has it anyway.
        string usage;
        readonly object usageGate = new();
        internal string Usage() { lock (usageGate) return usage; }
        internal void SaveUsage(string uid, string data)
        {
            lock (usageGate)
            {
                if (usage == data) return;
                Db.InTransaction(() => { if (Tracking) AddChange("usage", uid); return 0; });
                usage = data;
            }
        }

        // repo: host/path only (SyncText.Repo), or null.
        internal void SetRepo(long project, string repo) => Db.Exec("UPDATE projects SET repo=? WHERE id=? AND repo IS NOT ?", repo, project, repo);

        // Of the lines from before that time only the newest stays, and none below it. So a copy that ends there or later goes on, and an
        // older one gets a snapshot: a position never stays valid when a line after it is gone. That's also why the lowest go first.
        internal void PruneChanges(DateTime before)
        {
            if (Db.Scalar("SELECT rev FROM sync_changes WHERE at < ? ORDER BY rev DESC LIMIT 1", before) is not long keep) return;
            while (Db.Exec("DELETE FROM sync_changes WHERE rev IN (SELECT rev FROM sync_changes WHERE rev < ? ORDER BY rev LIMIT 1000)", keep) > 0) { }
        }

        // Whether a copy that ends at p can go on from there. If not, it needs a snapshot.
        public bool HasPosition(SyncPosition p) =>
            p != null && Db.Scalar("SELECT 1 FROM sync_changes WHERE rev=? AND change_id=?", p.Rev, p.ChangeId) != null;

        // The records changed after rev, oldest first, each once at its latest change: ten edits to a task are one line. The
        // last line's rev is where the next batch starts.
        public List<SyncChange> ChangesAfter(long rev, int limit = 200) =>
            Db.Query("SELECT * FROM sync_changes c WHERE rev > ? AND NOT EXISTS (SELECT 1 FROM sync_changes n WHERE n.type = c.type AND n.uid = c.uid AND n.rev > c.rev) ORDER BY rev LIMIT ?", rev, limit)
              .Select(r => new SyncChange((long)r["rev"], (string)r["change_id"], (string)r["type"], (string)r["uid"], (long)r["deleted"] != 0)).ToList();
    }
}
