using SkreetOs;

// The task state machine (Domain.cs): every from → to pair, for the person (UI, phone, orchestrator) and for automatic
// moves (an agent starting or finishing), and the refusal messages naming the allowed moves.
// Also compiled into the Linux checks (linux/tests).
static class TaskMoveTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Task moves: " + message);
    }

    const TaskState B = TaskState.Backlog, P = TaskState.InProgress, Q = TaskState.Qa, R = TaskState.Resolved, C = TaskState.Cancelled;

    // The whole table, as allowed for the person. Automatic moves are the same except that closed tasks stay closed.
    static readonly Dictionary<TaskState, TaskState[]> Expected = new()
    {
        [B] = new[] { P, R, C },
        [P] = new[] { B, Q, R, C },
        [Q] = new[] { P, R, C },
        [R] = new[] { B, P },
        [C] = new[] { B, P },
    };

    public static void Run()
    {
        foreach (var from in Enum.GetValues<TaskState>())
            foreach (var to in Enum.GetValues<TaskState>())
            {
                bool user = Expected[from].Contains(to);
                bool auto = user && !Domain.IsClosed(from);
                Check(Domain.CanMove(from, to, byUser: true) == user, $"{from} → {to} by the person should be {(user ? "allowed" : "refused")}");
                Check(Domain.CanMove(from, to, byUser: false) == auto, $"{from} → {to} automatically should be {(auto ? "allowed" : "refused")}");
            }

        // Reopening: Resolved and Cancelled go back to In progress or Backlog, never straight to QA or to each other.
        foreach (var closed in new[] { R, C })
        {
            Check(Domain.MovesFrom(closed, byUser: true).SequenceEqual(new[] { B, P }), closed + " reopens to Backlog or In progress");
            Check(Domain.MovesFrom(closed, byUser: false).Count == 0, closed + " stays closed for automatic moves");
        }
        Check(Domain.MovesFrom(P, byUser: true).SequenceEqual(new[] { B, Q, R, C }), "MovesFrom keeps board order");

        // Messages name the allowed moves.
        var skip = Domain.CantMove("SKR-1", B, Q, byUser: true);
        Check(skip == "SKR-1 can't move to QA from Backlog. From Backlog it can move to In progress, Resolved or Cancelled.", "Skip message: " + skip);
        var sideways = Domain.CantMove("SKR-2", R, C, byUser: true);
        Check(sideways == "SKR-2 can't move to Cancelled from Resolved. From Resolved it can move to Backlog or In progress.", "Closed message: " + sideways);
        var auto2 = Domain.CantMove("SKR-3", R, P, byUser: false);
        Check(auto2.Contains("Only you can reopen a Resolved task (to Backlog or In progress)"), "Automatic reopen message: " + auto2);
        Check(Domain.CantMove("SKR-4", Q, Q, byUser: true) == "SKR-4 is already in QA.", "Same status message");
        Check(Domain.CantMove(null, Q, B, byUser: true).StartsWith("That task can't move to Backlog from QA."), "Message without a key");
        Check(Domain.CantMove("SKR-5", R, P, byUser: true).Contains("couldn't be moved"), "An allowed move that failed says so");
    }

    // The store applies the same rules and keeps closed_at right when reopening. store: an open SkreetStore; project: its id.
    public static void RunStore(SkreetStore store, long project)
    {
        foreach (var closed in new[] { R, C })
            foreach (var reopen in new[] { P, B })
            {
                var id = store.CreateTask(project, $"Reopen {closed} to {reopen}").Id;
                Check(store.MoveTask(id, P, byUser: false), "Start");
                Check(store.CloseTask(id, closed, byUser: true) != null, "Close to " + closed);
                Check(store.GetTask(id).IsClosed, closed + " is closed");
                Check(!store.MoveTask(id, reopen, byUser: false), $"Automatic {closed} → {reopen} refused");
                Check(!store.MoveTask(id, Q, byUser: true), $"{closed} → QA refused");
                Check(store.MoveTask(id, reopen, byUser: true), $"{closed} → {reopen} by the person");
                var t = store.GetTask(id);
                Check(t.Status == reopen && !t.IsClosed, $"{closed} → {reopen} leaves it open in {reopen}");
            }
    }
}
