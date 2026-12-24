using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    using Row = Dictionary<string, object>;

    // This computer's own records, read from its database for whoever keeps a copy (docs/SYNC.md 7.3). Each one is built as it is now,
    // through its SyncXxx type, which holds the allowlist and the check for keys. The database is only asked small questions: the window
    // uses the same connection, so building, filtering and git happen between them.
    internal sealed class SyncOwner(SkreetStore store, Guid owner) : ISyncSource
    {
        static readonly TimeSpan KeepLines = TimeSpan.FromDays(30), GitLimit = TimeSpan.FromSeconds(10);
        const int Page = 50, ShortText = 1000;

        public Guid Owner => owner;

        // ---------------- before anything is sent ----------------
        // Turns tracking on and brings the computer record up to date. On a background thread.
        public void Prepare(SyncComputer me)
        {
            if (!Safely(() => store.RecordsReady)) throw new SyncTroubleException("SkreetOs's database isn't ready to send records yet. SkreetOs tries to bring it up to date each time it starts.");
            Safely(() => { store.StartTracking(); return 0; });
            Safely(() =>
            {
                store.SaveSelf(SyncId.ToDatabase(owner), JsonSerializer.Serialize(me, JsonSerializerOptions.Web));
                store.PruneChanges(DateTime.UtcNow - KeepLines);
                return 0;
            });
        }

        // This computer, as the others see it.
        public static SyncComputer Describe(string version, SyncKeyBlock block) => new(Environment.MachineName, OperatingSystem.IsWindows() ? "Windows" : "Linux", version, block,
            Providers.All.Where(p => p.Availability() == null).Select(p => new SyncInstalledAgent(p.Id, p.Name)).ToArray());

        int looking;

        // Asks git in the background, one round at a time: it may take a while, and nothing waits for it. What it finds is sent as a change.
        public void LookUpRepos(CancellationToken stop)
        {
            if (Interlocked.Exchange(ref looking, 1) != 0) return;
            _ = Task.Run(() =>
            {
                try { RefreshRepos(stop); }
                catch (Exception) { }   // the next connection tries again
                finally { Volatile.Write(ref looking, 0); }
            });
        }

        // Where each project's code comes from. The answer goes through SyncText.Repo before it's stored: a remote can hold a password.
        // Nothing is read in a folder of the other profile.
        internal void RefreshRepos(CancellationToken stop = default)
        {
            foreach (var p in Safely(() => store.Db.Query("SELECT id, folder, repo FROM projects")))
            {
                stop.ThrowIfCancellationRequested();
                if (p["folder"] is not string folder) continue;
                if (Profiles.Refusal(folder) != null) { Safely(() => { store.SetRepo((long)p["id"], null); return 0; }); continue; }
                if (!Directory.Exists(folder)) continue;
                // A worktree's repository can be somewhere else.
                var home = Git.Run(folder, GitLimit, "rev-parse", "--path-format=absolute", "--git-common-dir");
                if (!home.Ok) continue;
                if (Profiles.Refusal(home.Out?.Trim()) != null) { Safely(() => { store.SetRepo((long)p["id"], null); return 0; }); continue; }
                var said = Git.Run(folder, GitLimit, "remote", "-v");
                if (!said.Ok) continue;   // no answer: what was known stays
                var remotes = Regex.Matches(said.Out ?? "", @"^([^\t\r\n]+)\t([^\r\n]*?) \(fetch\)", RegexOptions.Multiline).Select(m => (Name: m.Groups[1].Value, Url: m.Groups[2].Value)).ToList();
                var repo = SyncText.Repo(remotes.FirstOrDefault(r => r.Name == "origin").Url ?? (remotes.Count == 1 ? remotes[0].Url : null));
                if (repo != p["repo"] as string) Safely(() => { store.SetRepo((long)p["id"], repo); return 0; });
            }
        }

        // ---------------- ISyncSource ----------------
        public SyncBatch After(SyncPosition p, SyncPosition seen = null)
        {
            if (p == null) return null;
            // The lines first and then whether p is still there: lines go from the lowest up, so if it is, none after it was gone.
            var lines = Safely(() => store.ChangesAfter(p.Rev, SyncWire.MaxRecords));
            if (!Safely(() => store.HasPosition(p) && (seen == null || store.HasPosition(seen)))) return null;
            var records = new List<ISyncRecord>();
            var to = p;
            int size = 0;
            foreach (var line in lines)
            {
                if (Record(line) is ISyncRecord r)
                {
                    int more = SyncWire.Size(r);
                    if (records.Count > 0 && size + more > SyncWire.MaxBytes) break;
                    records.Add(r);
                    size += more;
                }
                to = new SyncPosition(line.Rev, line.ChangeId);
            }
            return new SyncBatch(p, to, records, Safely(store.Position));
        }

        // Null until Prepare has run.
        public SyncSnapshot Snapshot()
        {
            if (!Safely(() => store.RecordsReady && store.Tracking && store.Self() != null)) return null;
            var at = Safely(store.SnapshotPosition);
            return new SyncSnapshot(at, Parts(at), () => Safely(store.Position));
        }

        internal IEnumerable<IReadOnlyList<ISyncRecord>> Parts(SyncPosition at)
        {
            var part = new List<ISyncRecord>();
            int size = 0;
            foreach (var r in All(at))
            {
                int more = SyncWire.Size(r);
                if (part.Count == SyncWire.MaxRecords || part.Count > 0 && size + more > SyncWire.MaxBytes)
                {
                    yield return part;
                    part = new List<ISyncRecord>();
                    size = 0;
                }
                part.Add(r);
                size += more;
            }
            if (part.Count > 0) yield return part;
        }

        IEnumerable<ISyncRecord> All(SyncPosition at)
        {
            var change = SyncId.FromDatabase(at.ChangeId);
            if (Computer(at.Rev, change) is ISyncRecord me) yield return me;
            if (Usage(at.Rev, change) is ISyncRecord usage) yield return usage;
            foreach (var kind in Kinds)
                for (long last = 0; ;)
                {
                    var rows = Safely(() => store.Db.Query(kind.Sql + "x.id > ? ORDER BY x.id LIMIT ?", last, Page));
                    foreach (var row in rows)
                        if (Id(row["uid"]) is Guid uid && kind.Make(uid, owner, at.Rev, change, row) is { Deleted: false } r) yield return r;
                    if (rows.Count < Page) break;
                    last = (long)rows[^1]["id"];
                }
        }

        // What a change line stands for now. Null: nothing to send for it. That's a line that is only a place in the list, or a row that was
        // deleted after the line was read; its own line comes later.
        ISyncRecord Record(SyncChange line)
        {
            if (Id(line.Uid) is not Guid uid || Id(line.ChangeId) is not Guid change) return null;
            if (line.Type == "computer") return uid == owner ? Computer(line.Rev, change) : null;
            if (line.Type == "usage") return uid == owner ? Usage(line.Rev, change) : null;
            if (Kinds.FirstOrDefault(k => k.Type == line.Type) is not Kind kind) return null;
            if (line.Deleted) return kind.Make(uid, owner, line.Rev, change, null);
            var row = Safely(() => store.Db.Query(kind.Sql + "x.uid = ?", line.Uid)).FirstOrDefault();
            return row == null ? null : kind.Make(uid, owner, line.Rev, change, row);
        }

        ISyncRecord Computer(long rev, Guid change)
        {
            if (Safely(store.Self) is not string saved) return null;
            try { return new SyncRecord<SyncComputer>(owner, owner, rev, change, false, JsonSerializer.Deserialize<SyncComputer>(saved, JsonSerializerOptions.Web)); }
            catch (Exception ex) when (ex is JsonException or ArgumentNullException) { return null; }   // edited by hand; Prepare writes it again
        }

        // What this computer measures about usage, as last saved (SkreetStore.SaveUsage). Null before the first scan, and on a computer that measures none.
        ISyncRecord Usage(long rev, Guid change)
        {
            if (store.Usage() is not string saved) return null;
            try { return JsonSerializer.Deserialize<SyncUsage>(saved, JsonSerializerOptions.Web) is SyncUsage u ? new SyncRecord<SyncUsage>(owner, owner, rev, change, false, u) : null; }
            catch (Exception ex) when (ex is JsonException or ArgumentNullException) { return null; }
        }

        // ---------------- from rows to records ----------------
        // Sql: fixed text that names every column it takes, up to the condition. Private columns are never read. Make: a deleted record for
        // no row, and also for a row whose parent is missing, because no copy could show it.
        sealed record Kind(string Type, string Sql, Func<Guid, Guid, long, Guid, Row, ISyncRecord> Make);

        static Kind Of<T>(string sql, Func<Row, T> data) where T : SyncData => new(SyncData.Types[typeof(T)], sql + " WHERE ",
            (uid, owner, rev, change, row) => (row == null ? null : data(row)) is T d ? new SyncRecord<T>(uid, owner, rev, change, false, d) : new SyncRecord<T>(uid, owner, rev, change, true, null));

        // Parents before what belongs to them.
        static readonly Kind[] Kinds =
        {
            Of("SELECT x.id, x.uid, x.name, x.prefix, x.folder, x.repo FROM projects x",
                r => Profiles.Refusal(r["folder"] as string) == null ? new SyncProject(Short(r["name"]), Short(r["prefix"]), Short(r["folder"]), r["repo"] as string)
                    : new SyncProject(Short(r["name"]), Short(r["prefix"]), null, null)),   // a folder of the other profile: not even where it is
            Of("SELECT x.id, x.uid, p.uid AS project_uid, x.key, x.title, x.summary, x.prompt, x.status, x.priority, x.pinned, x.order_key, x.branch, x.base_branch, " +
               "x.worktree IS NOT NULL AS has_worktree, x.created_at, x.updated_at, x.closed_at, " +
               "(SELECT group_concat(o.uid) FROM task_dependencies d JOIN tasks o ON o.id = d.depends_on WHERE d.task_id = x.id) AS waits_on FROM tasks x LEFT JOIN projects p ON p.id = x.project_id",
                r => Id(r["project_uid"]) is not Guid project ? null : new SyncTask(project, Short(r["key"]), r["title"] as string,
                    Fit(r["summary"], Util.MaxText, t => SyncText.TaskText(t)), Fit(r["prompt"], Util.MaxText, t => SyncText.TaskText(t)),
                    (Enum.TryParse<TaskState>(r["status"] as string, out var status) ? status : TaskState.Backlog).ToString(), Short(r["priority"]), Yes(r["pinned"]), Short(r["order_key"]),
                    Short(r["branch"]), Short(r["base_branch"]), Yes(r["has_worktree"]), Time(r["created_at"]), Time(r["updated_at"]), Util.Date(r["closed_at"] as string),
                    (r["waits_on"] as string)?.Split(',').Order(StringComparer.Ordinal).Select(u => Id(u)).OfType<Guid>().ToArray())),
            Of("SELECT x.id, x.uid, t.uid AS task_uid, p.uid AS project_uid, x.name, x.provider, x.model, x.title, x.created_at, x.active_at, x.closed_at " +
               "FROM chats x LEFT JOIN tasks t ON t.id = x.task_id LEFT JOIN projects p ON p.id = x.project_id",
                r => new SyncChat(Short(r["name"]), Short(r["provider"]), Short(r["model"]), r["title"] as string, Id(r["task_uid"]), Id(r["project_uid"]),
                    Time(r["created_at"]), Time(r["active_at"]), Util.Date(r["closed_at"] as string))),
            Of("SELECT x.id, x.uid, t.uid AS task_uid, x.chat_uid, x.provider, x.model, x.effort, x.permission, x.title, x.activity, x.updated_at FROM agents x LEFT JOIN tasks t ON t.id = x.task_id",
                r => Id(r["task_uid"]) is not Guid task ? null : new SyncAgent(task, Id(r["chat_uid"]), Short(r["provider"]), Short(r["model"]), Short(r["effort"]), Short(r["permission"]),
                    r["title"] as string, Short(r["activity"]), Time(r["updated_at"]))),
            Of("SELECT x.id, x.uid, t.uid AS task_uid, x.fire_at, x.repeat, x.provider, x.enabled FROM schedules x LEFT JOIN tasks t ON t.id = x.task_id",
                r => Id(r["task_uid"]) is not Guid task ? null : new SyncSchedule(task, Time(r["fire_at"]), Short(r["repeat"]), Short(r["provider"]), Yes(r["enabled"]))),
            Of("SELECT x.id, x.uid, t.uid AS task_uid, x.agent, x.reason, x.text, x.created, x.resolved FROM needs_you x LEFT JOIN tasks t ON t.id = x.task_id",
                r => new SyncNeed(Id(r["task_uid"]), Short(r["agent"]), Short(r["reason"]), Fit(r["text"], Util.MaxText, t => SyncText.Clean(t)), Time(r["created"]), Util.Date(r["resolved"] as string))),
            Of("SELECT x.id, x.uid, x.role, x.text, x.at FROM orchestrator_messages x",
                r => new SyncOrchestratorMessage(Short(r["role"]), Fit(r["text"], Util.MaxText, t => SyncText.Clean(t)), Time(r["at"])))
        };

        static Guid? Id(object uid) => uid is string s && SkreetStore.IsUid(s) ? SyncId.FromDatabase(s) : null;
        static bool Yes(object v) => v is long n && n != 0;
        static DateTime Time(object v) => Util.Date(v as string) ?? default;
        static string Short(object v) => Fit(v, ShortText, t => SyncText.Clean(t));

        // Text that is too long for a message is cut after the check for keys: half a key no longer looks like one. The record's type checks it
        // once more, so text that surely stays under the limit (a mask can be longer than what it hides) isn't checked twice. One under the
        // limit, because the type takes text of exactly 20,000 for cut off and drops its last word, which could be all of it.
        static string Fit(object v, int limit, Func<string, string> clean)
        {
            if (v is not string text || text.Length <= limit / 4) return v as string;
            var safe = clean(text);
            if (safe.Length <= limit) return text.Length <= limit ? text : safe;
            int end = limit - 1;
            return safe[..(char.IsHighSurrogate(safe[end - 1]) ? end - 1 : end)];
        }

        // The database's own errors, such as another program holding it, pass by themselves. The details stay in the inner exception.
        static T Safely<T>(Func<T> ask)
        {
            try { return ask(); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException and not SyncTroubleException) { throw new SyncTroubleException("SkreetOs's database didn't answer. SkreetOs tries again.", ex); }
        }
    }
}
