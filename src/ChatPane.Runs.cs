using System;
using System.Text.Json;

namespace SkreetOs
{
    // Each turn a pane sends is a run (Domain.cs): the CLI's output and Claude Code's status hooks are readings, the run
    // state machine decides the state, and the run is recorded in SkreetOs's history database (Store.cs). A permission
    // request reported by a hook turns the pane "Needs you" right away, instead of when the turn ends.
    public partial class ChatPane
    {
        RunTracker tracker;   // the latest turn's run
        // This turn's own id for the hub (docs/SYNC.md 7.5); null = none is running.
        internal Guid? TurnId => Busy ? tracker?.Id : null;
        string hookToken;     // the latest Claude turn's status-hook token (StatusPipe.cs)

        // The helper model's short label for the latest prompt ("Fixing tab order in settings"); null = none.
        public string StatusPhrase { get; private set; }

        // The task queue item this pane's agent works on, and its agent row (Store.Tasks.cs); null = not a task's agent.
        public long? TaskId { get; set; }
        public long? TaskAgentId { get; set; }

        // Keeps the task's agent row current: its chat id (to reopen it later) and its latest status phrase.
        void UpdateTaskAgent(string sessionId = null, string activity = null)
        {
            if (TaskAgentId is long a && (sessionId != null || activity != null))
                SkreetStore.Try(s => s.UpdateAgent(a, sessionId, activity));
        }

        // What the run's best reading says it's doing, e.g. "Asking permission: Write · notes.md" (null = nothing new).
        public string RunDetail => tracker != null && !Domain.IsTerminal(tracker.State) ? tracker.Latest?.Detail : null;

        RunTracker BeginRun(ChatSession chat, string prompt)
        {
            ReleaseHook();   // the previous turn's hooks and approval cards (ChatPane.Approvals.cs)
            var run = tracker = new RunTracker();
            run.Move(RunState.Starting);
            SaveChat(used: true);
            long? id = null;
            SkreetStore.Try(s => id = s.StartRun(Number, chat.Tool, chat.SessionId));
            // A follow-up to a task's agent puts the task back in progress (from QA or Backlog; closed tasks stay closed).
            if (TaskId is long task) SkreetStore.Try(s => s.MoveTask(task, TaskState.InProgress, byUser: false));
            run.Moved += (from, to) =>
            {
                if (id is long r) SkreetStore.Try(s => s.UpdateRun(r, to, chat.SessionId));
                if (run == tracker) UpdateHeader();
            };
            hookToken = (chat.Tool is "claude" or "codex") && !App.Snapshot
                ? StatusPipe.NewToken(e => Dispatcher.BeginInvoke(new Action(() => OnHook(run, id, e))))
                : null;
            RequestStatusPhrase(prompt, run, id);
            return run;
        }

        // A line of CLI output: the CLI is alive and working.
        void ObserveStream(RunTracker run)
        {
            if (run != tracker) return;
            run.Observe(new StatusObservation(ObservationSource.Stream, RunState.Running, DateTime.UtcNow));
        }

        void OnHook(RunTracker run, long? id, HookEvent e)
        {
            var reading = StatusPipe.Reading(e);
            if (run != tracker || reading == null) return;
            var (state, detail) = reading.Value;
            run.Observe(new StatusObservation(ObservationSource.Hook, state, DateTime.UtcNow, detail));
            if (id is long r)
                SkreetStore.Try(s => s.Event("hook." + e.Event, r, e.Tool == null ? null : JsonSerializer.Serialize(new { tool = e.Tool })));
            if (state == RunState.WaitingApproval) UpdateHeader();
        }

        void EndRun(RunTracker run, int exitCode, bool stoppedByUser)
        {
            if (run == null) return;
            run.Finish(exitCode, stoppedByUser);
            if (run == tracker) { ReleaseHook(); hookToken = null; }
            UpdateTaskAgent(sessionId: Chat.SessionId);
            SaveChat(used: true);
        }

        async void RequestStatusPhrase(string prompt, RunTracker run, long? id)
        {
            var settings = App.Config?.Helpers;
            if (App.Snapshot || settings?.LiveStatus != true) return;
            string phrase = null;
            try { phrase = await HelperModels.StatusPhrase(prompt); } catch { }
            if (phrase == null) return;
            if (id is long r) SkreetStore.Try(s => s.SetRunPhrase(r, phrase));
            if (run != tracker) return;   // a newer prompt gets its own label
            StatusPhrase = phrase;
            UpdateTaskAgent(activity: phrase);
            UpdateHeader();
        }
    }
}
