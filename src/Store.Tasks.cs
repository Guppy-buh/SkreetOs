using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // One task in the queue, with the agents working on it (rows from Store.cs's tasks/projects/agents tables).
    public sealed class TaskItem
    {
        public long Id { get; init; }
        public long ProjectId { get; init; }
        public string Uid { get; init; }              // its lasting id, once this computer is paired (Store.Sync.cs)
        public string Key { get; init; }              // "AGE-012"
        public string Title { get; init; }
        public string Summary { get; init; }
        public string Prompt { get; init; }
        public TaskState Status { get; init; }
        public string Priority { get; init; }         // critical · high · medium · low
        public bool Pinned { get; init; }
        public string OrderKey { get; init; }
        public DateTime CreatedUtc { get; init; }
        public DateTime UpdatedUtc { get; init; }
        public DateTime? ClosedUtc { get; init; }
        public string ProjectName { get; init; }
        public string ProjectFolder { get; init; }
        public string Worktree { get; init; }         // its own git worktree folder (Git.cs), or null: it works in ProjectFolder
        public string Branch { get; init; }           // "skreetos/AGE-012"
        public string BaseBranch { get; init; }       // the branch it came from and merges back into
        public string BaseCommit { get; init; }       // the commit it came from: Review diffs against this
        public string WorkFolder => string.IsNullOrEmpty(Worktree) ? ProjectFolder : Worktree;   // may be gone (TaskWorktrees.cs): never the project folder instead
        public List<AgentItem> Agents { get; init; } = new();
        public ScheduleItem NextSchedule { get; set; }
        public List<TaskLink> WaitsOn { get; init; } = new();   // every task it depends on, also resolved ones (TaskDependencies.cs)
        public bool IsClosed => Domain.IsClosed(Status);
    }

    public sealed class AgentItem
    {
        public long Id { get; init; }
        public long TaskId { get; init; }
        public string Provider { get; init; }
        public string SessionId { get; init; }
        public string Title { get; init; }
        public string Model { get; init; }
        public string Effort { get; init; }
        public string Permission { get; init; }
        public string Folder { get; init; }
        public string Activity { get; init; }         // the helper model's latest status phrase
        public DateTime UpdatedUtc { get; init; }
    }

    public sealed class ScheduleItem
    {
        public long Id { get; init; }
        public long TaskId { get; init; }
        public DateTime FireUtc { get; init; }
        public string Repeat { get; init; }           // none · hourly · daily · weekdays · weekly
        public string Provider { get; init; }
        public string Model { get; init; }
        public string Effort { get; init; }
        public string Permission { get; init; }
    }

    // How a task was before it was completed or cancelled (SkreetStore.CloseTask), for Undo.
    public sealed record TaskUndo(long TaskId, string Key, string Title, TaskState From, TaskState To, string ClosedAt, string UpdatedAt, List<long> Schedules);

    public sealed partial class SkreetStore
    {
        public static readonly string[] Repeats = { "none", "hourly", "daily", "weekdays", "weekly" };

        static DateTime Utc(object v) =>
            v is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : DateTime.MinValue;
        static DateTime? UtcOrNull(object v) => v is string ? Utc(v) : null;

        // Open tasks (or, with closed: true, resolved and cancelled ones), each with its agents and next scheduled launch.
        public List<TaskItem> ListTasks(bool closed)
        {
            var tasks = Load("t.status " + (closed ? "IN ('Resolved','Cancelled') ORDER BY t.closed_at DESC LIMIT 200" : "NOT IN ('Resolved','Cancelled')"));
            return closed ? tasks : Focus(tasks);
        }

        // where: fixed SQL from this file only; values go in args.
        List<TaskItem> Load(string where, params object[] args)
        {
            var rows = Db.Query(
                "SELECT t.*, p.name AS project_name, p.folder AS project_folder FROM tasks t JOIN projects p ON p.id = t.project_id WHERE " + where, args);
            var tasks = rows.Select(r => new TaskItem
            {
                Id = (long)r["id"], ProjectId = (long)r["project_id"], Uid = r.GetValueOrDefault("uid") as string, Key = (string)r["key"], Title = (string)r["title"],
                Summary = r["summary"] as string, Prompt = r["prompt"] as string,
                Status = Enum.TryParse<TaskState>(r["status"] as string, out var st) ? st : TaskState.Backlog,
                Priority = r["priority"] as string ?? "medium", Pinned = (long)r["pinned"] != 0, OrderKey = (string)r["order_key"],
                CreatedUtc = Utc(r["created_at"]), UpdatedUtc = Utc(r["updated_at"]), ClosedUtc = UtcOrNull(r["closed_at"]),
                ProjectName = (string)r["project_name"], ProjectFolder = (string)r["project_folder"],
                Worktree = r["worktree"] as string, Branch = r["branch"] as string, BaseBranch = r["base_branch"] as string, BaseCommit = r["base_commit"] as string
            }).ToList();
            if (tasks.Count == 0) return tasks;
            var byId = tasks.ToDictionary(t => t.Id);
            var ids = string.Join(",", tasks.Select(t => t.Id));   // integers from the database, not user text
            foreach (var r in Db.Query($"SELECT * FROM agents WHERE task_id IN ({ids}) ORDER BY id"))
                if (byId.TryGetValue((long)r["task_id"], out var t)) t.Agents.Add(Agent(r));
            foreach (var r in Db.Query($"SELECT * FROM schedules WHERE enabled = 1 AND task_id IN ({ids}) ORDER BY fire_at"))
                if (byId.TryGetValue((long)r["task_id"], out var t) && t.NextSchedule == null) t.NextSchedule = Schedule(r);
            LoadDependencies(byId, ids);
            return tasks;
        }

        // Today's focus order: pinned first, then by priority, then queue order.
        public static List<TaskItem> Focus(IEnumerable<TaskItem> tasks) =>
            tasks.OrderByDescending(t => t.Pinned).ThenBy(t => PriorityRank(t.Priority)).ThenBy(t => t.OrderKey, StringComparer.Ordinal).ToList();

        public static int PriorityRank(string p) => Array.IndexOf(Domain.Priorities, p) is var i && i >= 0 ? i : 2;

        static AgentItem Agent(Dictionary<string, object> r) => new AgentItem
        {
            Id = (long)r["id"], TaskId = (long)r["task_id"], Provider = (string)r["provider"], SessionId = r["provider_session_id"] as string,
            Title = r["title"] as string, Model = r["model"] as string, Effort = r["effort"] as string, Permission = r["permission"] as string,
            Folder = r["folder"] as string, Activity = r["activity"] as string, UpdatedUtc = Utc(r["updated_at"])
        };

        static ScheduleItem Schedule(Dictionary<string, object> r) => new ScheduleItem
        {
            Id = (long)r["id"], TaskId = (long)r["task_id"], FireUtc = Utc(r["fire_at"]), Repeat = (string)r["repeat"],
            Provider = (string)r["provider"], Model = r["model"] as string, Effort = r["effort"] as string, Permission = r["permission"] as string
        };

        public TaskItem GetTask(long id) => Load("t.id = ?", id).FirstOrDefault();

        public (int Open, int Agents) Counts()
        {
            var open = Convert.ToInt32(Db.Scalar("SELECT COUNT(*) FROM tasks WHERE status NOT IN ('Resolved','Cancelled')") ?? 0L);
            var agents = Convert.ToInt32(Db.Scalar("SELECT COUNT(*) FROM agents a JOIN tasks t ON t.id = a.task_id WHERE t.status NOT IN ('Resolved','Cancelled')") ?? 0L);
            return (open, agents);
        }

        public void SetPrompt(long task, string prompt) =>
            Db.Exec("UPDATE tasks SET prompt=?, updated_at=? WHERE id=?", prompt, DateTime.UtcNow, task);

        public void Rename(long task, string title, string summary = null) =>
            Db.Exec("UPDATE tasks SET title=?, summary=COALESCE(?, summary), updated_at=? WHERE id=?", Util.OneLine(title, 160), summary, DateTime.UtcNow, task);

        public void SetPriority(long task, string priority)
        {
            if (Array.IndexOf(Domain.Priorities, priority) < 0) return;
            Db.Exec("UPDATE tasks SET priority=?, updated_at=? WHERE id=?", priority, DateTime.UtcNow, task);
        }

        public void SetPinned(long task, bool pinned) =>
            Db.Exec("UPDATE tasks SET pinned=?, updated_at=? WHERE id=?", pinned, DateTime.UtcNow, task);

        // Drops a task between two others (their order keys; null = the start or end of the list).
        public string Reorder(long task, string before, string after)
        {
            if (before != null && after != null && string.CompareOrdinal(before, after) > 0) (before, after) = (after, before);
            if (before != null && before == after) after = null;
            var key = SkreetOs.OrderKey.Between(before, after);
            Db.Exec("UPDATE tasks SET order_key=?, updated_at=? WHERE id=?", key, DateTime.UtcNow, task);
            return key;
        }

        // ---------------- git worktrees (Git.cs) ----------------
        public void SetWorktree(long task, string worktree, string branch, string baseBranch, string baseCommit) =>
            Db.Exec("UPDATE tasks SET worktree=?, branch=?, base_branch=?, base_commit=?, updated_at=? WHERE id=?",
                    worktree, branch, baseBranch, baseCommit, DateTime.UtcNow, task);

        public void ClearWorktree(long task) => SetWorktree(task, null, null, null, null);

        // For a restored worktree: false (and nothing changed) if the task has one already.
        public bool SetWorktreeIfNone(long task, string worktree, string branch, string baseBranch, string baseCommit) =>
            SwapWorktree(task, null, worktree, branch, baseBranch, baseCommit);

        // After removing this one: a worktree restored or made meanwhile stays on the task.
        public bool ClearWorktree(long task, string was) => SwapWorktree(task, was, null, null, null, null);

        // Only if its worktree is still this one (null = none).
        public bool SwapWorktree(long task, string was, string worktree, string branch, string baseBranch, string baseCommit) =>
            Db.Exec("UPDATE tasks SET worktree=?, branch=?, base_branch=?, base_commit=?, updated_at=? WHERE id=? AND worktree IS ?",
                    worktree, branch, baseBranch, baseCommit, DateTime.UtcNow, task, was) > 0;

        // Whether its agent has to get a worktree first (TaskLaunchQueue.cs). Once it has one, it isn't owed any more.
        public bool OwesWorktree(long task) =>
            Db.Scalar("SELECT 1 FROM owed_worktrees o JOIN tasks t ON t.id = o.task_id WHERE o.task_id=? AND t.worktree IS NULL", task) != null;

        public void OweWorktree(long task, bool owed) =>
            Db.Exec(owed ? "INSERT OR IGNORE INTO owed_worktrees(task_id) VALUES(?)" : "DELETE FROM owed_worktrees WHERE task_id=?", task);

        // Tasks with a worktree, open ones first (the Review page's list).
        public List<TaskItem> TasksWithWorktrees() =>
            Load("t.worktree IS NOT NULL ORDER BY (t.status IN ('Resolved','Cancelled')), t.updated_at DESC LIMIT 100");

        // ---------------- completing, with a way back ----------------
        // Closes a task (Resolved or Cancelled), remembering how it was. Null if it can't go there from where it is.
        public TaskUndo CloseTask(long task, TaskState to, bool byUser) =>
            Db.InTransaction(() =>
            {
                var row = Db.Query("SELECT key, title, status, updated_at FROM tasks WHERE id=?", task).FirstOrDefault();
                if (row == null || !Enum.TryParse<TaskState>(row["status"] as string, out var from)) return null;
                if (!Domain.IsClosed(to) || Domain.IsClosed(from) || !Domain.CanMove(from, to, byUser)) return null;
                // Schedules on closed tasks are switched off (ClaimDue), so undoing has to know which were on.
                var schedules = Db.Query("SELECT id FROM schedules WHERE enabled = 1 AND task_id=?", task).Select(r => (long)r["id"]).ToList();
                var now = DateTime.UtcNow;
                Db.Exec("UPDATE tasks SET status=?, updated_at=?, closed_at=? WHERE id=?", to.ToString(), now, now, task);
                return new TaskUndo(task, (string)row["key"], (string)row["title"], from, to, SqliteDb.Iso(now), row["updated_at"] as string, schedules);
            });

        // Puts a task back as it was before CloseTask. False if it has been moved since: that move wins.
        public bool UndoClose(TaskUndo u) =>
            Db.InTransaction(() =>
            {
                if (Db.Exec("UPDATE tasks SET status=?, updated_at=?, closed_at=NULL WHERE id=? AND status=? AND closed_at=?",
                            u.From.ToString(), u.UpdatedAt, u.TaskId, u.To.ToString(), u.ClosedAt) == 0) return false;
                foreach (var id in u.Schedules) Db.Exec("UPDATE schedules SET enabled=1 WHERE id=?", id);
                return true;
            });

        // ---------------- agents on tasks ----------------
        public long AddAgent(long task, string provider, string model, string effort, string permission, string folder, string title = null)
        {
            var now = DateTime.UtcNow;
            return Db.Insert("INSERT INTO agents(task_id, provider, model, effort, permission, folder, title, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                             task, provider, model, effort, permission, folder, title, now, now);
        }

        public void UpdateAgent(long agent, string sessionId = null, string activity = null, string model = null) =>
            Db.Exec("UPDATE agents SET provider_session_id=COALESCE(?, provider_session_id), activity=COALESCE(?, activity), model=COALESCE(?, model), updated_at=? WHERE id=?",
                    sessionId, activity, model, DateTime.UtcNow, agent);

        public long? TaskOfAgent(long agent) => Db.Scalar("SELECT task_id FROM agents WHERE id=?", agent) as long?;

        // ---------------- schedules ----------------
        public long AddSchedule(long task, DateTime fireUtc, string repeat, string provider, string model, string effort, string permission)
        {
            if (Array.IndexOf(Repeats, repeat) < 0) repeat = "none";
            return Db.Insert("INSERT INTO schedules(task_id, fire_at, repeat, provider, model, effort, permission, created_at) VALUES(?,?,?,?,?,?,?,?)",
                             task, fireUtc, repeat, provider, model, effort, permission, DateTime.UtcNow);
        }

        public void CancelSchedules(long task) => Db.Exec("UPDATE schedules SET enabled=0 WHERE task_id=?", task);

        public DateTime? NextFire() => UtcOrNull(Db.Scalar("SELECT MIN(fire_at) FROM schedules WHERE enabled = 1"));

        // Claims every schedule that is due, in one transaction, before anything is launched: a one-off is switched
        // off, a repeating one moves to its next time (missed runs are skipped, so it fires once, not once per miss).
        public List<ScheduleItem> ClaimDue(DateTime nowUtc)
        {
            return Db.InTransaction(() =>
            {
                // Schedules on closed tasks never fire.
                Db.Exec("UPDATE schedules SET enabled=0 WHERE enabled = 1 AND task_id IN (SELECT id FROM tasks WHERE status IN ('Resolved','Cancelled'))");
                var due = Db.Query("SELECT * FROM schedules WHERE enabled = 1 AND fire_at <= ?", SqliteDb.Iso(nowUtc)).Select(Schedule).ToList();
                foreach (var s in due)
                {
                    if (s.Repeat == "none") Db.Exec("UPDATE schedules SET enabled=0, last_fired_at=? WHERE id=?", nowUtc, s.Id);
                    else Db.Exec("UPDATE schedules SET fire_at=?, last_fired_at=? WHERE id=?", NextAfter(s.FireUtc, s.Repeat, nowUtc), nowUtc, s.Id);
                }
                return due;
            });
        }

        // The next time after now for a repeating schedule, keeping its local time of day.
        public static DateTime NextAfter(DateTime fireUtc, string repeat, DateTime nowUtc)
        {
            var t = fireUtc.ToLocalTime();
            var now = nowUtc.ToLocalTime();
            for (int guard = 0; guard < 100_000 && t <= now; guard++)
            {
                t = repeat switch
                {
                    "hourly" => t.AddHours(1),
                    "weekly" => t.AddDays(7),
                    "weekdays" => t.AddDays(t.DayOfWeek == DayOfWeek.Friday ? 3 : t.DayOfWeek == DayOfWeek.Saturday ? 2 : 1),
                    _ => t.AddDays(1)
                };
            }
            return t.ToUniversalTime();
        }

        // ---------------- prompt routing ----------------
        static readonly Regex TaskKey = new(@"\b([A-Z]{2,5}-\d{3,})\b", RegexOptions.Compiled);

        // An open task named in a prompt ("Continue AGE-012 …"), or null.
        public TaskItem TaskNamedIn(string prompt)
        {
            foreach (Match m in TaskKey.Matches(prompt ?? ""))
            {
                var row = Db.Query("SELECT id FROM tasks WHERE key=? AND status NOT IN ('Resolved','Cancelled')", m.Groups[1].Value);
                if (row.Count > 0) return GetTask((long)row[0]["id"]);
            }
            return null;
        }
    }
}
