using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    public enum CleanAction
    {
        Complete,   // resolve it
        Archive     // save its worktree's work in an archive and remove the folder; an open task is resolved too
    }

    public sealed record CleanSuggestion(TaskItem Task, CleanAction Action, string Reason);

    // What a task's worktree holds, against the branch it came from.
    public enum WorktreeWork { None, Untouched, Merged, Unmerged, Unknown }

    // The task cleaner: finds tasks that look finished and says what to do with each. It only suggests; nothing here
    // changes a task, and MainWindow.TaskCare.cs acts on a suggestion only when you click it.
    public static class TaskCleaner
    {
        public static readonly TimeSpan Settled = TimeSpan.FromDays(1);   // a finished task you may still be checking is left alone this long
        public static readonly TimeSpan Stale = TimeSpan.FromDays(7);     // work waiting in QA this long is offered for archiving

        // One task, or null when it doesn't look finished. busy: its agent is working. inUse: something has its worktree open.
        // autoClean: finished tasks' worktrees are archived by themselves, so one is only suggested if that hasn't worked.
        public static CleanSuggestion Suggest(TaskItem t, WorktreeWork work, bool busy, bool inUse, bool needsYou, bool autoClean, DateTime nowUtc)
        {
            if (busy || needsYou || t.Pinned) return null;
            if (t.IsClosed)
            {
                var closed = nowUtc - (t.ClosedUtc ?? t.UpdatedUtc);
                if (t.Worktree == null || inUse || closed < (autoClean ? Settled : WorktreeJanitor.Grace)) return null;
                return new(t, CleanAction.Archive, $"{(t.Status == TaskState.Resolved ? "Resolved" : "Cancelled")} {Span(closed)} ago, but its worktree is still on disk");
            }
            if (t.Status != TaskState.Qa || t.NextSchedule != null) return null;   // only QA means an agent finished
            var idle = nowUtc - t.Agents.Select(a => a.UpdatedUtc).Append(t.UpdatedUtc).Max();
            return work switch
            {
                WorktreeWork.Merged => new(t, CleanAction.Complete, $"In QA, and its work is already merged into {t.BaseBranch ?? "its base"}"),
                WorktreeWork.None when idle >= Settled => new(t, CleanAction.Complete, "In QA, with nothing new for " + Span(idle)),
                WorktreeWork.Untouched when idle >= Settled => new(t, CleanAction.Complete, $"In QA for {Span(idle)}, and its worktree has no changes"),
                WorktreeWork.Unmerged when idle >= Stale && !inUse => new(t, CleanAction.Archive, $"In QA with unmerged work, untouched for {Span(idle)}. Archiving saves the work"),
                _ => null   // unmerged work you may still want to review, or git couldn't say
            };
        }

        // Asks git what's in a task's worktree (blocking: call it off the UI thread). Unknown if anything fails.
        public static WorktreeWork Look(TaskItem t)
        {
            if (t.Worktree == null) return WorktreeWork.None;
            if (!System.IO.Directory.Exists(t.Worktree)) return WorktreeWork.Unknown;
            var status = Git.Run(t.Worktree, "status", "--porcelain", "--untracked-files=all");
            if (!status.Ok || Git.Head(t.Worktree) is not string head) return WorktreeWork.Unknown;
            if (status.Out.Trim() != "") return WorktreeWork.Unmerged;
            if (head == t.BaseCommit) return WorktreeWork.Untouched;
            if ((t.BaseBranch ?? t.BaseCommit) is not string into) return WorktreeWork.Unknown;
            return Git.Run(t.Worktree, "merge-base", "--is-ancestor", "HEAD", into).Code switch { 0 => WorktreeWork.Merged, 1 => WorktreeWork.Unmerged, _ => WorktreeWork.Unknown };
        }

        static string Span(TimeSpan t) =>
            t.TotalDays >= 2 ? (int)t.TotalDays + " days" : t.TotalDays >= 1 ? "a day" : t.TotalHours >= 2 ? (int)t.TotalHours + " hours" : "an hour";
    }
}
