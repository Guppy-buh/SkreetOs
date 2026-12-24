using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SkreetOs
{
    // A task has its own worktree on record, but its folder isn't there. The message is for the person.
    public sealed class WorktreeMissingException : InvalidOperationException
    {
        public WorktreeMissingException(string message) : base(message) { }
    }

    // Keeps agents out of your real checkout (both hosts use it). A task whose worktree folder is gone starts nothing until you
    // restore it or choose the project folder; and which new tasks get a worktree of their own.
    internal static class TaskWorktrees
    {
        // ---------------- a worktree that's gone ----------------
        public static bool IsMissing(TaskItem t) => !string.IsNullOrEmpty(t?.Worktree) && !Directory.Exists(t.Worktree);

        // Why no agent may work on it now, or null. No path in it: it also goes to the phone.
        public static string Problem(TaskItem t) => !IsMissing(t) ? null
            : $"{t.Key}'s own worktree folder is missing, so no agent works on it: it would change your real project folder. Open {t.Key} to restore the worktree from its archive, if there is one, or to choose the project folder.";

        // folder: where its chat works. One left in the project folder doesn't go on there once the task has its worktree (back).
        public static string Problem(long? task, string folder = null)
        {
            string problem = null;
            if (task is not long id || SkreetStore.Shared == null) return null;
            bool read = false;
            SkreetStore.Try(s => { var t = s.GetTask(id); problem = Problem(t) ?? Astray(t, folder); read = true; });
            return read ? problem : "SkreetOs couldn't check this task's worktree, because its database is busy. Try again in a moment.";
        }

        // For a schedule on a task whose worktree was asked for and isn't there yet (TaskLaunchQueue.OwesWorktree).
        public static string NotMade(TaskItem t) => $"{t.Key}'s own worktree couldn't be made yet, so no agent was started in your project folder. Start an agent on {t.Key} to try again.";

        static string Astray(TaskItem t, string folder) =>
            string.IsNullOrEmpty(t?.Worktree) || string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(t.ProjectFolder) || Git.IsSameOrUnder(folder, t.Worktree) || !Git.IsSameOrUnder(folder, t.ProjectFolder) ? null
            : $"This chat works in the project folder, but {t.Key} has its own worktree. Start a new agent on {t.Key} to go on there.";

        // Its archived work, if the worktree is gone and there's an archive to restore. Reads the disk.
        public static WorktreeArchive.Summary ArchiveFor(TaskItem t) => IsMissing(t) ? WorktreeArchive.Find(t.Key, t.ProjectFolder) : null;

        // You chose the project folder: the missing worktree goes off the task. Its branch and archive stay. False if there was nothing
        // to give up: the folder is back, or it was restored meanwhile.
        public static bool UseProjectFolder(SkreetStore store, long task) =>
            store.GetTask(task) is TaskItem t && IsMissing(t) && store.SwapWorktree(task, t.Worktree, null, null, null, null);

        // A pane's or chat's saved folder counts even when it's gone, if it was a task's worktree: then nothing is sent, instead of
        // the chat carrying on in whatever folder comes next.
        public static bool KeepsFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            try { return Directory.Exists(folder) || Git.IsSameOrUnder(folder, Git.WorktreeRoot); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
        }

        // ---------------- a new task ----------------
        // The repository to branch from, or why the folder can't have a worktree (then Repo is null). Runs git: not on the UI thread.
        public static (string Repo, string Problem) Look(string folder)
        {
            if (!Git.Available) return (null, "Git isn't installed, so tasks can't have worktrees.");
            if (!Directory.Exists(folder ?? "")) return (null, "That folder doesn't exist.");
            var repo = Git.RepoRoot(folder);
            if (repo == null) return (null, InGit(folder) ? GitFailed : "That folder isn't in a git repository, so it can't have a worktree.");
            int head = Git.Run(repo, "rev-parse", "--verify", "--quiet", "HEAD").Code;
            if (head < 0) return (null, GitFailed);   // it took too long or didn't start
            if (head != 0) return (null, "That repository has no commits yet, so it can't have a worktree.");
            // A folder git ignores or doesn't know yet wouldn't be in the worktree, and the agent would find none of its files.
            var has = Git.InLastCommit(folder);
            if (has == null) return (null, GitFailed);
            if (has == false) return (null, "That folder isn't in its repository's last commit, so a worktree wouldn't have its files.");
            return (repo, null);
        }

        // Git didn't answer (too slow, or it doesn't trust the folder's owner), which isn't the same as no repository: an agent that was
        // meant to have a worktree isn't sent to the project folder for it.
        const string GitFailed = "Git couldn't read that folder's repository, so it can't have a worktree now. Run git status there to see why.";
        public static bool Unsure(string problem) => problem == GitFailed;

        static bool InGit(string folder)
        {
            for (var d = new DirectoryInfo(folder); d != null; d = d.Parent)
                if (Path.Exists(Path.Combine(d.FullName, ".git"))) return true;
            return false;
        }

        // What an orchestrator's create_task gets. asked: its worktree field. Refused: it was asked for and can't be made.
        public sealed record Choice(bool Own, string Note, string Refused);

        public static Choice ForOrchestrator(bool? asked, string folder)
        {
            if (asked == false) return new(false, " · in the shared project folder", null);
            var problem = Look(folder).Problem;
            if (problem == null) return new(true, " · in its own worktree", null);
            return asked == true || Unsure(problem) ? new(false, null, problem) : new(false, " · in the project folder: " + problem.TrimEnd('.'), null);
        }

        // The project a folder belongs to when it's a task's worktree (or in one): a new task there would branch from unmerged work and
        // be filed under a project of its own.
        public static string ProjectOf(string folder, IEnumerable<TaskItem> tasks) =>
            tasks.FirstOrDefault(t => t.ProjectFolder != null && !string.IsNullOrEmpty(t.Worktree) && Git.IsSameOrUnder(folder, t.Worktree))?.ProjectFolder ?? folder;
    }
}
