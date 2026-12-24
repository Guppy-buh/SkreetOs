using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SkreetOs
{
    // A read-write SQLite connection through winsqlite3.dll (ships with Windows 10/11), with bound parameters only.
    // The Linux app sends that name to its own SQLite library (linux/app/Runtime.cs).
    // One connection, guarded by a lock: callers on any thread share it safely.
    public sealed class SqliteDb : IDisposable
    {
        const string Dll = "winsqlite3.dll";
        const int SQLITE_OK = 0, SQLITE_ROW = 100, SQLITE_DONE = 101, SQLITE_NULL = 5, SQLITE_INTEGER = 1;
        const int OPEN_READWRITE = 2, OPEN_CREATE = 4, OPEN_FULLMUTEX = 0x10000;
        static readonly IntPtr Transient = new IntPtr(-1);

        [DllImport(Dll)] static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll)] static extern int sqlite3_close_v2(IntPtr db);
        [DllImport(Dll)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport(Dll)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
        [DllImport(Dll)] static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll)] static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll)] static extern int sqlite3_bind_text(IntPtr stmt, int i, byte[] text, int n, IntPtr destructor);
        [DllImport(Dll)] static extern int sqlite3_bind_int64(IntPtr stmt, int i, long value);
        [DllImport(Dll)] static extern int sqlite3_bind_null(IntPtr stmt, int i);
        [DllImport(Dll)] static extern int sqlite3_column_count(IntPtr stmt);
        [DllImport(Dll)] static extern IntPtr sqlite3_column_name(IntPtr stmt, int i);
        [DllImport(Dll)] static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
        [DllImport(Dll)] static extern int sqlite3_column_type(IntPtr stmt, int i);
        [DllImport(Dll)] static extern long sqlite3_column_int64(IntPtr stmt, int i);
        [DllImport(Dll)] static extern long sqlite3_last_insert_rowid(IntPtr db);
        [DllImport(Dll)] static extern int sqlite3_changes(IntPtr db);
        [DllImport(Dll)] static extern IntPtr sqlite3_errmsg(IntPtr db);

        IntPtr db;
        readonly object gate = new object();

        public SqliteDb(string file)
        {
            if (sqlite3_open_v2(Z(file), out db, OPEN_READWRITE | OPEN_CREATE | OPEN_FULLMUTEX, IntPtr.Zero) != SQLITE_OK)
            {
                var msg = db != IntPtr.Zero ? Error() : "cannot open " + file;
                if (db != IntPtr.Zero) sqlite3_close_v2(db);
                db = IntPtr.Zero;
                throw new IOException(msg);
            }
            sqlite3_busy_timeout(db, 3000);
        }

        static byte[] Z(string s) => Encoding.UTF8.GetBytes((s ?? "") + "\0");
        string Error() => Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "SQLite error";

        IntPtr Prepare(string sql, object[] args)
        {
            if (db == IntPtr.Zero) throw new ObjectDisposedException(nameof(SqliteDb));
            if (sqlite3_prepare_v2(db, Z(sql), -1, out var stmt, IntPtr.Zero) != SQLITE_OK) throw new InvalidOperationException(Error() + " · " + sql);
            for (int i = 0; i < (args?.Length ?? 0); i++)
            {
                var a = args[i];
                int rc = a switch
                {
                    null => sqlite3_bind_null(stmt, i + 1),
                    long l => sqlite3_bind_int64(stmt, i + 1, l),
                    int n => sqlite3_bind_int64(stmt, i + 1, n),
                    bool b => sqlite3_bind_int64(stmt, i + 1, b ? 1 : 0),
                    DateTime d => BindText(stmt, i + 1, Iso(d)),
                    _ => BindText(stmt, i + 1, a.ToString())
                };
                if (rc != SQLITE_OK) { sqlite3_finalize(stmt); throw new InvalidOperationException(Error()); }
            }
            return stmt;
        }

        static int BindText(IntPtr stmt, int i, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            return sqlite3_bind_text(stmt, i, bytes, bytes.Length, Transient);
        }

        public static string Iso(DateTime d) => d.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        // Runs a statement; returns the number of rows it changed.
        public int Exec(string sql, params object[] args)
        {
            lock (gate)
            {
                var stmt = Prepare(sql, args);
                try
                {
                    int rc;
                    while ((rc = sqlite3_step(stmt)) == SQLITE_ROW) { }
                    if (rc != SQLITE_DONE) throw new InvalidOperationException(Error());
                    return sqlite3_changes(db);
                }
                finally { sqlite3_finalize(stmt); }
            }
        }

        public long Insert(string sql, params object[] args)
        {
            lock (gate) { Exec(sql, args); return sqlite3_last_insert_rowid(db); }
        }

        public List<Dictionary<string, object>> Query(string sql, params object[] args)
        {
            var rows = new List<Dictionary<string, object>>();
            lock (gate)
            {
                var stmt = Prepare(sql, args);
                try
                {
                    int n = sqlite3_column_count(stmt), rc;
                    while ((rc = sqlite3_step(stmt)) == SQLITE_ROW)
                    {
                        var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < n; i++)
                        {
                            var name = Marshal.PtrToStringUTF8(sqlite3_column_name(stmt, i)) ?? ("col" + i);
                            row[name] = sqlite3_column_type(stmt, i) switch
                            {
                                SQLITE_NULL => null,
                                SQLITE_INTEGER => sqlite3_column_int64(stmt, i),
                                _ => Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, i))
                            };
                        }
                        rows.Add(row);
                    }
                    if (rc != SQLITE_DONE) throw new InvalidOperationException(Error());
                }
                finally { sqlite3_finalize(stmt); }
            }
            return rows;
        }

        public object Scalar(string sql, params object[] args)
        {
            var rows = Query(sql, args);
            if (rows.Count == 0) return null;
            foreach (var v in rows[0].Values) return v;
            return null;
        }

        // Runs body inside one transaction; rolls back if it throws. Inside another one it's part of that: what fails there has to fail as a whole.
        public T InTransaction<T>(Func<T> body)
        {
            lock (gate)
            {
                if (inside) return body();
                Exec("BEGIN IMMEDIATE");
                inside = true;
                try { var r = body(); Exec("COMMIT"); return r; }
                catch { try { Exec("ROLLBACK"); } catch { } throw; }
                finally { inside = false; }
            }
        }
        bool inside;   // under the lock, so it's always this thread's own

        public void Dispose()
        {
            lock (gate)
            {
                if (db != IntPtr.Zero) sqlite3_close_v2(db);
                db = IntPtr.Zero;
            }
        }
    }

    // SkreetOs's own database (%USERPROFILE%\.skreetos\skreetos.db): projects, tasks, agents, runs and an event log.
    // config.json keeps settings; this keeps history that grows. Schema changes are numbered migrations (PRAGMA user_version).
    // Chat text isn't stored here, only each chat's title (Store.Chats.cs). The orchestrator chat in Store.Attention.cs is the one conversation kept.
    public sealed partial class SkreetStore : IDisposable
    {
        public static string DefaultPath => Path.Combine(AppConfig.Dir, "skreetos.db");
        public static SkreetStore Shared { get; private set; }   // null until Open succeeds (the app works without it)

        public SqliteDb Db { get; }

        public static readonly string[] Migrations =
        {
            // 1: projects, tasks, agents, runs and events
            """
            CREATE TABLE projects(
              id INTEGER PRIMARY KEY,
              folder TEXT NOT NULL UNIQUE COLLATE NOCASE,
              name TEXT NOT NULL,
              prefix TEXT NOT NULL,
              next_number INTEGER NOT NULL DEFAULT 1,
              created_at TEXT NOT NULL);
            CREATE TABLE tasks(
              id INTEGER PRIMARY KEY,
              project_id INTEGER NOT NULL REFERENCES projects(id),
              key TEXT NOT NULL UNIQUE,
              title TEXT NOT NULL,
              summary TEXT,
              status TEXT NOT NULL,
              priority TEXT NOT NULL DEFAULT 'medium',
              pinned INTEGER NOT NULL DEFAULT 0,
              order_key TEXT NOT NULL,
              created_at TEXT NOT NULL,
              updated_at TEXT NOT NULL,
              closed_at TEXT);
            CREATE INDEX tasks_status ON tasks(status, priority, order_key);
            CREATE TABLE agents(
              id INTEGER PRIMARY KEY,
              task_id INTEGER REFERENCES tasks(id),
              provider TEXT NOT NULL,
              provider_session_id TEXT,
              role TEXT NOT NULL DEFAULT 'worker',
              title TEXT,
              model TEXT,
              effort TEXT,
              permission TEXT,
              folder TEXT,
              activity TEXT,
              created_at TEXT NOT NULL,
              updated_at TEXT NOT NULL);
            CREATE TABLE runs(
              id INTEGER PRIMARY KEY,
              agent_id INTEGER REFERENCES agents(id),
              pane INTEGER,
              provider TEXT NOT NULL,
              session_id TEXT,
              state TEXT NOT NULL,
              status_phrase TEXT,
              started_at TEXT NOT NULL,
              ended_at TEXT,
              exit_code INTEGER);
            CREATE INDEX runs_session ON runs(session_id);
            CREATE TABLE events(
              id INTEGER PRIMARY KEY,
              at TEXT NOT NULL,
              kind TEXT NOT NULL,
              run_id INTEGER,
              data TEXT);
            CREATE INDEX events_at ON events(at)
            """,
            // 2: the task queue: a task keeps the prompt you gave it; scheduled (and repeating) agent launches
            """
            ALTER TABLE tasks ADD COLUMN prompt TEXT;
            CREATE INDEX agents_task ON agents(task_id);
            CREATE TABLE schedules(
              id INTEGER PRIMARY KEY,
              task_id INTEGER NOT NULL REFERENCES tasks(id),
              fire_at TEXT NOT NULL,
              repeat TEXT NOT NULL DEFAULT 'none',
              provider TEXT NOT NULL,
              model TEXT,
              effort TEXT,
              permission TEXT,
              enabled INTEGER NOT NULL DEFAULT 1,
              last_fired_at TEXT,
              created_at TEXT NOT NULL);
            CREATE INDEX schedules_due ON schedules(enabled, fire_at)
            """,
            // 3: a task can work in its own git worktree (Git.cs): its folder, branch, and what it branched from
            """
            ALTER TABLE tasks ADD COLUMN worktree TEXT;
            ALTER TABLE tasks ADD COLUMN branch TEXT;
            ALTER TABLE tasks ADD COLUMN base_branch TEXT;
            ALTER TABLE tasks ADD COLUMN base_commit TEXT
            """,
            // 4: the orchestrator chat, and NEEDS-YOU items (things only you can decide) (Store.Attention.cs)
            """
            CREATE TABLE orchestrator_messages(
              id INTEGER PRIMARY KEY,
              role TEXT NOT NULL,
              text TEXT NOT NULL,
              at TEXT NOT NULL);
            CREATE TABLE needs_you(
              id INTEGER PRIMARY KEY,
              task_id INTEGER,
              task_key TEXT,
              agent TEXT,
              reason TEXT,
              text TEXT NOT NULL,
              created TEXT NOT NULL,
              resolved TEXT);
            CREATE INDEX needs_you_open ON needs_you(resolved, task_id)
            """,
            // 5: groundwork for sync (docs/SYNC.md; Store.Sync.cs, Store.Chats.cs): lasting ids, chats, and the list of changes.
            // A row's uid stays empty until pairing gives it one. Only adds things, so the previous build can still open the
            // database. chats.sent_load and sent_next: how much of its text the hub last confirmed (7.4).
            """
            ALTER TABLE projects ADD COLUMN uid TEXT;
            ALTER TABLE tasks ADD COLUMN uid TEXT;
            ALTER TABLE agents ADD COLUMN uid TEXT;
            ALTER TABLE agents ADD COLUMN chat_uid TEXT;
            ALTER TABLE schedules ADD COLUMN uid TEXT;
            ALTER TABLE needs_you ADD COLUMN uid TEXT;
            ALTER TABLE orchestrator_messages ADD COLUMN uid TEXT;
            CREATE UNIQUE INDEX projects_uid ON projects(uid);
            CREATE UNIQUE INDEX tasks_uid ON tasks(uid);
            CREATE UNIQUE INDEX agents_uid ON agents(uid);
            CREATE UNIQUE INDEX schedules_uid ON schedules(uid);
            CREATE UNIQUE INDEX needs_you_uid ON needs_you(uid);
            CREATE UNIQUE INDEX orchestrator_messages_uid ON orchestrator_messages(uid);
            CREATE TABLE chats(
              id INTEGER PRIMARY KEY,
              uid TEXT NOT NULL UNIQUE,
              name TEXT,
              provider TEXT NOT NULL,
              model TEXT,
              title TEXT,
              session_id TEXT,
              task_id INTEGER REFERENCES tasks(id),
              project_id INTEGER REFERENCES projects(id),
              created_at TEXT NOT NULL,
              active_at TEXT NOT NULL,
              closed_at TEXT,
              sent_load TEXT,
              sent_next INTEGER);
            CREATE INDEX chats_session ON chats(provider, session_id);
            CREATE TABLE sync_changes(
              rev INTEGER PRIMARY KEY AUTOINCREMENT,
              change_id TEXT NOT NULL,
              type TEXT NOT NULL,
              uid TEXT NOT NULL,
              deleted INTEGER NOT NULL DEFAULT 0,
              at TEXT NOT NULL);
            CREATE INDEX sync_changes_record ON sync_changes(type, uid, rev)
            """,
            // 6: pairing a PC with a hub (docs/SYNC.md 8; Store.Pairing.cs). sync_binding: on a PC, the one hub it belongs to.
            // sync_hub and sync_computers: on a hub, who it is and which PCs it knows, with token hashes only.
            """
            CREATE TABLE sync_binding(
              id INTEGER PRIMARY KEY CHECK(id = 1),
              profile_id TEXT NOT NULL,
              kind TEXT NOT NULL,
              hub_device_id TEXT,
              hub_key TEXT,
              address TEXT,
              confirmed INTEGER NOT NULL DEFAULT 0,
              bound INTEGER NOT NULL DEFAULT 0,
              block_start INTEGER,
              block_end INTEGER);
            CREATE TABLE sync_hub(
              id INTEGER PRIMARY KEY CHECK(id = 1),
              profile_id TEXT NOT NULL,
              kind TEXT NOT NULL,
              hub_key TEXT NOT NULL,
              block_start INTEGER,
              block_end INTEGER,
              next_block INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE sync_computers(
              device_id TEXT PRIMARY KEY,
              name TEXT NOT NULL,
              token_hash TEXT NOT NULL UNIQUE,
              block_start INTEGER NOT NULL,
              block_end INTEGER NOT NULL,
              confirmed INTEGER NOT NULL DEFAULT 0,
              paired_at TEXT NOT NULL,
              last_seen_at TEXT)
            """,
            // 7: records to the hub (docs/SYNC.md 7.3). projects.repo: host and path of its git remote. sync_binding: the hub this PC
            // is bound to while another one is being tried (Replace hub), the end of the highest block of task numbers it ever
            // had, the highest number it knew any other computer to have, and when it was last up to date. sync_self: the computer record as last sent. sync_keys: numbers the hub
            // has seen in use, so a restored backup doesn't give them out again.
            """
            ALTER TABLE projects ADD COLUMN repo TEXT;
            ALTER TABLE sync_binding ADD COLUMN bound_profile_id TEXT;
            ALTER TABLE sync_binding ADD COLUMN used_to INTEGER;
            ALTER TABLE sync_binding ADD COLUMN known_to INTEGER;
            ALTER TABLE sync_binding ADD COLUMN synced_at TEXT;
            UPDATE sync_binding SET bound_profile_id = profile_id, used_to = block_end WHERE bound = 1;
            CREATE TABLE sync_self(
              id INTEGER PRIMARY KEY CHECK(id = 1),
              computer TEXT NOT NULL);
            CREATE TABLE sync_keys(
              prefix TEXT PRIMARY KEY,
              highest INTEGER NOT NULL)
            """,
            // 8: chat text to the hub (docs/SYNC.md 7.4). sync_binding.chat_text: whether the person said yes to it (ChatTextAnswer).
            // chats.sent_at: when all of a chat was last seen to be on the hub, empty while it isn't.
            """
            ALTER TABLE sync_binding ADD COLUMN chat_text TEXT;
            ALTER TABLE chats ADD COLUMN sent_at TEXT
            """,
            // 9: control from the phone (docs/SYNC.md 7.6; Store.Commands.cs). sync_binding.control: the person's yes on this PC, a new id each
            // time; empty = no. sync_computers.control: the yes a PC last told this hub of. sync_commands and sync_command_files: the hub's
            // list. args is emptied once a command has ended; live = 1 for text that is never written down; phone: which one asked. sync_command_results: what this
            // computer started, and how it ended.
            """
            ALTER TABLE sync_binding ADD COLUMN control TEXT;
            ALTER TABLE sync_computers ADD COLUMN control TEXT;
            CREATE TABLE sync_commands(
              seq INTEGER PRIMARY KEY AUTOINCREMENT,
              id TEXT NOT NULL UNIQUE,
              target TEXT NOT NULL,
              command TEXT NOT NULL,
              about TEXT,
              args TEXT,
              live INTEGER NOT NULL DEFAULT 0,
              control TEXT,
              state TEXT NOT NULL,
              message TEXT,
              created_at TEXT NOT NULL,
              expires_at TEXT NOT NULL,
              ended_at TEXT,
              phone TEXT);
            CREATE INDEX sync_commands_state ON sync_commands(state, target);
            CREATE TABLE sync_command_files(
              id TEXT PRIMARY KEY,
              command_id TEXT NOT NULL,
              name TEXT NOT NULL,
              path TEXT NOT NULL,
              size INTEGER NOT NULL,
              sha256 TEXT NOT NULL);
            CREATE TABLE sync_command_results(
              id TEXT PRIMARY KEY,
              state TEXT NOT NULL,
              message TEXT,
              at TEXT NOT NULL)
            """,
            // 10: the hub and other PCs in Windows (docs/SYNC.md 19). sync_binding.chat_others: whether the person said that this PC's chat
            // messages may go to the profile's other PCs too; empty = not asked yet. sync_computers.shares_text: that answer, as the PC last told
            // this hub. sync_computers.allowed: the person's yes on the hub that this PC may control it, a new id each time; empty = no.
            // sync_commands.pc: which PC asked, when it wasn't a phone; its control is that yes.
            """
            ALTER TABLE sync_binding ADD COLUMN chat_others TEXT;
            ALTER TABLE sync_computers ADD COLUMN shares_text INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE sync_computers ADD COLUMN allowed TEXT;
            ALTER TABLE sync_commands ADD COLUMN pc TEXT
            """,
            // 11: tasks that are to have their own worktree and don't yet: it couldn't be made, or the task was filed for later
            // (TaskLaunchQueue.OwesWorktree). Only this computer's business, so it isn't copied to a hub.
            """
            CREATE TABLE owed_worktrees(task_id INTEGER PRIMARY KEY REFERENCES tasks(id) ON DELETE CASCADE)
            """,
            // 12: which tasks a task waits for (Store.Dependencies.cs), copied to a hub as part of the task.
            """
            CREATE TABLE task_dependencies(
              task_id INTEGER NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
              depends_on INTEGER NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
              created_at TEXT NOT NULL,
              PRIMARY KEY(task_id, depends_on),
              CHECK(task_id <> depends_on));
            CREATE INDEX task_dependencies_on ON task_dependencies(depends_on)
            """
        };

        readonly string file;

        public SkreetStore(string file)
        {
            this.file = file;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            Profiles.Required();
            Db = new SqliteDb(file);
            try { Profiles.ClaimDatabase(Db, file); }   // before anything in it is changed
            catch { Db.Dispose(); throw; }
            Db.Query("PRAGMA journal_mode=WAL");
            Db.Exec("PRAGMA foreign_keys=ON");
            try { Migrate(); }
            catch { Db.Dispose(); throw; }
        }

        // file: another database (--snapshot uses a throwaway one); null = ~/.skreetos/skreetos.db.
        public static void Open(string file = null)
        {
            try
            {
                Shared = new SkreetStore(file ?? DefaultPath);
                Shared.Prune(TimeSpan.FromDays(30));
            }
            catch (ProfileException) { Shared = null; throw; }   // the other profile's, or unclear: say so
            catch { Shared = null; }   // the store is history only: never block startup on it
        }

        // Writes never break the caller: a failed history write is dropped.
        public static void Try(Action<SkreetStore> write)
        {
            var s = Shared;
            if (s == null) return;
            try { write(s); } catch { }
        }

        public int Version => Convert.ToInt32(Db.Scalar("PRAGMA user_version") ?? 0L);

        void Migrate()
        {
            int from = Version;
            // Nothing to lose yet, nothing to do, or the checked backup was made on an earlier start.
            if (from is 0 or >= SyncSchema) { MigrateTo(Migrations.Length); return; }

            string backup = null;
            bool locked = false;
            try
            {
                // One write lock from before the backup until the last step is in: nobody can save something in between that the
                // backup would miss, and a second SkreetOs waits here. All steps together or none.
                Db.InTransaction(() =>
                {
                    locked = true;
                    from = Version;
                    if (from >= SyncSchema) return 0;   // another SkreetOs just did it
                    try { backup = BackUpBeforeSync(); }
                    catch (Exception ex) when (ex is not ProfileException) { throw new NoBackupException(ex); }
                    for (int v = from; v < Migrations.Length; v++) Apply(v);
                    return 0;
                });
            }
            catch (Exception ex) when (from == SyncSchema - 1 && (ex is NoBackupException || !locked))
            {
                // Only sync needs the new version, so everything else goes on with this one.
                HeldBack = (locked ? "SkreetOs couldn't make a checked backup of its database, " : "SkreetOs's database was busy, ")
                    + "so it left the database as it was and tries again at the next start. " + ex.Message;
            }
            catch
            {
                // Rolled back: the database itself is what the backup would hold, and the next start makes another. If that
                // can't be seen for certain, the backup stays.
                if (backup != null && StillAt(from)) DeleteQuietly(backup);
                throw;
            }
            if (HeldBack != null)
                try { Event("migration.held", data: HeldBack); } catch (InvalidOperationException) { }   // still busy
        }

        sealed class NoBackupException(Exception why) : IOException("There is no checked backup: " + why.Message, why);

        bool StillAt(int version)
        {
            try { return Version == version; } catch (InvalidOperationException) { return false; }
        }

        void MigrateTo(int last)
        {
            for (int v = Version; v < last; v++)
            {
                int step = v;
                Db.InTransaction(() => { if (Version == step) Apply(step); return 0; });   // else another SkreetOs just did it
            }
        }

        // Takes the database from version v to the next. Only inside a transaction.
        void Apply(int v)
        {
            // Linux tells ~/App and ~/app apart, so two projects may differ only in case.
            var script = OperatingSystem.IsWindows() ? Migrations[v] : Migrations[v].Replace("UNIQUE COLLATE NOCASE", "UNIQUE");
            foreach (var stmt in script.Split(';'))   // so no trigger bodies here (StartTracking)
                if (stmt.Trim() != "") Db.Exec(stmt);
            Db.Exec("PRAGMA user_version=" + (v + 1));
        }

        public void Prune(TimeSpan keep)
        {
            var cutoff = SqliteDb.Iso(DateTime.UtcNow - keep);
            Db.Exec("DELETE FROM events WHERE at < ?", cutoff);
            Db.Exec("DELETE FROM runs WHERE ended_at IS NOT NULL AND ended_at < ? AND agent_id IS NULL", cutoff);
            PruneAttention(cutoff);
            PruneCommands(DateTime.UtcNow);
        }

        // ---------------- runs (one CLI turn each) and events ----------------
        public long StartRun(int pane, string provider, string sessionId) =>
            Db.Insert("INSERT INTO runs(pane, provider, session_id, state, started_at) VALUES(?,?,?,?,?)",
                      pane, provider, sessionId, RunState.Starting.ToString(), DateTime.UtcNow);

        public void UpdateRun(long run, RunState state, string sessionId = null, int? exitCode = null)
        {
            bool ended = Domain.IsTerminal(state);
            Db.Exec("UPDATE runs SET state=?, session_id=COALESCE(?, session_id), exit_code=COALESCE(?, exit_code), ended_at=CASE WHEN ? THEN ? ELSE ended_at END WHERE id=?",
                    state.ToString(), sessionId, exitCode.HasValue ? (object)(long)exitCode.Value : null, ended, DateTime.UtcNow, run);
        }

        public void SetRunPhrase(long run, string phrase) => Db.Exec("UPDATE runs SET status_phrase=? WHERE id=?", phrase, run);

        public string RunStateOf(long run) => Db.Scalar("SELECT state FROM runs WHERE id=?", run) as string;

        public void Event(string kind, long? run = null, string data = null) =>
            Db.Exec("INSERT INTO events(at, kind, run_id, data) VALUES(?,?,?,?)", DateTime.UtcNow, kind, run, data);

        // ---------------- projects and tasks ----------------
        // A project's task prefix: the first 3 letters of its folder name, in capitals (agent-dashboard -> AGE).
        public static string PrefixFor(string folder)
        {
            var name = Path.GetFileName((folder ?? "").TrimEnd('\\', '/'));
            var letters = new StringBuilder();
            foreach (var c in name) if (char.IsAsciiLetter(c)) letters.Append(char.ToUpperInvariant(c));
            var s = letters.ToString();
            return s.Length >= 2 ? s.Substring(0, Math.Min(3, s.Length)) : "TSK";
        }

        public long ProjectFor(string folder)
        {
            folder = Platform.TrimEnd(Path.GetFullPath(folder));
            return Db.InTransaction(() =>
            {
                if (Db.Scalar("SELECT id FROM projects WHERE folder=?", folder) is long id) return id;
                return Db.Insert("INSERT INTO projects(folder, name, prefix, created_at) VALUES(?,?,?,?)",
                                 folder, Path.GetFileName(folder) is var n && n != "" ? n : folder, PrefixFor(folder), DateTime.UtcNow);
            });
        }

        // Creates a task with its prefix's next key (APP-001, APP-002 …), placed after the project's last task. Keys are unique in
        // the whole database and projects can share a prefix (app, apple), so numbers are counted per prefix, not per project.
        public (long Id, string Key) CreateTask(long project, string title, string priority = "medium", string summary = null)
        {
            if (Array.IndexOf(Domain.Priorities, priority) < 0) priority = "medium";
            return Db.InTransaction(() =>
            {
                if (Db.Scalar("SELECT prefix FROM projects WHERE id=?", project) is not string prefix) throw new ArgumentException("No such project.");
                var number = NextNumber(prefix);   // Store.Numbers.cs
                var key = KeyOf(prefix, number);
                var last = Db.Scalar("SELECT MAX(order_key) FROM tasks WHERE project_id=?", project) as string;
                var now = DateTime.UtcNow;
                var id = Db.Insert("INSERT INTO tasks(project_id, key, title, summary, status, priority, order_key, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                                   project, key, Util.OneLine(title, 160), summary, TaskState.Backlog.ToString(), priority, OrderKey.Between(last, null), now, now);
                Db.Exec("UPDATE projects SET next_number=? WHERE prefix=?", number + 1, prefix);
                return (id, key);
            });
        }

        // Moves a task to a new status if the task state machine allows it. byUser: only you may reopen a closed task.
        public bool MoveTask(long task, TaskState to, bool byUser)
        {
            return Db.InTransaction(() =>
            {
                if (Db.Scalar("SELECT status FROM tasks WHERE id=?", task) is not string s || !Enum.TryParse<TaskState>(s, out var from)) return false;
                if (!Domain.CanMove(from, to, byUser)) return false;
                var now = DateTime.UtcNow;
                Db.Exec("UPDATE tasks SET status=?, updated_at=?, closed_at=? WHERE id=?",
                        to.ToString(), now, Domain.IsClosed(to) ? (object)now : null, task);
                return true;
            });
        }

        public void Dispose() => Db.Dispose();
    }
}
