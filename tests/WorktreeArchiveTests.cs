using SkreetOs;

// Worktree archives (WorktreeArchive.cs): every worktree is archived before it's removed, a failed archive blocks the
// removal, auto-clean archives and removes finished tasks' worktrees, and old archives are pruned.
// Needs git; Program.cs runs it inside its git checks, with Git.WorktreeRoot already in the scratch folder.
static class WorktreeArchiveTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Run(string temp)
    {
        var archives = Path.Combine(temp, "archives");
        var oldRoot = WorktreeArchive.Root;
        WorktreeArchive.Root = archives;
        try
        {
            var repo = Path.Combine(temp, "archive-repo");
            Directory.CreateDirectory(repo);
            Git.Run(repo, "init", "-q", "-b", "main");
            Git.Run(repo, "config", "user.name", "Test");
            Git.Run(repo, "config", "user.email", "test@localhost");
            File.WriteAllText(Path.Combine(repo, "a.txt"), "one\ntwo\n");
            Git.Run(repo, "add", "-A");
            Git.Run(repo, "commit", "-q", "-m", "start");

            ArchiveBeforeDelete(repo);
            FailedArchiveBlocksDeletion(repo, temp);
            AutoClean(repo, temp);
            Prune();
        }
        finally { WorktreeArchive.Root = oldRoot; }
    }

    // Discarding a worktree with a commit, an uncommitted edit and a new file saves all three, and they come back.
    static void ArchiveBeforeDelete(string repo)
    {
        var wt = Git.CreateWorktree(repo, "ARC-001");
        File.WriteAllText(Path.Combine(wt.Path, "a.txt"), "one\ncommitted\n");
        Check(Git.CommitAll(wt.Path, "ARC-001: committed") == null, "Commit in the worktree");
        File.WriteAllText(Path.Combine(wt.Path, "a.txt"), "one\ncommitted\nuncommitted\n");
        Directory.CreateDirectory(Path.Combine(wt.Path, "sub"));
        File.WriteAllText(Path.Combine(wt.Path, "sub", "new file.txt"), "brand new\n");

        var r = Git.RemoveWorktree(repo, wt.Path, wt.Branch, "main", deleteBranch: true, label: "ARC-001");
        Check(r.Removed && !Directory.Exists(wt.Path), "Removed after archiving: " + r.Problem);
        Check(r.Archive != null && Directory.Exists(r.Archive) && Git.IsSameOrUnder(r.Archive, WorktreeArchive.Root)
            && Path.GetFileName(r.Archive).StartsWith("ARC-001-"), "Archive under the archive folder: " + r.Archive);
        Check(!r.BranchDeleted && Git.BranchExists(repo, wt.Branch), "Unmerged branch still kept");
        Check(File.Exists(Path.Combine(r.Archive, "info.json")) && File.Exists(Path.Combine(r.Archive, "README.txt")) && File.Exists(Path.Combine(r.Archive, "status.txt")), "Archive metadata");
        Check(File.ReadAllText(Path.Combine(r.Archive, "uncommitted.patch")).Contains("+uncommitted"), "Uncommitted edit archived");
        Check(File.ReadAllText(Path.Combine(r.Archive, "untracked", "sub", "new file.txt")) == "brand new\n", "New file archived");
        var patches = Directory.GetFiles(Path.Combine(r.Archive, "commits"), "*.patch");
        Check(patches.Length == 1 && File.ReadAllText(patches[0]).Contains("+committed"), "Unmerged commit archived as a patch");
        Check(new FileInfo(Path.Combine(r.Archive, "commits.bundle")).Length > 0, "Unmerged commit archived as a bundle");
        Check(!Directory.EnumerateDirectories(WorktreeArchive.Root, "*.partial").Any(), "No partial archive left");

        // Restore it: delete the branch, get the commit back from the bundle, then the edit and the new file.
        Git.Run(repo, "branch", "-D", wt.Branch);
        var restore = Path.Combine(Path.GetDirectoryName(wt.Path), "ARC-001-restore");
        Check(Git.Run(repo, "fetch", "-q", Path.Combine(r.Archive, "commits.bundle"), "HEAD:refs/heads/restored").Ok, "Bundle fetches back");
        Check(Git.Run(repo, "worktree", "add", "-q", restore, "restored").Ok, "Worktree from the restored branch");
        Check(Git.Run(restore, "apply", "--binary", Path.Combine(r.Archive, "uncommitted.patch")).Ok, "Uncommitted patch applies");
        Check(File.ReadAllText(Path.Combine(restore, "a.txt")).Replace("\r\n", "\n") == "one\ncommitted\nuncommitted\n", "Everything is back");
        Check(Git.RemoveWorktree(repo, restore, "restored", "main", deleteBranch: false).Removed, "Clean up the restore");
        Git.Run(repo, "branch", "-D", "restored");

        // A worktree with nothing in it beyond the base still gets a (small) archive, and its merged branch goes.
        var empty = Git.CreateWorktree(repo, "ARC-002");
        var e = Git.RemoveWorktree(repo, empty.Path, empty.Branch, "main", deleteBranch: true);
        Check(e.Removed && e.BranchDeleted && e.Archive != null && !File.Exists(Path.Combine(e.Archive, "uncommitted.patch"))
            && !Directory.Exists(Path.Combine(e.Archive, "commits")), "Clean worktree: small archive, branch deleted");

        // Merge archives too (after merging, before removing).
        var m = Git.CreateWorktree(repo, "ARC-003");
        File.WriteAllText(Path.Combine(m.Path, "m.txt"), "merged\n");
        var before = WorktreeArchive.List().Count;
        var merged = Git.MergeTask(repo, m.Path, m.Branch, "main", "ARC-003: m", "Merge ARC-003", label: "ARC-003");
        Check(merged.Merged && merged.Removed && merged.Problem == null && WorktreeArchive.List().Count == before + 1
            && WorktreeArchive.List().Any(a => Path.GetFileName(a).StartsWith("ARC-003-")), "MergeTask archives before removing: " + merged.Problem);
    }

    // If the archive can't be written, nothing is removed: not the folder, not git's record of it, not the branch.
    static void FailedArchiveBlocksDeletion(string repo, string temp)
    {
        var wt = Git.CreateWorktree(repo, "ARC-010");
        File.WriteAllText(Path.Combine(wt.Path, "precious.txt"), "don't lose me\n");
        var good = WorktreeArchive.Root;
        var blocker = Path.Combine(temp, "archive-root-is-a-file");
        File.WriteAllText(blocker, "x");
        WorktreeArchive.Root = blocker;   // a file where the folder should be: CreateDirectory fails
        try
        {
            var r = Git.RemoveWorktree(repo, wt.Path, wt.Branch, "main", deleteBranch: true, label: "ARC-010");
            Check(!r.Removed && !r.BranchDeleted && r.Archive == null && r.Problem != null && r.Problem.Contains("archive") && r.Problem.Contains("Nothing was removed"),
                "Archive failure reported: " + r.Problem);
            Check(File.ReadAllText(Path.Combine(wt.Path, "precious.txt")) == "don't lose me\n" && Git.IsRegisteredWorktree(repo, wt.Path) && Git.BranchExists(repo, wt.Branch),
                "Nothing removed when archiving fails");

            // Merge: the merge happens (it loses nothing), but the worktree stays until it can be archived.
            var mainBefore = Git.Head(repo);
            var merged = Git.MergeTask(repo, wt.Path, wt.Branch, "main", "ARC-010: precious", "Merge ARC-010");
            Check(merged.Merged && !merged.Removed && merged.Problem.Contains("archive") && Directory.Exists(wt.Path) && Git.IsRegisteredWorktree(repo, wt.Path)
                && Git.BranchExists(repo, wt.Branch) && Git.Head(repo) != mainBefore, "Merge keeps the worktree when archiving fails: " + merged.Problem);
        }
        finally { WorktreeArchive.Root = good; File.Delete(blocker); }

        var retry = Git.RemoveWorktree(repo, wt.Path, wt.Branch, "main", deleteBranch: true);
        Check(retry.Removed && retry.BranchDeleted && retry.Archive != null, "Removes once archiving works: " + retry.Problem);
    }

    // Auto-clean archives and removes finished tasks' worktrees after the grace period, and leaves the rest alone.
    static void AutoClean(string repo, string temp)
    {
        using var store = new SkreetStore(Path.Combine(temp, "db-archive", "skreetos.db"));
        var project = store.ProjectFor(repo);
        TaskItem Make(string title, params TaskState[] moves)
        {
            var t = store.CreateTask(project, title);
            foreach (var s in moves) Check(store.MoveTask(t.Id, s, byUser: true), "Move " + title + " to " + s);
            var wt = Git.CreateWorktree(repo, t.Key);
            store.SetWorktree(t.Id, wt.Path, wt.Branch, wt.BaseBranch, wt.BaseCommit);
            File.WriteAllText(Path.Combine(wt.Path, "work-" + t.Key + ".txt"), title + "\n");   // uncommitted work
            return store.GetTask(t.Id);
        }
        var resolved = Make("Resolved", TaskState.InProgress, TaskState.Resolved);
        var cancelled = Make("Cancelled", TaskState.Cancelled);
        var open = Make("Still going", TaskState.InProgress);
        var busy = Make("Resolved but open in a terminal", TaskState.InProgress, TaskState.Resolved);

        var janitor = new WorktreeJanitor();
        var now = DateTime.UtcNow;
        Check(janitor.RunOnce(store, _ => false, 30, now).Count == 0 && Directory.Exists(resolved.Worktree), "Nothing cleaned within the grace period");

        var later = now + WorktreeJanitor.Grace + TimeSpan.FromMinutes(1);
        var outcomes = janitor.RunOnce(store, t => t.Id == busy.Id, 30, later);
        Check(outcomes.Select(o => o.Task.Id).OrderBy(x => x).SequenceEqual(new[] { resolved.Id, cancelled.Id }.OrderBy(x => x)) && outcomes.All(o => o.Result.Removed),
            "Resolved and cancelled cleaned: " + string.Join("; ", outcomes.Select(o => o.Task.Key + " " + o.Result.Problem)));
        foreach (var t in new[] { resolved, cancelled })
        {
            var o = outcomes.Single(x => x.Task.Id == t.Id);
            Check(!Directory.Exists(t.Worktree) && store.GetTask(t.Id).Worktree == null, t.Title + " worktree removed and cleared");
            Check(File.ReadAllText(Path.Combine(o.Result.Archive, "untracked", "work-" + t.Key + ".txt")) == t.Title + "\n", t.Title + " work archived first");
        }
        Check(Directory.Exists(open.Worktree) && store.GetTask(open.Id).Worktree != null, "Open task untouched");
        Check(Directory.Exists(busy.Worktree) && store.GetTask(busy.Id).Worktree != null, "In-use worktree untouched");

        // A failed clean (archive can't be written) isn't retried every pass, and nothing is removed.
        var good = WorktreeArchive.Root;
        var blocker = Path.Combine(temp, "archive-root-blocker");
        File.WriteAllText(blocker, "x");
        WorktreeArchive.Root = blocker;
        try
        {
            var failed = janitor.RunOnce(store, _ => false, 30, later);
            Check(failed.Count == 1 && failed[0].Task.Id == busy.Id && !failed[0].Result.Removed && Directory.Exists(busy.Worktree)
                && store.GetTask(busy.Id).Worktree != null, "Failed auto-clean removes nothing");
            Check(janitor.RunOnce(store, _ => false, 30, later.AddMinutes(15)).Count == 0, "Failed task waits before retrying");
        }
        finally { WorktreeArchive.Root = good; File.Delete(blocker); }
        var retried = janitor.RunOnce(store, _ => false, 30, later + WorktreeJanitor.RetryAfter + TimeSpan.FromMinutes(1));
        Check(retried.Count == 1 && retried[0].Result.Removed && store.GetTask(busy.Id).Worktree == null, "Retried after the wait");

        // Auto-clean prunes archives too.
        janitor.RunOnce(store, _ => false, 1, DateTime.UtcNow.AddDays(400));
        Check(WorktreeArchive.List().Count == 0, "RunOnce prunes old archives");
        Git.RemoveWorktree(repo, open.Worktree, open.Branch, "main", deleteBranch: true);
    }

    // Pruning deletes only archives past the retention period (never with 0), stale partial archives, and nothing else.
    static void Prune()
    {
        var now = DateTime.UtcNow;
        string Fake(string name, DateTime archived)
        {
            var dir = Directory.CreateDirectory(Path.Combine(WorktreeArchive.Root, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "info.json"), $"{{\"ArchivedUtc\":\"{archived:yyyy-MM-ddTHH:mm:ssZ}\"}}");
            return dir;
        }
        foreach (var leftover in WorktreeArchive.List()) Directory.Delete(leftover, true);   // the open task's archive from AutoClean
        var old = Fake("OLD-1", now.AddDays(-31));
        var recent = Fake("NEW-1", now.AddDays(-29));
        var notOurs = Directory.CreateDirectory(Path.Combine(WorktreeArchive.Root, "someone-elses-folder")).FullName;
        var stale = Directory.CreateDirectory(Path.Combine(WorktreeArchive.Root, "HALF-1.partial")).FullName;
        Directory.SetCreationTimeUtc(stale, now.AddDays(-2));
        var fresh = Directory.CreateDirectory(Path.Combine(WorktreeArchive.Root, "HALF-2.partial")).FullName;

        Check(WorktreeArchive.Prune(0, now) == 1 && Directory.Exists(old) && !Directory.Exists(stale), "Retention 0 keeps archives (but drops stale partials)");
        Check(WorktreeArchive.Prune(30, now) == 1 && !Directory.Exists(old) && Directory.Exists(recent), "Old archive pruned, recent kept");
        Check(Directory.Exists(notOurs) && Directory.Exists(fresh), "Other folders and in-progress archives untouched");
        Check(new AppConfig().Worktrees.ArchiveRetentionDays == 30 && new AppConfig().Worktrees.AutoClean, "Defaults: auto-clean on, 30 days");
        Directory.Delete(notOurs); Directory.Delete(fresh); Directory.Delete(recent, true);
    }
}
