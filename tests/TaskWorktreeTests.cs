using SkreetOs;

// Safe worktrees for every agent (TaskWorktrees.cs): a task whose worktree folder is gone never falls back to the project folder,
// the ways out of that, and which new tasks get a worktree. Real git repositories in the scratch folder. Runs on Linux too.
// Run alone, with the real window off-screen (WorktreeLive.cs), with --worktrees.
static class TaskWorktreeTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static T Throws<T>(Action run, string message) where T : Exception
    {
        try { run(); }
        catch (T ex) { return ex; }
        throw new InvalidOperationException(message);
    }

    public static void Run(string temp)
    {
        if (!Git.Available) { Console.WriteLine("  (task worktrees skipped: git isn't installed)"); return; }
        var (oldRoot, oldTrees) = (WorktreeArchive.Root, Git.WorktreeRoot);
        try
        {
            WorktreeArchive.Root = Path.Combine(temp, "safe-archives");
            Git.WorktreeRoot = Path.Combine(temp, "safe-trees");
            var repo = MakeRepo(Path.Combine(temp, "safe-repo"));
            using var store = new SkreetStore(Path.Combine(temp, "db-safe", "skreetos.db"));
            NeverHadOne(store, temp, repo);
            Missing(store, repo);
            Archived(store, repo);
            Subfolder(store, repo);
            Looks(temp, repo);
            ClearedLate(store, repo);
            Owes();
            Owed(store, repo);
            Astray(store, repo);
        }
        finally { (WorktreeArchive.Root, Git.WorktreeRoot) = (oldRoot, oldTrees); }
    }

    // app/ is a project of its own in it; notes/ isn't in any commit and secret/ is ignored.
    public static string MakeRepo(string folder, bool commit = true)
    {
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        Git.Run(folder, "init", "-q", "-b", "main");
        foreach (var (k, v) in new[] { ("user.name", "Test"), ("user.email", "test@localhost"), ("commit.gpgsign", "false"), ("core.autocrlf", "false"), ("gc.auto", "0") }) Git.Run(folder, "config", k, v);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "one\n");
        File.WriteAllText(Path.Combine(folder, "app", "b.txt"), "app\n");
        File.WriteAllText(Path.Combine(folder, ".gitignore"), "secret/\n");
        if (commit)
        {
            Git.Run(folder, "add", "-A");
            Check(Git.Run(folder, "commit", "-q", "-m", "start").Ok, "Start commit");
        }
        foreach (var more in new[] { "notes", "secret" })
        {
            Directory.CreateDirectory(Path.Combine(folder, more));
            File.WriteAllText(Path.Combine(folder, more, "n.txt"), "n\n");
        }
        return folder;
    }

    // Deletes a folder the way a person would, not through git.
    public static void Delete(string folder)
    {
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(folder, true);
    }

    static TaskItem Task(SkreetStore store, string folder, string title) => store.GetTask(store.CreateTask(store.ProjectFor(folder), title).Id);

    static (TaskItem Task, string Path) WithWorktree(SkreetStore store, string repo, string folder, string title)
    {
        var t = Task(store, folder, title);
        var w = Git.CreateWorktree(repo, t.Key);
        store.SetWorktree(t.Id, w.Path, w.Branch, w.BaseBranch, w.BaseCommit);
        return (store.GetTask(t.Id), w.Path);
    }

    static void NeverHadOne(SkreetStore store, string temp, string repo)
    {
        var plain = Directory.CreateDirectory(Path.Combine(temp, "safe-plain")).FullName;
        foreach (var folder in new[] { plain, repo, Path.Combine(repo, "app") })
        {
            var t = Task(store, folder, "No worktree");
            Check(t.WorkFolder == t.ProjectFolder && TaskRules.AgentFolder(t) == t.ProjectFolder && !TaskWorktrees.IsMissing(t) && TaskWorktrees.Problem(t) == null && TaskWorktrees.Problem(t.Id) == null,
                  "A task that never had a worktree works in its project folder");
            Check(TaskWorktrees.ArchiveFor(t) == null && !TaskWorktrees.UseProjectFolder(store, t.Id), "and there's nothing to restore or give up");
        }
        Check(TaskWorktrees.Problem((TaskItem)null) == null && TaskWorktrees.Problem((long?)null) == null, "No task, no problem");
    }

    static void Missing(SkreetStore store, string repo)
    {
        var (t, path) = WithWorktree(store, repo, repo, "Loses its folder");
        Check(t.WorkFolder == path && TaskRules.AgentFolder(t) == path && TaskWorktrees.Problem(t) == null, "With its worktree there, it works in it");
        Check(!TaskWorktrees.UseProjectFolder(store, t.Id) && store.GetTask(t.Id).Worktree == path, "A worktree that's there isn't given up");

        Delete(path);
        Check(TaskWorktrees.IsMissing(t) && t.WorkFolder == path, "Its folder is gone, and WorkFolder doesn't become the project folder");
        var gone = Throws<WorktreeMissingException>(() => TaskRules.AgentFolder(t), "No folder for its agent");
        Check(gone.Message == TaskWorktrees.Problem(t) && gone.Message.Contains(t.Key) && gone.Message.Contains("missing") && !gone.Message.Contains(path) && !gone.Message.Contains(repo), "It says so, without a path: " + gone.Message);
        Check(TaskWorktrees.KeepsFolder(path) && !TaskWorktrees.KeepsFolder(Path.Combine(repo, "nope")) && TaskWorktrees.KeepsFolder(repo) && !TaskWorktrees.KeepsFolder(null) && !TaskWorktrees.KeepsFolder(""),
              "A chat keeps a worktree folder that's gone, and no other");
        Check(TaskWorktrees.ArchiveFor(t) == null, "Deleted by hand, so there's no archive");

        // Only while the task still has that worktree.
        Check(!store.SwapWorktree(t.Id, path + "-other", null, null, null, null) && !store.SetWorktreeIfNone(t.Id, "x", "x", "x", "x") && store.GetTask(t.Id).Worktree == path, "Another worktree isn't replaced");
        Check(TaskWorktrees.UseProjectFolder(store, t.Id), "You choose the project folder");
        t = store.GetTask(t.Id);
        Check(t.Worktree == null && t.Branch == null && TaskRules.AgentFolder(t) == t.ProjectFolder && TaskWorktrees.Problem(t) == null, "and it works there from then on");
        Check(Git.BranchExists(repo, Git.BranchFor(t.Key)), "Its branch is kept");
        Check(!TaskWorktrees.UseProjectFolder(store, t.Id) && !TaskWorktrees.UseProjectFolder(store, 999999), "Twice, or for no task: nothing");
    }

    static void Archived(SkreetStore store, string repo)
    {
        var (t, path) = WithWorktree(store, repo, repo, "Archived and gone");
        File.WriteAllText(Path.Combine(path, "a.txt"), "edited\n");
        var removed = Git.RemoveWorktree(repo, path, t.Branch, t.BaseBranch, deleteBranch: false, label: t.Key);
        Check(removed.Removed && removed.Archive != null, "Archived: " + removed.Problem);   // but still on the task, as after a crash in between
        t = store.GetTask(t.Id);
        Check(TaskWorktrees.IsMissing(t) && TaskWorktrees.ArchiveFor(t)?.Path == removed.Archive, "Its archive is offered");
        Throws<WorktreeMissingException>(() => TaskRules.AgentFolder(t), "Having an archive doesn't start it in the project folder");

        var back = WorktreeArchive.RestoreTask(store, t, removed.Archive);
        Check(back.Ok, "Restored: " + back.Problem);
        t = store.GetTask(t.Id);
        Check(t.Worktree == back.Worktree && t.Branch == back.Branch && !TaskWorktrees.IsMissing(t) && TaskRules.AgentFolder(t) == back.Worktree && File.ReadAllText(Path.Combine(back.Worktree, "a.txt")) == "edited\n",
              "It works in the restored worktree, with its edit");
        Check(!WorktreeArchive.RestoreTask(store, t, removed.Archive).Ok && store.GetTask(t.Id).Worktree == back.Worktree, "A worktree that's there isn't replaced by another restore");
        Check(File.ReadAllText(Path.Combine(repo, "a.txt")) == "one\n", "Your checkout isn't touched");
        Check(store.TasksWithWorktrees().Any(x => x.Id == t.Id), "And the Review page lists it");
    }

    static void Subfolder(SkreetStore store, string repo)
    {
        var app = Path.Combine(repo, "app");
        Check(TaskWorktrees.Look(app) is { Problem: null } look && Git.IsSameOrUnder(look.Repo, repo) && Git.IsSameOrUnder(repo, look.Repo), "A project in a subfolder branches from its repository");
        var (t, path) = WithWorktree(store, repo, app, "In a subfolder");
        Check(TaskRules.AgentFolder(t) == Path.Combine(path, "app") && File.Exists(Path.Combine(path, "app", "b.txt")), "Its agent starts in the same subfolder of the worktree");
        // The subfolder went, the worktree didn't: still not the project folder.
        Delete(Path.Combine(path, "app"));
        Check(TaskRules.AgentFolder(t) == path, "Without the subfolder, the worktree itself");
        Delete(path);
        Throws<WorktreeMissingException>(() => TaskRules.AgentFolder(t), "Without the worktree, nothing");

        var (other, tree) = WithWorktree(store, repo, app, "Working");
        var tasks = new[] { t, other };
        Check(TaskWorktrees.ProjectOf(tree, tasks) == other.ProjectFolder && TaskWorktrees.ProjectOf(Path.Combine(tree, "app"), tasks) == other.ProjectFolder && TaskWorktrees.ProjectOf(repo, tasks) == repo && TaskWorktrees.ProjectOf(null, Array.Empty<TaskItem>()) == null,
              "A task's worktree stands for its project");
    }

    static void Looks(string temp, string repo)
    {
        var plain = Directory.CreateDirectory(Path.Combine(temp, "safe-not-git")).FullName;
        var empty = MakeRepo(Path.Combine(temp, "safe-no-commits"), commit: false);
        Check(TaskWorktrees.Look(repo) is { Problem: null, Repo: not null }, "A git folder can have one");
        foreach (var (folder, why) in new[] { (plain, "isn't in a git repository"), (empty, "no commits yet"), (Path.Combine(repo, "notes"), "last commit"), (Path.Combine(repo, "secret"), "last commit"),
                                              (Path.Combine(temp, "nowhere"), "doesn't exist"), (null, "doesn't exist") })
        {
            var (found, problem) = TaskWorktrees.Look(folder);
            Check(found == null && problem?.Contains(why) == true, $"{folder}: {problem}");
            var byDefault = TaskWorktrees.ForOrchestrator(null, folder);
            Check(!byDefault.Own && byDefault.Refused == null && byDefault.Note.Contains("project folder"), "By default the orchestrator's task is filed without one, and says why: " + byDefault.Note);
            Check(TaskWorktrees.ForOrchestrator(true, folder) is { Own: false, Refused: not null } && TaskWorktrees.ForOrchestrator(false, folder) is { Own: false, Refused: null }, "Insisted on, it's refused; the shared folder is fine");
        }
        // A repository git can't read isn't the same as none.
        var broken = Directory.CreateDirectory(Path.Combine(temp, "safe-broken")).FullName;
        File.WriteAllText(Path.Combine(broken, ".git"), "gitdir: nowhere\n");
        Check(TaskWorktrees.Unsure(TaskWorktrees.Look(broken).Problem) && TaskWorktrees.ForOrchestrator(null, broken).Refused != null && TaskWorktrees.ForOrchestrator(false, broken).Refused == null, "Git failing isn't taken for no repository");
        // Also when only the last question fails: here the commit's list of files can't be read.
        var damaged = MakeRepo(Path.Combine(temp, "safe-damaged"));
        var tree = Git.Run(damaged, "rev-parse", "HEAD^{tree}").Out.Trim();
        var kept = Path.Combine(damaged, ".git", "objects", tree.Substring(0, 2), tree.Substring(2));
        File.SetAttributes(kept, FileAttributes.Normal);
        File.Delete(kept);
        Check(TaskWorktrees.Unsure(TaskWorktrees.Look(damaged).Problem) && TaskWorktrees.ForOrchestrator(null, damaged).Refused != null, "A damaged repository isn't taken for a folder outside it: " + TaskWorktrees.Look(damaged).Problem);
        Check(TaskWorktrees.ForOrchestrator(null, repo) is { Own: true, Refused: null } && TaskWorktrees.ForOrchestrator(true, repo).Own, "In a git folder it gets its own");
        Check(TaskWorktrees.ForOrchestrator(false, repo) is { Own: false, Refused: null } shared && shared.Note.Contains("shared"), "unless you asked for the shared folder");
    }

    // Auto-clean removed a worktree, and it was restored before the record was cleared: the restored one stays on the task.
    static void ClearedLate(SkreetStore store, string repo)
    {
        var (t, path) = WithWorktree(store, repo, repo, "Cleared late");
        Check(store.SwapWorktree(t.Id, path, path + "-restored", t.Branch, t.BaseBranch, t.BaseCommit) && !store.ClearWorktree(t.Id, path) && store.GetTask(t.Id).Worktree == path + "-restored", "Only the removed one is cleared");
        store.SetWorktree(t.Id, path, t.Branch, t.BaseBranch, t.BaseCommit);
        store.MoveTask(t.Id, TaskState.Resolved, byUser: true);
        var later = DateTime.UtcNow.AddHours(2);
        Check(new WorktreeJanitor().Due(new[] { store.GetTask(t.Id) }, later).Count == 1, "A closed task's worktree is cleaned up");
        Delete(path);
        Check(new WorktreeJanitor().Due(new[] { store.GetTask(t.Id) }, later).Count == 0, "but one that's gone stays on record, so reopening asks you first");
        Check(store.ClearWorktree(t.Id, path) && store.GetTask(t.Id).Worktree == null, "Cleared");
    }

    // A worktree that couldn't be made is still owed: the next launch makes it instead of going without.
    static void Owes()
    {
        bool fail = true, made = false;
        var q = new TaskLaunchQueue(new LaunchSteps
        {
            File = j => { j.TaskId = j.Request.TaskId ?? 7; return System.Threading.Tasks.Task.CompletedTask; }, NeedsWorktree = j => j.MakesWorktree && !made,
            MakeWorktree = _ => { if (fail) throw new InvalidOperationException("disk full"); made = true; return System.Threading.Tasks.Task.CompletedTask; },
            Launch = _ => System.Threading.Tasks.Task.CompletedTask
        });
        LaunchJob Go(long? task) { var j = q.Enqueue(new NewTaskRequest { TaskId = task, Prompt = "p", Folder = "f", Launch = true, Provider = "claude", Worktree = task == null, OwedWorktree = task != null }); Check(j.Completion.Wait(5000), "The job ends"); return j; }
        Check(!Go(null).Completion.Result && q.OwesWorktree(7) && !q.OwesWorktree(8), "It failed, so it's owed");
        Check(!Go(7).Completion.Result && q.OwesWorktree(7), "and still is after another failure");
        // Queued behind the one that makes it, before that has failed: it doesn't go without either.
        LaunchJob Add(bool own) => q.Enqueue(new NewTaskRequest { TaskId = 9, Prompt = "p", Folder = "f", Launch = true, Provider = "claude", Worktree = own, OwedWorktree = !own });
        var (one, two) = (Add(true), Add(false));
        Check(!one.Completion.Result && !two.Completion.Result && two.Error.Contains("disk full") && q.OwesWorktree(9), "The second launch owes it too");
        Check(q.Enqueue(new NewTaskRequest { TaskId = 9, Prompt = "p", Folder = "f", Launch = true, Provider = "claude" }).Completion.Result && !q.OwesWorktree(9), "Unticked in the sheet, that's your choice");
        // Filed for later: its first agent gets it.
        Check(q.Enqueue(new NewTaskRequest { TaskId = 10, Prompt = "p", Folder = "f", WorktreeLater = true }).Completion.Result && q.OwesWorktree(10) && !made, "For later, nothing is made yet");
        fail = false;
        Check(Go(7).Completion.Result && made && !q.OwesWorktree(7), "The next launch made it");
    }

    static void Owed(SkreetStore store, string repo)
    {
        var t = Task(store, repo, "Owed");
        Check(!store.OwesWorktree(t.Id), "Nothing is owed by itself");
        store.OweWorktree(t.Id, true);
        store.OweWorktree(t.Id, true);
        Check(store.OwesWorktree(t.Id), "Kept in the database");
        store.SetWorktree(t.Id, "x", "x", "x", "x");
        Check(!store.OwesWorktree(t.Id), "Not once it has one");
        store.ClearWorktree(t.Id);
        store.OweWorktree(t.Id, false);
        Check(!store.OwesWorktree(t.Id), "Settled");
    }

    // A chat left in the project folder doesn't go on there when the task has its worktree back.
    static void Astray(SkreetStore store, string repo)
    {
        SkreetStore.Open(Path.Combine(Path.GetDirectoryName(repo), "db-astray", "skreetos.db"));
        var shared = SkreetStore.Shared;
        var (t, path) = WithWorktree(shared, repo, repo, "Has it back");
        foreach (var stray in new[] { repo, Path.Combine(repo, "app") }) Check(TaskWorktrees.Problem(t.Id, stray)?.Contains("own worktree") == true, "Not in the project folder: " + stray);
        foreach (var fine in new[] { path, Path.Combine(path, "app"), Path.GetTempPath(), null }) Check(TaskWorktrees.Problem(t.Id, fine) == null, "Fine: " + fine);
        shared.ClearWorktree(t.Id);
        Check(TaskWorktrees.Problem(t.Id, repo) == null, "Without a worktree it works there");
    }
}
