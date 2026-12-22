using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // Pure rules for tasks, agent runs and status readings (no UI, no files), after Kairos IDE's domain package.
    // Everything here is deterministic and covered by tests\Program.cs.

    // A task's status. Resolved and Cancelled are closed; only you (or the orchestrator, on your word) can reopen a closed task.
    public enum TaskState { Backlog, InProgress, Qa, Resolved, Cancelled }

    // One CLI run (a turn, or later a live terminal session):
    //   Created → Starting → Running ⇄ WaitingInput / WaitingApproval / Blocked → Completed / Failed / Cancelled
    public enum RunState { Created, Starting, Running, WaitingInput, WaitingApproval, Blocked, Completed, Failed, Cancelled }

    // Where a status reading came from, most trusted last. A reading only counts until it expires (Domain.Ttl).
    public enum ObservationSource { Heuristic = 1, Process = 2, Stream = 3, Hook = 4 }

    public record StatusObservation(ObservationSource Source, RunState State, DateTime AtUtc, string Detail = null);

    public static class Domain
    {
        public static readonly string[] Priorities = { "critical", "high", "medium", "low" };

        // ---------------- tasks ----------------
        static readonly Dictionary<TaskState, TaskState[]> TaskMoves = new()
        {
            [TaskState.Backlog] = new[] { TaskState.InProgress, TaskState.Resolved, TaskState.Cancelled },
            [TaskState.InProgress] = new[] { TaskState.Backlog, TaskState.Qa, TaskState.Resolved, TaskState.Cancelled },
            [TaskState.Qa] = new[] { TaskState.InProgress, TaskState.Resolved, TaskState.Cancelled },
            [TaskState.Resolved] = new[] { TaskState.Backlog, TaskState.InProgress },   // reopen: byUser only
            [TaskState.Cancelled] = new[] { TaskState.Backlog, TaskState.InProgress },  // reopen: byUser only
        };

        public static bool IsClosed(TaskState s) => s == TaskState.Resolved || s == TaskState.Cancelled;

        // byUser: the move is asked for by the person, from the UI, the phone or the orchestrator (which acts only on the
        // person's messages). Automatic moves (an agent starting or finishing) never reopen a closed task.
        public static bool CanMove(TaskState from, TaskState to, bool byUser) =>
            from != to && TaskMoves[from].Contains(to) && (!IsClosed(from) || byUser);

        // Where a task can go from its current status, in board order.
        public static IReadOnlyList<TaskState> MovesFrom(TaskState from, bool byUser) =>
            Enum.GetValues<TaskState>().Where(to => CanMove(from, to, byUser)).ToList();

        public static string StatusName(TaskState s) => s switch
        {
            TaskState.InProgress => "In progress",
            TaskState.Qa => "QA",
            _ => s.ToString()
        };

        // Why a task (key) didn't move from → to, naming the moves that are allowed from where it is.
        public static string CantMove(string key, TaskState from, TaskState to, bool byUser)
        {
            string who = string.IsNullOrEmpty(key) ? "That task" : key;
            if (from == to) return $"{who} is already in {StatusName(to)}.";
            if (CanMove(from, to, byUser)) return $"{who} couldn't be moved to {StatusName(to)}. It may have changed meanwhile; try again.";
            var allowed = MovesFrom(from, byUser);
            string reason = $"{who} can't move to {StatusName(to)} from {StatusName(from)}.";
            if (allowed.Count == 0)
                return reason + (IsClosed(from) ? $" Only you can reopen a {StatusName(from)} task (to {Join(TaskMoves[from])})." : "");
            return reason + $" From {StatusName(from)} it can move to {Join(allowed)}.";
        }

        static string Join(IReadOnlyList<TaskState> states)
        {
            var names = states.Select(StatusName).ToList();
            return names.Count <= 1 ? string.Concat(names) : string.Join(", ", names.Take(names.Count - 1)) + " or " + names[^1];
        }

        // ---------------- runs ----------------
        static readonly Dictionary<RunState, RunState[]> RunMoves = new()
        {
            [RunState.Created] = new[] { RunState.Starting, RunState.Failed, RunState.Cancelled },
            [RunState.Starting] = new[] { RunState.Running, RunState.WaitingApproval, RunState.WaitingInput, RunState.Completed, RunState.Failed, RunState.Cancelled },
            [RunState.Running] = new[] { RunState.WaitingInput, RunState.WaitingApproval, RunState.Blocked, RunState.Completed, RunState.Failed, RunState.Cancelled },
            [RunState.WaitingInput] = new[] { RunState.Running, RunState.WaitingApproval, RunState.Completed, RunState.Failed, RunState.Cancelled },
            [RunState.WaitingApproval] = new[] { RunState.Running, RunState.WaitingInput, RunState.Blocked, RunState.Completed, RunState.Failed, RunState.Cancelled },
            [RunState.Blocked] = new[] { RunState.Running, RunState.WaitingInput, RunState.Completed, RunState.Failed, RunState.Cancelled },
            [RunState.Completed] = Array.Empty<RunState>(),
            [RunState.Failed] = Array.Empty<RunState>(),
            [RunState.Cancelled] = Array.Empty<RunState>(),
        };

        public static bool IsTerminal(RunState s) => s == RunState.Completed || s == RunState.Failed || s == RunState.Cancelled;
        public static bool CanMove(RunState from, RunState to) => from != to && RunMoves[from].Contains(to);

        // ---------------- status readings ----------------
        public static TimeSpan Ttl(ObservationSource s) => s switch
        {
            ObservationSource.Hook => TimeSpan.FromSeconds(120),
            ObservationSource.Stream => TimeSpan.FromSeconds(300),
            ObservationSource.Process => TimeSpan.FromSeconds(15),
            _ => TimeSpan.FromSeconds(120)
        };

        public static bool Expired(StatusObservation o, DateTime nowUtc) => nowUtc - o.AtUtc > Ttl(o.Source);

        // The reading to believe: the most trusted source that hasn't expired, newest first within a source.
        public static StatusObservation Best(IEnumerable<StatusObservation> readings, DateTime nowUtc) =>
            readings.Where(o => !Expired(o, nowUtc)).OrderByDescending(o => (int)o.Source).ThenByDescending(o => o.AtUtc).FirstOrDefault();
    }

    // Tracks one run: readings propose a state, the run state machine decides. Not thread-safe (use from one thread).
    public sealed class RunTracker
    {
        readonly List<StatusObservation> readings = new();
        public Guid Id { get; } = Guid.NewGuid();   // the turn, for sync (SyncChatState.TurnId)
        public RunState State { get; private set; } = RunState.Created;
        public DateTime SinceUtc { get; private set; } = DateTime.UtcNow;
        public StatusObservation Latest { get; private set; }
        public event Action<RunState, RunState> Moved;   // from, to

        public bool Move(RunState to)
        {
            if (!Domain.CanMove(State, to)) return false;
            var from = State;
            State = to; SinceUtc = DateTime.UtcNow;
            Moved?.Invoke(from, to);
            return true;
        }

        // Adds a reading and moves to whatever the best current reading says, if that move is allowed.
        public RunState Observe(StatusObservation o)
        {
            if (Domain.IsTerminal(State) || o == null) return State;
            readings.Add(o);
            return Resolve(o.AtUtc > DateTime.UtcNow ? o.AtUtc : DateTime.UtcNow);
        }

        // Re-checks after readings expire (call from a timer).
        public RunState Resolve(DateTime nowUtc)
        {
            if (Domain.IsTerminal(State)) return State;
            readings.RemoveAll(r => Domain.Expired(r, nowUtc));
            if (readings.Count > 64) readings.RemoveRange(0, readings.Count - 64);
            var best = Domain.Best(readings, nowUtc);
            if (best == null) return State;
            Latest = best;
            if (best.State != State) Move(best.State);
            return State;
        }

        // The process exited: the run ends here whatever the readings said.
        public void Finish(int exitCode, bool stoppedByUser)
        {
            if (Domain.IsTerminal(State)) return;
            if (State == RunState.Created) Move(RunState.Starting);
            Move(stoppedByUser ? RunState.Cancelled : exitCode == 0 ? RunState.Completed : RunState.Failed);
        }
    }

    // Sort keys for drag-to-reorder lists: a key strictly between two others, without renumbering anything
    // (base-62 fractional keys; keys never end in '0').
    public static class OrderKey
    {
        const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

        // A key between a and b (null a = before everything, null b = after everything). Requires a < b.
        public static string Between(string a, string b)
        {
            a ??= "";
            if (b != null && string.CompareOrdinal(a, b) >= 0) throw new ArgumentException("a must sort before b.");
            return Mid(a, b);
        }

        static int Index(char c)
        {
            var i = Digits.IndexOf(c);
            if (i < 0) throw new ArgumentException("Invalid order key.");
            return i;
        }

        static string Mid(string a, string b)
        {
            if (b != null)
            {
                int n = 0;
                while (n < b.Length && (n < a.Length ? a[n] : '0') == b[n]) n++;
                if (n > 0) return b.Substring(0, n) + Mid(a.Length > n ? a.Substring(n) : "", b.Substring(n));
            }
            int da = a.Length > 0 ? Index(a[0]) : 0;
            int db = b != null ? Index(b[0]) : Digits.Length;
            if (db - da > 1) return Digits[(da + db) / 2].ToString();
            if (b != null && b.Length > 1) return b.Substring(0, 1);
            return Digits[da] + Mid(a.Length > 0 ? a.Substring(1) : "", null);
        }
    }
}
