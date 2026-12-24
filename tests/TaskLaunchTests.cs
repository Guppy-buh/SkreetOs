using SkreetOs;

// The New task launch queue (TaskLaunchQueue.cs) and the sheet's drafts (NewTaskDrafts.cs), with fake steps:
// no database, git or panes.
static class TaskLaunchTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static NewTaskRequest Req(string prompt, bool worktree = true) =>
        new() { Prompt = prompt, Folder = @"C:\work\app", Launch = true, Provider = "claude", Worktree = worktree };

    static bool Wait(Func<bool> condition, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until) { if (condition()) return true; Thread.Sleep(5); }
        return condition();
    }

    public static void Run(string temp)
    {
        Queue();
        Starting();
        FailureAndRetry();
        Drafts(temp);
    }

    // Several submissions in a row run one at a time, in order; the worktree step never overlaps.
    static void Queue()
    {
        int running = 0, most = 0, filed = 0;
        var order = new List<string>();
        var gates = new Dictionary<string, TaskCompletionSource>();
        var steps = new LaunchSteps
        {
            File = j => { var n = Interlocked.Increment(ref filed); j.TaskId = n; j.TaskKey = "T-" + n; return Task.CompletedTask; },
            NeedsWorktree = j => j.Request.Worktree,
            MakeWorktree = async j =>
            {
                var now = Interlocked.Increment(ref running);
                TaskCompletionSource gate;
                lock (gates)
                {
                    most = Math.Max(most, now);
                    order.Add(j.Request.Prompt);
                    gates[j.Request.Prompt] = gate = new TaskCompletionSource();
                }
                await gate.Task;
                Interlocked.Decrement(ref running);
            }
        };
        var q = new TaskLaunchQueue(steps);
        var a = q.Enqueue(Req("a"));
        var b = q.Enqueue(Req("b"));
        var c = q.Enqueue(Req("c", worktree: false));
        Check(Wait(() => { lock (gates) return gates.ContainsKey("a"); }) && a.State == LaunchState.MakingWorktree, "First job makes its worktree");
        Check(b.State == LaunchState.Queued && c.State == LaunchState.Queued, "The others wait their turn");
        lock (gates) gates["a"].SetResult();
        Check(a.Completion.Wait(5000) && a.Completion.Result && a.State == LaunchState.Done, "First job done");
        Check(Wait(() => { lock (gates) return gates.ContainsKey("b"); }) && b.State == LaunchState.MakingWorktree, "Second job starts after the first");
        Check(c.State == LaunchState.Queued, "Third still waits");
        lock (gates) gates["b"].SetResult();
        Check(c.Completion.Wait(5000) && c.Completion.Result, "Job without a worktree finishes");
        Check(most == 1 && order.SequenceEqual(new[] { "a", "b" }), "Worktrees are made one at a time, in order");
        Check(filed == 3 && Wait(() => !q.Busy), "Each filed once; queue idle");
        Check(!q.Dismiss(999) && q.Dismiss(a.Id) && q.Jobs.Count == 2, "Dismiss a done row");
        Check(q.Prune(TimeSpan.Zero, DateTime.UtcNow.AddSeconds(1)) && q.Jobs.Count == 0, "Done rows are pruned");
    }

    // An agent that's on its way counts for its task, from being asked for until it's there or didn't start.
    static void Starting()
    {
        var gate = new TaskCompletionSource();
        bool fail = false;
        var q = new TaskLaunchQueue(new LaunchSteps
        {
            File = j => { j.TaskId = j.Request.TaskId ?? 50; return Task.CompletedTask; }, NeedsWorktree = j => j.Request.Worktree, MakeWorktree = _ => gate.Task,
            Launch = _ => fail ? throw new InvalidOperationException("no") : Task.CompletedTask
        });
        var slow = q.Enqueue(new NewTaskRequest { TaskId = 1, Prompt = "a", Launch = true, Worktree = true });
        var next = q.Enqueue(new NewTaskRequest { TaskId = 2, Prompt = "b", Launch = true });
        var only = q.Enqueue(new NewTaskRequest { TaskId = 3, Prompt = "c", Launch = false });
        q.Enqueue(new NewTaskRequest { TaskId = 4, Prompt = "d", Launch = true, StartUtc = DateTime.UtcNow.AddHours(1) });
        Check(q.Starting(1) && q.Starting(2) && !q.Starting(3) && !q.Starting(4) && !q.Starting(5), "Waiting ones count; one that starts no agent, or only later, doesn't");
        Check(Wait(() => slow.State == LaunchState.MakingWorktree) && q.Starting(1), "Also while its worktree is made");
        fail = true;
        gate.SetResult();
        Check(only.Completion.Wait(5000) && slow.State == LaunchState.Failed && next.State == LaunchState.Failed && !q.Starting(1) && !q.Starting(2), "One that didn't start can be asked for again");
    }

    // A failed worktree leaves the job Failed with its message; Retry resumes there without filing the task again.
    static void FailureAndRetry()
    {
        int filed = 0, worktrees = 0, launched = 0;
        bool failWorktree = true, failLaunch = false;
        LaunchJob failed = null, succeeded = null;
        var steps = new LaunchSteps
        {
            File = j => { filed++; j.TaskId = 7; j.TaskKey = "T-7"; return Task.CompletedTask; },
            NeedsWorktree = j => true,
            MakeWorktree = j => { worktrees++; if (failWorktree) throw new InvalidOperationException("git worktree add failed"); return Task.CompletedTask; },
            Launch = j => { launched++; if (failLaunch) throw new InvalidOperationException("Every pane is in use."); return Task.CompletedTask; }
        };
        var q = new TaskLaunchQueue(steps);
        q.Failed += j => failed = j;
        q.Succeeded += j => succeeded = j;
        var job = q.Enqueue(Req("x"));
        Check(job.Completion.Wait(5000) && !job.Completion.Result, "Failure completes with false");
        Check(job.State == LaunchState.Failed && job.Error == "git worktree add failed" && failed == job, "Failed state and message");
        Check(!q.Retry(12345), "Retry needs a failed job");
        Check(Wait(() => !q.Busy), "Queue idle after a failure");

        failWorktree = false; failLaunch = true;
        Check(q.Retry(job.Id) && job.Error == null, "Retry queues it again");
        Check(job.Completion.Wait(5000) && !job.Completion.Result && job.Error == "Every pane is in use.", "Second failure, at launch");
        Check(filed == 1 && worktrees == 2 && launched == 1, "Retry didn't refile the task");

        failLaunch = false;
        Check(q.Retry(job.Id) && job.Completion.Wait(5000) && job.Completion.Result, "Third try succeeds");
        Check(filed == 1 && worktrees == 2 && launched == 2 && succeeded == job && job.State == LaunchState.Done, "Worktree kept from the last try");

        // An edited resubmission of a failed job replaces its row.
        failWorktree = true;
        var bad = q.Enqueue(Req("y"));
        Check(bad.Completion.Wait(5000) && bad.State == LaunchState.Failed, "Another failure");
        failWorktree = false;
        var edited = q.Enqueue(Req("y edited"), new NewTaskDraft { Prompt = "y edited", JobId = bad.Id });
        Check(edited.Completion.Wait(5000) && edited.Completion.Result, "Edited job runs");
        Check(q.Jobs.All(j => j.Id != bad.Id), "Edited job replaced the failed row");
    }

    // Drafts survive dismissal and failure, and go only once their launch succeeds.
    static void Drafts(string temp)
    {
        var path = Path.Combine(temp, "drafts", "new-task-drafts.json");
        var store = new NewTaskDraftStore(path);
        Check(store.Get(null) == null, "No draft to start with");

        // Esc keeps it; an emptied sheet clears it.
        store.Put(new NewTaskDraft { Prompt = "Fix the tab order", Title = "Tabs", Priority = "high", OwnWorktree = true, Model = "opus" });
        var back = new NewTaskDraftStore(path).Get(null);
        Check(back is { Prompt: "Fix the tab order", Title: "Tabs", Priority: "high", OwnWorktree: true, Model: "opus" }, "Draft is saved to disk and read back");
        store.Put(new NewTaskDraft { Prompt = " " });
        Check(store.Get(null) == null && !File.Exists(path), "Emptied sheet clears the draft");

        // Per context: a task's draft doesn't replace the new-task one.
        store.Put(new NewTaskDraft { Prompt = "new one" });
        store.Put(new NewTaskDraft { Prompt = "more tests", ForTaskId = 42 });
        Check(store.Get(null).Prompt == "new one" && store.Get(42).Prompt == "more tests", "Drafts kept per context");

        // Submitted: leaves the sheet, kept pending; failure puts it back; success clears it.
        store.Submitted(1, store.Get(null));
        Check(store.Get(null) == null && store.PendingCount == 1, "Submitted draft leaves the sheet but is held");
        var restored = store.Failed(1, filedTaskId: null);
        Check(restored.Prompt == "new one" && store.Get(null)?.Prompt == "new one" && store.Get(null).JobId == 1, "Failure puts the draft back");
        store.Succeeded(1);
        Check(store.Get(null) == null && store.PendingCount == 0, "Success clears it");

        // A failure after the task was filed comes back under that task, so it isn't filed twice.
        store.Submitted(2, new NewTaskDraft { Prompt = "second" });
        store.Failed(2, filedTaskId: 9);
        Check(store.Get(null) == null && store.Get(9)?.Prompt == "second", "Filed task's draft comes back under the task");

        // Failure doesn't overwrite something else you were drafting there; it stays pending instead.
        store.Put(new NewTaskDraft { Prompt = "typing something else" });
        store.Submitted(3, new NewTaskDraft { Prompt = "third" });
        Check(store.Get(null) == null, "Submitting from the new-task slot empties it");
        store.Put(new NewTaskDraft { Prompt = "typing something else" });
        store.Failed(3, null);
        Check(store.Get(null).Prompt == "typing something else" && store.PendingCount >= 1, "Failure doesn't clobber another draft");
        store.Dismissed(3);

        // Still launching when SkreetOs closed: the draft comes back on the next start.
        store.Remove(null); store.Remove(9); store.Remove(42);
        store.Submitted(4, new NewTaskDraft { Prompt = "mid-launch" });
        var reopened = new NewTaskDraftStore(path);
        Check(reopened.Get(null)?.Prompt == "mid-launch" && reopened.Get(null).JobId == null && reopened.PendingCount == 0, "In-flight draft restored after a restart");

        // A damaged file is an empty draft, not a crash.
        File.WriteAllText(path, "{not json");
        Check(new NewTaskDraftStore(path).Get(null) == null, "Damaged draft file is ignored");
        Check(new NewTaskDraftStore(null).Get(null) == null, "In-memory store");
    }
}
