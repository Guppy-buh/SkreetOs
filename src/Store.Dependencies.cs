using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // A task that another one waits for, as it is now.
    public sealed record TaskLink(long Id, string Key, string Title, TaskState Status)
    {
        internal static TaskLink Of(TaskItem t) => new(t.Id, t.Key, t.Title, t.Status);
    }

    // Which tasks a task waits for (migration 12 in Store.cs). What that means is in TaskDependencies.cs.
    public sealed partial class SkreetStore
    {
        // A database that was left on its old version (HeldBack) has no table for them: then no task waits for anything.
        const int DependenciesSchema = 12;
        const int MostDependencies = 50;

        void LoadDependencies(Dictionary<long, TaskItem> tasks, string ids)
        {
            if (Version < DependenciesSchema) return;
            // The tasks waited for come from the database, not from the list: that leaves old closed ones out.
            foreach (var r in Db.Query($"SELECT d.task_id, t.id, t.key, t.title, t.status FROM task_dependencies d JOIN tasks t ON t.id = d.depends_on WHERE d.task_id IN ({ids}) ORDER BY t.id"))
                if (tasks.TryGetValue((long)r["task_id"], out var t))
                    t.WaitsOn.Add(new TaskLink((long)r["id"], (string)r["key"], (string)r["title"], Enum.TryParse<TaskState>(r["status"] as string, out var s) ? s : TaskState.Backlog));
        }

        // Makes `on` everything the task waits for; none = nothing. All or nothing: returns null when it's saved, else why nothing was.
        public string SetDependencies(long task, IReadOnlyCollection<long> on)
        {
            if (Version < DependenciesSchema) return "SkreetOs's database is still on an older version, so tasks can't wait on each other yet." + (HeldBack == null ? "" : " " + HeldBack);
            return Db.InTransaction(() =>
            {
                if (Named(task) is not var (key, project)) return "That task isn't in the database any more.";
                if (on.Distinct().Count() != on.Count) return "The same task is in the list twice.";
                if (on.Count > MostDependencies) return $"A task can wait on at most {MostDependencies} others.";
                foreach (var id in on)
                {
                    if (id == task) return $"{key} can't wait on itself.";
                    if (Named(id) is not var (other, its)) return $"One of the tasks {key} should wait on isn't in the database any more.";
                    if (its != project) return $"{other} is in another project. A task can only wait on tasks in its own.";
                    // UNION, not UNION ALL: it ends also if there were a loop already.
                    if (Db.Scalar("WITH RECURSIVE w(id) AS (SELECT ?1 UNION SELECT d.depends_on FROM task_dependencies d JOIN w ON d.task_id = w.id) SELECT 1 FROM w WHERE id = ?2", id, task) != null)
                        return $"{other} already waits on {key}, itself or through other tasks, so neither could ever start.";
                }
                var now = Db.Query("SELECT depends_on FROM task_dependencies WHERE task_id=?", task).Select(r => (long)r["depends_on"]).ToHashSet();
                if (now.SetEquals(on)) return null;
                foreach (var gone in now.Except(on)) Db.Exec("DELETE FROM task_dependencies WHERE task_id=? AND depends_on=?", task, gone);
                foreach (var added in on.Where(id => !now.Contains(id))) Db.Exec("INSERT INTO task_dependencies(task_id, depends_on, created_at) VALUES(?,?,?)", task, added, DateTime.UtcNow);
                Db.Exec("UPDATE tasks SET updated_at=? WHERE id=?", DateTime.UtcNow, task);
                return null;
            });
        }

        (string Key, long Project)? Named(long task) =>
            Db.Query("SELECT key, project_id FROM tasks WHERE id=?", task).Select(r => ((string, long)?)((string)r["key"], (long)r["project_id"])).FirstOrDefault();

        // The open tasks of the project in that folder. Unlike ProjectFor it only looks: a folder without a project has none.
        internal List<TaskItem> OpenTasksIn(string folder)
        {
            try { folder = Platform.TrimEnd(System.IO.Path.GetFullPath(folder)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.IOException) { return new(); }   // half typed
            return Focus(Load("p.folder = ? AND t.status NOT IN ('Resolved','Cancelled')", folder));
        }
    }
}
