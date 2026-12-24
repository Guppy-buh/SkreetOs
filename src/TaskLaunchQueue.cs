using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SkreetOs
{
    public enum LaunchState { Queued, MakingWorktree, Launching, Failed, Done }

    // One New task submission working its way through the queue. Steps that already succeeded (Filed, WorktreeReady)
    // are remembered, so Retry picks up where it failed instead of filing the task twice.
    public sealed class LaunchJob
    {
        public long Id { get; init; }
        public NewTaskRequest Request { get; init; }
        public NewTaskDraft Draft { get; init; }        // what the sheet held, to restore on failure; null = not from the sheet
        public LaunchState State { get; internal set; } = LaunchState.Queued;
        public string Error { get; internal set; }
        public DateTime FinishedUtc { get; internal set; }

        // Filled in by the steps as they go.
        public long? TaskId { get; set; }
        public string TaskKey { get; set; }
        public string Repo { get; set; }
        public (string Path, string Branch, string BaseBranch, string BaseCommit)? Worktree { get; set; }   // made, maybe not yet saved
        public bool Scheduled { get; set; }
        public bool Filed { get; internal set; }
        public bool WorktreeReady { get; internal set; }
        public bool Launched { get; internal set; }
        public bool Waiting { get; internal set; }      // it failed because its task waits on others: Retry can start it anyway
        internal bool Retried, Owed;
        internal bool StartWaiting;                    // you said to start it anyway; used up at the next look
        HashSet<long> accepted = new();                // the tasks it waited on when you said so
        public bool MakesWorktree => Request.Worktree || Owed;
        internal void MayGoOn() { if (!Retried && Request.Halted?.Invoke() is string why) throw new InvalidOperationException(why + "."); }

        // An agent that starts now, on a task that waits on others, needs your word for it (TaskDependencies.cs). Schedules don't: they run and tell you.
        internal void MayStart()
        {
            if (!Request.Launch || Request.StartUtc != null || (TaskId ?? Request.TaskId) is not long id) return;
            // Not through Try: a database that can't be read now must not look like a task that doesn't wait. Retry looks again.
            var task = SkreetStore.Shared?.GetTask(id);
            var open = TaskDependencies.Open(task);
            // Your word is for what it waits on now, not for what is added or reopened before a later Retry.
            if (StartWaiting) (accepted, StartWaiting) = (open.Select(d => d.Id).ToHashSet(), false);
            if (open.Any(d => !accepted.Contains(d.Id))) throw new TaskWaitingException(TaskDependencies.Problem(task));
        }

        public string Label => (TaskKey != null ? TaskKey + " · " : "") + Util.OneLine(Request.Title ?? Request.Prompt ?? "New task", 70);

        internal TaskCompletionSource<bool> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Completes with true once the job is Done, false when it fails (a retry gets a fresh one).
        public Task<bool> Completion => Finished.Task;
    }

    // What the queue does for each job. File runs until it succeeds once; NeedsWorktree/MakeWorktree until a worktree
    // exists; Launch once. Each throws to fail the job with its message.
    public sealed class LaunchSteps
    {
        public Func<LaunchJob, Task> File { get; init; } = _ => Task.CompletedTask;
        public Func<LaunchJob, bool> NeedsWorktree { get; init; } = _ => false;
        public Func<LaunchJob, Task> MakeWorktree { get; init; } = _ => Task.CompletedTask;
        public Func<LaunchJob, Task> Launch { get; init; } = _ => Task.CompletedTask;
    }

    // New task submissions, run one at a time in the order they came in, so two worktrees are never made at once
    // (git worktree add and branch naming would race). The sheet closes as soon as a job is queued; the task rail
    // shows each job's state (MainWindow.Tasks.cs). Done jobs are pruned after a while; failed ones stay for Retry.
    public sealed class TaskLaunchQueue
    {
        readonly LaunchSteps steps;
        readonly object gate = new();
        readonly List<LaunchJob> jobs = new();
        long nextId = 1;
        bool pumping;

        public TaskLaunchQueue(LaunchSteps steps) => this.steps = steps;

        // Raised on whatever thread ran the step (the UI thread in the app: the steps await on it).
        public event Action Changed;
        public event Action<LaunchJob> Succeeded;
        public event Action<LaunchJob> Failed;

        public IReadOnlyList<LaunchJob> Jobs { get { lock (gate) return jobs.ToList(); } }
        public bool Busy { get { lock (gate) return pumping; } }

        // An agent for that task is on its way. It isn't among the agents yet, so whoever looks there only would start a second one beside it.
        // One for later only makes a schedule now.
        public bool Starting(long task) { lock (gate) return jobs.Any(j => j.Request.Launch && j.Request.StartUtc == null && (j.TaskId ?? j.Request.TaskId) == task && (j.State is LaunchState.Queued or LaunchState.MakingWorktree or LaunchState.Launching)); }

        // Its worktree was asked for, but isn't there yet: making it failed, or the task was filed for later. Starting its agent has to make
        // it first, not go without. In the database, so a restart doesn't forget it; owed is for when that can't be written.
        public bool OwesWorktree(long task)
        {
            bool saved = false;
            SkreetStore.Try(s => saved = s.OwesWorktree(task));
            lock (gate) return saved || owed.Contains(task);
        }
        readonly HashSet<long> owed = new();

        void Owe(long task, bool owes)
        {
            bool kept = false;
            SkreetStore.Try(s => { s.OweWorktree(task, owes); kept = true; });
            // Not both: the database knows when the worktree came another way (restored from an archive), this list doesn't.
            lock (gate) { if (owes && !kept) owed.Add(task); else owed.Remove(task); }
        }

        public LaunchJob Enqueue(NewTaskRequest request, NewTaskDraft draft = null)
        {
            LaunchJob job;
            lock (gate)
            {
                job = new LaunchJob { Id = nextId++, Request = request, Draft = draft, StartWaiting = request.StartWaiting };
                // Resubmitting an edited failed job replaces its row.
                if (draft?.JobId is long old) jobs.RemoveAll(j => j.Id == old && j.State == LaunchState.Failed);
                jobs.Add(job);
            }
            Raise();
            Pump();
            return job;
        }

        // startWaiting: also if its task still waits on others.
        public bool Retry(long id, bool startWaiting = false)
        {
            lock (gate)
            {
                var job = jobs.FirstOrDefault(j => j.Id == id);
                if (job == null || job.State != LaunchState.Failed) return false;
                job.State = LaunchState.Queued;
                job.Error = null;
                job.Retried = true;
                job.Waiting = false;
                job.StartWaiting |= startWaiting;
                job.Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
                // back of the line, behind anything submitted meanwhile
                jobs.Remove(job);
                jobs.Add(job);
            }
            Raise();
            Pump();
            return true;
        }

        // Removes a finished (Done or Failed) job's row. A queued or running one can't be dismissed.
        public bool Dismiss(long id)
        {
            bool removed;
            lock (gate) removed = jobs.RemoveAll(j => j.Id == id && (j.State == LaunchState.Done || j.State == LaunchState.Failed)) > 0;
            if (removed) Raise();
            return removed;
        }

        // Drops Done rows older than maxAge.
        public bool Prune(TimeSpan maxAge, DateTime nowUtc)
        {
            bool removed;
            lock (gate) removed = jobs.RemoveAll(j => j.State == LaunchState.Done && nowUtc - j.FinishedUtc > maxAge) > 0;
            if (removed) Raise();
            return removed;
        }

        async void Pump()
        {
            lock (gate)
            {
                if (pumping) return;
                pumping = true;
            }
            try
            {
                // Never runs inside the caller: the sheet has closed (and handed focus back) before any step starts.
                await Task.Yield();
                while (true)
                {
                    LaunchJob job;
                    lock (gate)
                    {
                        job = jobs.FirstOrDefault(j => j.State == LaunchState.Queued);
                        if (job == null) { pumping = false; return; }
                    }
                    await Run(job);
                }
            }
            catch
            {
                lock (gate) pumping = false;   // Run catches everything; this only guards the loop itself
            }
        }

        async Task Run(LaunchJob job)
        {
            try
            {
                job.MayGoOn();
                job.MayStart();   // before it's filed: that reopens a closed task and saves the prompt
                // Now, not when it was queued: the job before it may have failed to make the worktree.
                if (!job.WorktreeReady) job.Owed = job.Request.OwedWorktree && (job.TaskId ?? job.Request.TaskId) is long old && OwesWorktree(old);
                if (!job.Filed) { await steps.File(job); job.Filed = true; }
                if (!job.WorktreeReady)
                {
                    if ((job.MakesWorktree || job.Request.WorktreeLater) && job.TaskId is long wants) Owe(wants, true);   // before it's made: SkreetOs may be closed meanwhile
                    if (steps.NeedsWorktree(job))
                    {
                        Set(job, LaunchState.MakingWorktree);
                        await steps.MakeWorktree(job);
                    }
                    job.WorktreeReady = true;
                    if (!job.Request.WorktreeLater && job.TaskId is long has) Owe(has, false);   // it has one, or you chose to go without
                }
                if (!job.Launched)
                {
                    job.MayGoOn();   // a worktree may have taken a while
                    job.MayStart();
                    Set(job, LaunchState.Launching);
                    await steps.Launch(job);
                    job.Launched = true;
                }
            }
            catch (Exception ex)
            {
                job.Error = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                job.Waiting = ex is TaskWaitingException;
                job.FinishedUtc = DateTime.UtcNow;
                if (job.MakesWorktree && !job.WorktreeReady && job.TaskId is long without) Owe(without, true);
                Set(job, LaunchState.Failed);
                try { Failed?.Invoke(job); } catch { }
                job.Finished.TrySetResult(false);
                return;
            }
            job.FinishedUtc = DateTime.UtcNow;
            Set(job, LaunchState.Done);
            try { Succeeded?.Invoke(job); } catch { }
            job.Finished.TrySetResult(true);
        }

        void Set(LaunchJob job, LaunchState state)
        {
            lock (gate) job.State = state;
            Raise();
        }

        void Raise()
        {
            try { Changed?.Invoke(); } catch { }
        }
    }
}
