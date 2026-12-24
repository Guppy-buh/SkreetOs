using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // An agent wasn't started because its task still waits on another one. The person can start it anyway.
    public sealed class TaskWaitingException(string message) : InvalidOperationException(message);

    // What it means that a task waits on others, for Windows, the hub and what the hub shows of other computers. A task waits until every one of
    // them is Resolved: work in QA isn't accepted yet, and reopening one makes the task wait again. A cancelled one will never be
    // resolved, so that needs attention: take it off the list, or start anyway. Nothing starts by itself when the wait is over.
    internal static class TaskDependencies
    {
        public static List<TaskLink> Open(TaskItem t) => t?.WaitsOn.Where(d => d.Status != TaskState.Resolved).ToList() ?? new();

        // The card's line, or null. A closed task doesn't wait for anything.
        public static RemoteWaits Line(TaskItem t) => t == null || t.IsClosed ? null : Line(t.WaitsOn.Select(d => (d.Key, d.Status.ToString())));

        // Status null: a task that isn't in this copy (yet).
        public static RemoteWaits Line(IEnumerable<(string Key, string Status)> on)
        {
            var open = on.Where(d => d.Status != nameof(TaskState.Resolved)).ToList();
            if (open.Count == 0) return null;
            bool cancelled = open.Any(d => d.Status == nameof(TaskState.Cancelled));
            int missing = open.Count(d => d.Status == null);
            var names = open.Where(d => d.Status != null).Select(d => d.Key + (d.Status == nameof(TaskState.Cancelled) ? " (cancelled)" : "")).ToList();
            if (missing > 0) names.Add(missing == 1 ? "a task that isn't here yet" : missing + " tasks that aren't here yet");
            return new("Waits on " + string.Join(", ", names) + (cancelled ? " · needs attention" : ""), cancelled);
        }

        // Why an agent shouldn't start on it now, or null. Also for a closed task: starting an agent reopens it.
        public static string Problem(TaskItem t) => Problem(t?.Key, Open(t));

        public static string Problem(string key, IReadOnlyList<TaskLink> open) =>
            open.Count == 0 ? null : $"{key ?? "This task"} still waits on {And(open.Select(d => $"{d.Key} ({TaskRules.StatusName(d.Status)})").ToList())}.";

        // Alert for a schedule: those run also while the task waits. No statuses, so the same card isn't raised again for each step of the other task.
        public static string ScheduleNote(TaskItem t) =>
            Open(t) is { Count: > 0 } open ? $"{t.Key}'s schedule started its agent while it still waits on {And(open.Select(d => d.Key).ToList())}." : null;

        // For the orchestrator's snapshot. All of them, since set_dependencies replaces the whole list.
        public static string ForOrchestrator(TaskItem t) =>
            t.WaitsOn.Count == 0 ? "" : (Open(t).Count > 0 ? " · waits on " : " · no longer waiting; depends on ") +
                string.Join(", ", t.WaitsOn.Select(d => $"{d.Key} [{TaskRules.StatusName(d.Status)}{(d.Status == TaskState.Cancelled ? ", needs attention" : "")}]"));

        // The orchestrator's set_dependencies, on both hosts. A key it made up changes nothing.
        public static string Execute(SkreetStore store, OrchestratorAction a)
        {
            if (store == null) return "✗ The task database is unavailable";
            if (store.TaskIdForKey(a.TaskKey) is not long task) return "✗ No task " + a.TaskKey;
            if (a.WaitsOn is not { } keys) return $"✗ {a.TaskKey} wasn't changed: no clear list of tasks to wait on";   // only an empty list clears
            var ids = new List<long>();
            foreach (var key in keys)
            {
                if (store.TaskIdForKey(key) is not long id) return $"✗ {a.TaskKey} wasn't changed: there's no task {key}";
                ids.Add(id);
            }
            if (store.SetDependencies(task, ids) is string why) return $"✗ {a.TaskKey} wasn't changed: {why}";
            return ids.Count == 0 ? $"✓ {a.TaskKey} doesn't wait on anything now" : $"✓ {a.TaskKey} depends on {string.Join(", ", keys)}";
        }

        static string And(IReadOnlyList<string> names) => names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
    }
}
