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

        // Runs body inside one transaction; rolls back if it throws.
        public T InTransaction<T>(Func<T> body)
        {
            lock (gate)
            {
                Exec("BEGIN IMMEDIATE");
                try { var r = body(); Exec("COMMIT"); return r; }
                catch { try { Exec("ROLLBACK"); } catch { } throw; }
            }
        }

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
    // No agent prompt text is stored here (the orchestrator chat in Store.Attention.cs is the one conversation kept).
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
            """
        };

        public SkreetStore(string file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            Profiles.Required();
            Db = new SqliteDb(file);
            try { Profiles.ClaimDatabase(Db, file); }   // before anything in it is changed
            catch { Db.Dispose(); throw; }
            Db.Query("PRAGMA journal_mode=WAL");
            Db.Exec("PRAGMA foreign_keys=ON");
            Migrate();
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
            for (int v = Version; v < Migrations.Length; v++)
            {
                var target = v + 1;
                // Linux tells ~/App and ~/app apart, so two projects may differ only in case.
                var script = OperatingSystem.IsWindows() ? Migrations[v] : Migrations[v].Replace("UNIQUE COLLATE NOCASE", "UNIQUE");
                Db.InTransaction(() =>
                {
                    foreach (var stmt in script.Split(';'))
                        if (stmt.Trim() != "") Db.Exec(stmt);
                    Db.Exec("PRAGMA user_version=" + target);
                    return 0;
                });
            }
        }

        public void Prune(TimeSpan keep)
        {
            var cutoff = SqliteDb.Iso(DateTime.UtcNow - keep);
            Db.Exec("DELETE FROM events WHERE at < ?", cutoff);
            Db.Exec("DELETE FROM runs WHERE ended_at IS NOT NULL AND ended_at < ? AND agent_id IS NULL", cutoff);
            PruneAttention(cutoff);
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

        // Creates a task with the project's next key (APP-001, APP-002 …), placed after the project's last task.
        public (long Id, string Key) CreateTask(long project, string title, string priority = "medium", string summary = null)
        {
            if (Array.IndexOf(Domain.Priorities, priority) < 0) priority = "medium";
            return Db.InTransaction(() =>
            {
                var row = Db.Query("SELECT prefix, next_number FROM projects WHERE id=?", project);
                if (row.Count == 0) throw new ArgumentException("No such project.");
                var number = (long)row[0]["next_number"];
                var key = $"{row[0]["prefix"]}-{number:000}";
                var last = Db.Scalar("SELECT MAX(order_key) FROM tasks WHERE project_id=?", project) as string;
                var now = DateTime.UtcNow;
                var id = Db.Insert("INSERT INTO tasks(project_id, key, title, summary, status, priority, order_key, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                                   project, key, Util.OneLine(title, 160), summary, TaskState.Backlog.ToString(), priority, OrderKey.Between(last, null), now, now);
                Db.Exec("UPDATE projects SET next_number=? WHERE id=?", number + 1, project);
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
