using SkreetOs;

// Restoring archived worktrees (WorktreeRestore.cs), Undo after completing (Store.Tasks.cs) and the task cleaner's
// rules (TaskCleaner.cs), against real git repositories in the scratch folder. Run alone with --worktree-restore.
static class WorktreeRestoreTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static readonly byte[] Binary = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();

    public static void Run(string temp)
    {
        var (oldRoot, oldTrees) = (WorktreeArchive.Root, Git.WorktreeRoot);
        try
        {
            foreach (var crlf in new[] { "false", "true" })   // Git for Windows turns autocrlf on
            {
                WorktreeArchive.Root = Path.Combine(temp, "restore-archives-" + crlf);
                Git.WorktreeRoot = Path.Combine(temp, "restore-trees-" + crlf);
                RoundTrip(MakeRepo(temp, "restore-" + crlf, crlf));
            }
            var repo = MakeRepo(temp, "restore-more", "false");
            NeverOverwrites(repo);
            FailsHalfway(repo, temp);
            DamagedArchives(repo);
            HalfDoneRemoval(repo);
            NestedRepository(repo);
            StagedOnly(repo);
            NotOurs(repo, temp);
            Offers(repo, temp);
            using var store = new SkreetStore(Path.Combine(temp, "db-restore", "skreetos.db"));
            Undo(store, repo);
            CleanerRules();
            CleanerLooks(repo);
        }
        finally { (WorktreeArchive.Root, Git.WorktreeRoot) = (oldRoot, oldTrees); }
    }

    static string MakeRepo(string temp, string name, string autocrlf)
    {
        var repo = Directory.CreateDirectory(Path.Combine(temp, name)).FullName;
        Git.Run(repo, "init", "-q", "-b", "main");
        // diff.noprefix and apply.whitespace: settings people have that would spoil a patch made or applied with defaults.
        foreach (var (k, v) in new[] { ("user.name", "Test"), ("user.email", "test@localhost"), ("core.autocrlf", autocrlf), ("gc.auto", "0"), ("apply.whitespace", "fix"), ("diff.noprefix", "true") })
            Git.Run(repo, "config", k, v);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\ntwo\n");
        File.WriteAllText(Path.Combine(repo, "gone.txt"), "delete me\n");
        File.WriteAllBytes(Path.Combine(repo, "pic.bin"), Binary);
        Git.Run(repo, "add", "-A");
        Check(Git.Run(repo, "commit", "-q", "-m", "start").Ok, "Start commit");
        return repo;
    }

    // Two commits, then every kind of uncommitted change.
    static (string Path, string Branch, string BaseBranch, string BaseCommit) Work(string repo, string key)
    {
        var wt = Git.CreateWorktree(repo, key);
        File.WriteAllText(Path.Combine(wt.Path, "a.txt"), "one\nfirst\n");
        Check(Git.CommitAll(wt.Path, key + ": first") == null, "First commit");
        File.WriteAllText(Path.Combine(wt.Path, "second.txt"), key + "\n");
        Check(Git.CommitAll(wt.Path, key + ": second") == null, "Second commit");
        File.WriteAllText(Path.Combine(wt.Path, "a.txt"), "one\nfirst\nedited, trailing space \n");
        File.Delete(Path.Combine(wt.Path, "gone.txt"));
        File.WriteAllBytes(Path.Combine(wt.Path, "pic.bin"), Binary.Reverse().ToArray());
        File.WriteAllText(Path.Combine(wt.Path, "staged.txt"), "staged\n");
        Git.Run(wt.Path, "add", "staged.txt");
        Directory.CreateDirectory(Path.Combine(wt.Path, "sub dir"));
        File.WriteAllText(Path.Combine(wt.Path, "sub dir", "nyt é.txt"), "brand new\n");
        return wt;
    }

    static string Text(string folder, string file) => File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n");

    static void CheckWork(string path, string head, string key)
    {
        Check(Git.Head(path) == head, "Both commits are back");
        Check(Text(path, "a.txt") == "one\nfirst\nedited, trailing space \n" && Text(path, "second.txt") == key + "\n", "Edit is back exactly");
        Check(!File.Exists(Path.Combine(path, "gone.txt")), "Deletion is back");
        Check(File.ReadAllBytes(Path.Combine(path, "pic.bin")).SequenceEqual(Binary.Reverse()), "Binary edit is back");
        Check(Text(path, "staged.txt") == "staged\n" && Text(path, "sub dir/nyt é.txt") == "brand new\n", "New files are back");
    }

    static string Archive(string repo, (string Path, string Branch, string BaseBranch, string BaseCommit) wt, string key)
    {
        var r = Git.RemoveWorktree(repo, wt.Path, wt.Branch, wt.BaseBranch, deleteBranch: true, label: key);
        Check(r.Removed && r.Archive != null, "Archived: " + r.Problem);
        return r.Archive;
    }

    // Every file in a folder with its content, to prove nothing changed.
    static string Print(string dir, string except = null) => !Directory.Exists(dir) ? "" : string.Join("\n", Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetFileName(f) != except).OrderBy(f => f, StringComparer.Ordinal)
        .Select(f => f + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))));

    static string State(string repo) => Git.Run(repo, "for-each-ref").Out + Git.Run(repo, "worktree", "list", "--porcelain").Out + Git.Run(repo, "status", "--porcelain").Out;
    static string Trees() => Print(Git.WorktreeRoot);
    static string Contents(string archive) => Print(archive, except: "info.json");

    // Deletes the branch and its commits for real, so they can only come from the archive.
    static void Forget(string repo, string branch, string head)
    {
        Git.Run(repo, "branch", "-D", branch);
        Git.Run(repo, "reflog", "expire", "--expire=now", "--expire-unreachable=now", "--all");
        Check(Git.Run(repo, "gc", "-q", "--prune=now").Ok && !Git.Run(repo, "cat-file", "-e", head).Ok, "The commits are gone from the repository");
    }

    static void RoundTrip(string repo)
    {
        // Branch still there: it's used again.
        var wt = Work(repo, "RST-001");
        var head = Git.Head(wt.Path);
        var archive = Archive(repo, wt, "RST-001");
        var contents = Contents(archive);
        var found = WorktreeArchive.Find("RST-001", repo);
        Check(found?.Path == archive && found.Contents == "2 commits, uncommitted edits and 1 new file", "Offer: " + found?.Contents);
        var r = WorktreeArchive.Restore(archive, repo);
        Check(r.Ok && r.Branch == wt.Branch && r.BaseBranch == "main" && r.BaseCommit == wt.BaseCommit, "Restored on its own branch: " + r.Problem);
        CheckWork(r.Worktree, head, "RST-001");
        Check(Git.Changes(r.Worktree, r.BaseCommit).Count == 6, "Review sees all of it");
        Check(Directory.Exists(archive) && Contents(archive) == contents, "Archive kept as it was");
        Check(WorktreeArchive.Find("RST-001", repo) == null, "Not offered twice");

        // Archived again from the restored worktree, with the branch and commits really gone: it all comes from the archive.
        var again = Archive(repo, (r.Worktree, r.Branch, r.BaseBranch, r.BaseCommit), "RST-001");
        Forget(repo, wt.Branch, head);
        var back = WorktreeArchive.Restore(again, repo);
        Check(back.Ok && back.Branch == wt.Branch, "Restored from the bundle: " + back.Problem);
        CheckWork(back.Worktree, head, "RST-001");
        Check(Git.UncommittedChanges(repo) == null && Git.CurrentBranch(repo) == "main" && Text(repo, "a.txt") == "one\ntwo\n", "Your checkout isn't touched");
    }

    static void NeverOverwrites(string repo)
    {
        // The branch has moved on, and something else is in the old folder.
        var wt = Work(repo, "RST-010");
        var head = Git.Head(wt.Path);
        var archive = Archive(repo, wt, "RST-010");
        Git.Run(repo, "update-ref", "refs/heads/" + wt.Branch, Git.Head(repo));
        Directory.CreateDirectory(wt.Path);
        File.WriteAllText(Path.Combine(wt.Path, "a.txt"), "someone else's\n");
        var r = WorktreeArchive.Restore(archive, repo);
        Check(r.Ok && r.Branch == wt.Branch + "-2" && !Git.IsSameOrUnder(r.Worktree, wt.Path), "A new branch and folder: " + r.Problem);
        CheckWork(r.Worktree, head, "RST-010");
        Check(Text(wt.Path, "a.txt") == "someone else's\n" && Directory.GetFiles(wt.Path).Length == 1, "The folder in the way is untouched");
        Check(Git.Run(repo, "rev-parse", wt.Branch).Out.Trim() == Git.Head(repo), "The moved branch is untouched");

        // SkreetOs was killed halfway through a restore: what it left is never touched, and restoring still works.
        var killed = Work(repo, "RST-011");
        var killedHead = Git.Head(killed.Path);
        var second = Archive(repo, killed, "RST-011");
        Check(Git.Run(repo, "worktree", "add", "-q", killed.Path, killed.Branch).Ok, "Half-done leftover");
        File.WriteAllText(Path.Combine(killed.Path, "a.txt"), "half\n");
        var r2 = WorktreeArchive.Restore(second, repo);
        Check(r2.Ok && r2.Branch != killed.Branch && Text(killed.Path, "a.txt") == "half\n", "Restored beside the leftover: " + r2.Problem);
        CheckWork(r2.Worktree, killedHead, "RST-011");
    }

    // Stopped at every step in turn: nothing is left behind, nothing is lost, and the next try works.
    static void FailsHalfway(string repo, string temp)
    {
        var wt = Work(repo, "RST-020");
        var head = Git.Head(wt.Path);
        var archive = Archive(repo, wt, "RST-020");
        Forget(repo, wt.Branch, head);
        var (state, trees, contents) = (State(repo), Trees(), Contents(archive));
        string Made() => Directory.GetDirectories(Path.GetDirectoryName(Git.WorktreePath(repo, "x")), "RST-020*").Single();   // the folder being restored into
        void NothingLeft(string when) => Check(State(repo) == state && Trees() == trees && Contents(archive) == contents, "Not everything was put back: " + when);

        foreach (var stop in new[] { "check", "commits", "branch", "folder", "edits", "files", "verify", "save" })
        {
            var r = WorktreeArchive.Restore(archive, repo, step: s => { if (s == stop) throw new IOException("stopped at " + s); });
            Check(!r.Ok && r.Worktree == null && r.Problem.Contains("stopped at " + stop) && r.Problem.Contains(archive), "Failure reported at " + stop + ": " + r.Problem);
            NothingLeft("failed at " + stop);
            Check(WorktreeArchive.Find("RST-020", repo)?.Path == archive, "Still offered after failing at " + stop);
        }

        // A file turns up where a new file should go: it isn't overwritten, the restore is undone.
        var clash = WorktreeArchive.Restore(archive, repo, step: s =>
        {
            if (s != "files") return;
            Directory.CreateDirectory(Path.Combine(Made(), "sub dir"));
            File.WriteAllText(Path.Combine(Made(), "sub dir", "nyt é.txt"), "in the way");
        });
        Check(!clash.Ok, "A clash fails");
        NothingLeft("clash");

        // A file that went wrong on disk is caught by the check.
        foreach (var file in new[] { "a.txt", @"sub dir\nyt é.txt" })
        {
            var bad = WorktreeArchive.Restore(archive, repo, step: s => { if (s == "verify") File.AppendAllText(Path.Combine(Made(), file), "corrupt"); });
            Check(!bad.Ok, "Verification catches a wrong " + file);
            NothingLeft("wrong " + file);
        }

        // Two at once: the second is refused. Pruning leaves an archive alone while it's being restored, and after a try.
        string nested = null;
        WorktreeArchive.Restore(archive, repo, step: s =>
        {
            if (s != "edits") return;
            nested = WorktreeArchive.Restore(archive, repo).Problem;
            WorktreeArchive.Prune(1, DateTime.UtcNow.AddDays(400));   // deletes every archive that isn't in use
            throw new IOException("stop");
        });
        Check(nested?.Contains("already being restored") == true && WorktreeArchive.List().SequenceEqual(new[] { archive }), "In use: refused, and not pruned");
        Check(WorktreeArchive.Prune(30, DateTime.UtcNow.AddDays(29)) == 0, "A failed try keeps it for another period");
        NothingLeft("two at once");

        // The database refusing it is a failure too: a task that got another worktree meanwhile keeps that one.
        using var store = new SkreetStore(Path.Combine(temp, "db-restore-race", "skreetos.db"));
        var (id, _) = store.CreateTask(store.ProjectFor(repo), "Race");
        var task = store.GetTask(id);
        var other = Directory.CreateDirectory(Path.Combine(temp, "restore-other")).FullName;   // there: one that's gone may be replaced (TaskWorktreeTests)
        var race = WorktreeArchive.RestoreTask(store, task, archive, s => { if (s == "save") store.SetWorktree(id, other, "b", "main", head); });
        Check(!race.Ok && store.GetTask(id).Worktree == other, "The other worktree wins: " + race.Problem);
        NothingLeft("race");
        Check(!WorktreeArchive.RestoreTask(store, task, archive).Ok, "A task with a worktree isn't given a second");
        store.ClearWorktree(id);

        var ok = WorktreeArchive.RestoreTask(store, task, archive);
        Check(ok.Ok && store.GetTask(id) is { } saved && saved.Worktree == ok.Worktree && saved.Branch == ok.Branch && saved.BaseBranch == "main" && saved.BaseCommit == wt.BaseCommit,
            "Works after all those failures: " + ok.Problem);
        CheckWork(ok.Worktree, head, "RST-020");
    }

    static void DamagedArchives(string repo)
    {
        void Damaged(string key, Action<string> damage, string expect, bool forget = false)
        {
            var wt = Work(repo, key);
            var head = Git.Head(wt.Path);
            var archive = Archive(repo, wt, key);
            if (forget) Forget(repo, wt.Branch, head);
            damage(archive);
            var (state, trees) = (State(repo), Trees());
            var r = WorktreeArchive.Restore(archive, repo);
            Check(!r.Ok && r.Problem.Contains(expect) && Directory.Exists(archive), $"{key} ({expect}): {r.Problem}");
            Check(State(repo) == state && Trees() == trees, key + " left nothing behind");
        }
        Damaged("RST-030", a => File.WriteAllText(Path.Combine(a, "uncommitted.patch"), File.ReadAllText(Path.Combine(a, "uncommitted.patch")).Replace("first", "other")), "uncommitted edits are damaged");
        Damaged("RST-031", a => File.Delete(Path.Combine(a, "uncommitted.patch")), "missing");
        Damaged("RST-032", a => File.Delete(Path.Combine(a, "untracked", "sub dir", "nyt é.txt")), "1 new files but has 0");
        Damaged("RST-033", a => File.WriteAllText(Path.Combine(a, "commits.bundle"), "not a bundle"), "commits couldn't be read back", forget: true);
        Damaged("RST-034", a => File.Delete(Path.Combine(a, "info.json")), "info.json");
        Check(!WorktreeArchive.Restore(WorktreeArchive.List()[0], null).Ok, "No repository any more");
    }

    // A removal that stopped halfway leaves a full archive, then a plain copy of the leftovers: the full one is offered.
    static void HalfDoneRemoval(string repo)
    {
        var wt = Work(repo, "RST-040");
        var head = Git.Head(wt.Path);
        var full = WorktreeArchive.Archive(repo, wt.Path, wt.Branch, "main", "RST-040", DateTime.UtcNow.AddMinutes(-5)).Path;
        File.Delete(Path.Combine(wt.Path, ".git"));
        File.Delete(Path.Combine(wt.Path, "second.txt"));
        Git.Run(repo, "worktree", "prune");
        var plain = Archive(repo, wt, "RST-040");
        Check(Directory.Exists(Path.Combine(plain, "files")) && WorktreeArchive.Find("RST-040", repo)?.Path == full, "The full archive is offered");
        var r = WorktreeArchive.Restore(plain, repo);   // the plain copy alone still works
        Check(r.Ok && Text(r.Worktree, "second.txt") == "RST-040\n" && Text(r.Worktree, "a.txt").Contains("edited") && Git.Head(r.Worktree) == head, "Plain copy over its commit: " + r.Problem);
    }

    // A repository cloned inside the worktree can't be archived, so the worktree isn't removed.
    static void NestedRepository(string repo)
    {
        var wt = Git.CreateWorktree(repo, "RST-045");
        var nested = Directory.CreateDirectory(Path.Combine(wt.Path, "nested")).FullName;
        Git.Run(nested, "init", "-q");
        File.WriteAllText(Path.Combine(nested, "f.txt"), "keep me\n");
        Git.Run(nested, "add", "-A");
        Check(Git.Run(nested, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-q", "-m", "n").Ok, "Nested commit");
        var r = Git.RemoveWorktree(repo, wt.Path, wt.Branch, "main", deleteBranch: true, label: "RST-045");
        Check(!r.Removed && r.Problem.Contains("nested") && File.Exists(Path.Combine(nested, "f.txt")), "Nothing removed: " + r.Problem);
    }

    // What was staged comes back too, when the files on disk had moved on from it (or back to the commit).
    static void StagedOnly(string repo)
    {
        var wt = Git.CreateWorktree(repo, "RST-060");
        File.WriteAllText(Path.Combine(wt.Path, "a.txt"), "staged version\n");
        Git.Run(wt.Path, "add", "a.txt");
        File.WriteAllText(Path.Combine(wt.Path, "a.txt"), "one\ntwo\n");
        Check(Git.Run(wt.Path, "diff", "HEAD").Out == "", "Only the index has the edit");
        var archive = Archive(repo, wt, "RST-060");
        Check(WorktreeArchive.Find("RST-060", repo)?.Path == archive, "Staged work is offered");
        var r = WorktreeArchive.Restore(archive, repo);
        Check(r.Ok && Text(r.Worktree, "a.txt") == "one\ntwo\n" && Git.Run(r.Worktree, "show", ":a.txt").Out == "staged version\n", "Staged version is back: " + r.Problem);
    }

    // Someone else's worktree that takes the folder first isn't removed, and a link never leads the files outside.
    static void NotOurs(string repo, string temp)
    {
        var archive = Archive(repo, Work(repo, "RST-061"), "RST-061");
        string theirs = null;
        var r = WorktreeArchive.Restore(archive, repo, step: s =>
        {
            if (s != "add") return;
            theirs = Git.WorktreePath(repo, "RST-061");
            Check(Git.Run(repo, "worktree", "add", "-q", "-b", "theirs", theirs).Ok, "Their worktree");
            File.WriteAllText(Path.Combine(theirs, "theirs.txt"), "unsaved\n");
        });
        Check(!r.Ok && Text(theirs, "theirs.txt") == "unsaved\n" && Git.IsRegisteredWorktree(repo, theirs), "Another worktree is left alone: " + r.Problem);

        var wt = Work(repo, "RST-062");
        File.Delete(Path.Combine(wt.Path, ".git"));
        Git.Run(repo, "worktree", "prune");
        Directory.CreateDirectory(Path.Combine(wt.Path, "linked"));
        File.WriteAllText(Path.Combine(wt.Path, "linked", "x.txt"), "from the archive\n");
        var plain = Archive(repo, wt, "RST-062");
        var outside = Directory.CreateDirectory(Path.Combine(temp, "restore-outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "x.txt"), "outside\n");
        var linked = WorktreeArchive.Restore(plain, repo, step: s =>
        {
            if (s != "files") return;
            var made = Directory.GetDirectories(Path.GetDirectoryName(Git.WorktreePath(repo, "x")), "RST-062*").Single();
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", Path.Combine(made, "linked"), outside }, CreateNoWindow = true, RedirectStandardOutput = true });
            p.WaitForExit();
            Check(Directory.Exists(Path.Combine(made, "linked")), "Junction made");
        });
        Check(!linked.Ok && linked.Problem.Contains("link") && Text(outside, "x.txt") == "outside\n", "Nothing is written through a link: " + linked.Problem);
    }

    static void Offers(string repo, string temp)
    {
        // Merged: nothing left to restore. An older archive with work isn't offered instead.
        Archive(repo, Work(repo, "RST-050"), "RST-050");
        var wt = Git.CreateWorktree(repo, "RST-050");
        File.WriteAllText(Path.Combine(wt.Path, "merged.txt"), "m\n");
        var m = Git.MergeTask(repo, wt.Path, wt.Branch, "main", "merged", "Merge", label: "RST-050");
        Check(m.Merged && m.Removed && WorktreeArchive.Find("RST-050", repo) == null, "No offer for merged work: " + m.Problem);
        Check(WorktreeArchive.Find("RST-999", repo) == null, "No archive, no offer");
        var other = MakeRepo(temp, "restore-other", "false");
        var archive = Archive(repo, Work(repo, "RST-051"), "RST-051");
        Check(WorktreeArchive.Find("RST-051", other) == null && WorktreeArchive.Find("RST-051", repo) != null, "Only for its own repository");
        Check(WorktreeArchive.Restore(archive, other).Problem?.Contains("another repository") == true, "Refused in another repository");
    }

    static void Undo(SkreetStore store, string repo)
    {
        var (id, key) = store.CreateTask(store.ProjectFor(repo), "Undo me");
        store.MoveTask(id, TaskState.InProgress, true);
        store.MoveTask(id, TaskState.Qa, true);
        var on = store.AddSchedule(id, DateTime.UtcNow.AddDays(1), "daily", "claude", null, null, null);
        var before = store.GetTask(id);
        var undo = store.CloseTask(id, TaskState.Resolved, byUser: true);
        Check(undo != null && undo.Key == key && undo.From == TaskState.Qa && store.GetTask(id) is { Status: TaskState.Resolved, ClosedUtc: not null }, "Completed");
        store.ClaimDue(DateTime.UtcNow);   // switches a closed task's schedules off
        Check(store.GetTask(id).NextSchedule == null, "Schedule off while closed");
        Check(store.UndoClose(undo), "Undone");
        var after = store.GetTask(id);
        Check(after.Status == TaskState.Qa && after.ClosedUtc == null && after.UpdatedUtc == before.UpdatedUtc && after.NextSchedule?.Id == on, "Back exactly as it was, schedule too");
        Check(!store.UndoClose(undo), "Only once");

        var stale = store.CloseTask(id, TaskState.Cancelled, byUser: true);
        store.MoveTask(id, TaskState.Backlog, byUser: true);
        Check(!store.UndoClose(stale) && store.GetTask(id).Status == TaskState.Backlog, "A later move wins over Undo");
        Check(store.CloseTask(id, TaskState.InProgress, true) == null && store.CloseTask(-1, TaskState.Resolved, true) == null, "CloseTask only closes");
    }

    static void CleanerRules()
    {
        var now = DateTime.UtcNow;
        TaskItem T(TaskState s, double days, bool worktree = false, bool pinned = false, bool scheduled = false) => new()
        {
            Id = 1, Key = "CLN-1", Title = "t", Status = s, UpdatedUtc = now.AddDays(-days), ClosedUtc = Domain.IsClosed(s) ? now.AddDays(-days) : null,
            Worktree = worktree ? @"C:\wt" : null, BaseBranch = "main", Pinned = pinned, NextSchedule = scheduled ? new ScheduleItem() : null
        };
        CleanAction? S(TaskItem t, WorktreeWork w = WorktreeWork.None, bool busy = false, bool inUse = false, bool needs = false, bool auto = true) =>
            TaskCleaner.Suggest(t, w, busy, inUse, needs, auto, now)?.Action;
        Check(S(T(TaskState.Qa, 2)) == CleanAction.Complete && S(T(TaskState.Qa, 0.5)) == null, "QA and settled: complete");
        Check(S(T(TaskState.InProgress, 30)) == null && S(T(TaskState.Backlog, 30)) == null, "Unfinished tasks are never suggested");
        Check(S(T(TaskState.Qa, 0.1, true), WorktreeWork.Merged) == CleanAction.Complete, "Merged: complete");
        Check(S(T(TaskState.Qa, 2, true), WorktreeWork.Untouched) == CleanAction.Complete, "No changes: complete");
        Check(S(T(TaskState.Qa, 2, true), WorktreeWork.Unmerged) == null, "Unmerged work is left for you to review");
        Check(S(T(TaskState.Qa, 8, true), WorktreeWork.Unmerged) == CleanAction.Archive && S(T(TaskState.Qa, 8, true), WorktreeWork.Unmerged, inUse: true) == null, "Stale unmerged work: archive, unless it's open");
        Check(S(T(TaskState.Qa, 30, true), WorktreeWork.Unknown) == null, "Git couldn't say: no suggestion");
        Check(S(T(TaskState.Qa, 2), busy: true) == null && S(T(TaskState.Qa, 2), needs: true) == null && S(T(TaskState.Qa, 2, pinned: true)) == null && S(T(TaskState.Qa, 2, scheduled: true)) == null,
            "Working, waiting for you, pinned or scheduled: left alone");
        Check(S(T(TaskState.Resolved, 0.5, true)) == null && S(T(TaskState.Resolved, 0.5, true), auto: false) == CleanAction.Archive && S(T(TaskState.Cancelled, 2, true)) == CleanAction.Archive,
            "Leftover worktrees of closed tasks");
        Check(S(T(TaskState.Resolved, 2)) == null, "Closed without a worktree: nothing to do");
    }

    static void CleanerLooks(string repo)
    {
        var wt = Git.CreateWorktree(repo, "CLN-001");
        var t = new TaskItem { Key = "CLN-001", Worktree = wt.Path, Branch = wt.Branch, BaseBranch = wt.BaseBranch, BaseCommit = wt.BaseCommit };
        Check(TaskCleaner.Look(new TaskItem()) == WorktreeWork.None && TaskCleaner.Look(t) == WorktreeWork.Untouched, "Untouched");
        File.WriteAllText(Path.Combine(wt.Path, "cln.txt"), "x\n");
        Check(TaskCleaner.Look(t) == WorktreeWork.Unmerged, "A new file counts as work");
        Git.CommitAll(wt.Path, "cln");
        Check(TaskCleaner.Look(t) == WorktreeWork.Unmerged, "So does a commit");
        Check(Git.Merge(repo, wt.Branch, "main", "Merge cln") == null && TaskCleaner.Look(t) == WorktreeWork.Merged, "Merged");
        Check(TaskCleaner.Look(new TaskItem { Worktree = wt.Path + "-nope" }) == WorktreeWork.Unknown, "Missing folder");
    }
}
