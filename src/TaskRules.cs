using System.IO;
using System.Linq;

namespace SkreetOs
{
    // Small task rules both front ends use: the Windows app (MainWindow.*.cs) and the Linux one (linux/app/WebHost.cs).
    internal static class TaskRules
    {
        public static string StatusName(TaskState s) => s switch
        {
            TaskState.InProgress => "In progress",
            TaskState.Qa => "QA",
            _ => s.ToString()
        };

        public static TaskState? ParseState(string s) => s?.Trim().ToLowerInvariant().Replace(" ", "_").Replace("-", "_") switch
        {
            "backlog" => TaskState.Backlog,
            "in_progress" or "inprogress" or "doing" => TaskState.InProgress,
            "qa" or "review" => TaskState.Qa,
            "resolved" or "done" => TaskState.Resolved,
            "cancelled" or "canceled" => TaskState.Cancelled,
            _ => null
        };

        public static string NormalPriority(string p) =>
            Domain.Priorities.Contains(p?.Trim().ToLowerInvariant()) ? p.Trim().ToLowerInvariant() : null;

        // Where a task's agent works: the matching folder inside its worktree (the project may be a subfolder of the
        // repository), else the project folder itself.
        public static string AgentFolder(TaskItem t)
        {
            if (!Directory.Exists(t.Worktree ?? "")) return t.ProjectFolder;
            var root = Git.RepoRoot(t.ProjectFolder);
            if (root == null) return t.Worktree;
            var rel = Path.GetRelativePath(root, t.ProjectFolder);
            var inside = rel == "." ? t.Worktree : Path.Combine(t.Worktree, rel);
            return Directory.Exists(inside) ? inside : t.Worktree;
        }

        // The key goes first so a follow-up that names it ("AGE-012: also add tests") finds the task again.
        public static string TaskPrompt(TaskItem t, string prompt) =>
            $"Task {t.Key} (tracked in SkreetOs's task queue).\n\n{(string.IsNullOrWhiteSpace(prompt) ? t.Title : prompt.Trim())}";
    }
}
