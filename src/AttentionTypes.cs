using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SkreetOs
{
    // Shared types for Phase 5 (after Kairos IDE's approvals, NEEDS-YOU cards and project orchestrator; ideas only):
    //   · Approvals.cs: a Claude turn's permission request waits for your answer (Allow once / Always / Deny) mid-turn.
    //   · Orchestrator.cs: one project-level chat that sees every task and agent and acts through SkreetOs actions.
    //   · NEEDS-YOU items: things only you can decide, raised by the orchestrator or by agents, kept in the database.

    public enum ApprovalRisk { Low, Medium, High }

    public enum ApprovalChoice
    {
        AllowOnce,     // this one call
        AllowSession,  // this call, and the same kind for the rest of this chat session (Claude's own suggested rules)
        Deny,          // Claude is told no and carries on
        DenyAndStop    // Claude is told no and its turn stops
    }

    // One permission request from a running Claude turn (hook → StatusPipe → Approvals).
    public sealed record ApprovalRequest(
        string Id,                          // unique per request
        string Token,                       // the turn's hook token: ChatPane.HookToken tells which pane asked
        string SessionId,
        string Tool,                        // Bash, Write, Edit, WebFetch, mcp__…
        string Summary,                     // one line: "Run npm test", "Edit Program.cs", "Fetch github.com"
        string Detail,                      // the command, path or URL in full (capped at a few KB)
        string Folder,                      // the turn's working folder (hook cwd)
        IReadOnlyList<string> Suggestions,  // rules "Always" would add, e.g. "Bash(npm test)"; may be empty
        ApprovalRisk Risk,
        string RiskReason,                  // why, in a few words: "deletes files", "pushes to a remote", "outside the project"
        DateTime AtUtc,
        DateTime ExpiresUtc);               // after this the hook gives up and Claude's normal rule applies (denied in -p)

    // Something only you can decide. Raised by the orchestrator (NEEDS-YOU lines), or by SkreetOs itself.
    public sealed record NeedsYouItem(
        long Id,
        long? TaskId,
        string TaskKey,                     // e.g. "SKR-12"; null = not about one task
        string Agent,                       // who raised it: "orchestrator", a pane/agent name
        string Reason,                      // short tag: decision, blocked, review, credentials, question
        string Text,                        // one or two sentences for you
        DateTime CreatedUtc,
        DateTime? ResolvedUtc);

    // One message in the orchestrator chat.
    public sealed record OrchestratorMessage(
        long Id,
        string Role,                        // "user", "orchestrator", "action" (an action it ran, with its result), "watch" (a watcher turn's note)
        string Text,
        DateTime AtUtc);

    // One action the orchestrator asked for. Type is one of OrchestratorActions.Types.
    public sealed record OrchestratorAction(
        string Type,
        string TaskKey = null,
        string Title = null,
        string Prompt = null,
        string Folder = null,
        string Provider = null,
        string Priority = null,
        string Status = null,
        string When = null,                 // ISO-8601 local time for schedule
        string Reason = null,
        string Text = null,
        bool? Worktree = null,              // create_task: its own git worktree; null = yes, if the folder can have one
        IReadOnlyList<string> WaitsOn = null,   // set_dependencies: the keys of all tasks it waits for; empty = none, null = the model didn't say
        bool? StartAnyway = null);          // launch_agent: the person asked to start it although it waits on others

    public static class OrchestratorActions
    {
        public const string CreateTask = "create_task";    // Title, Prompt, Folder?, Priority?, Provider?; Status "launch" starts an agent now; Worktree?
        public const string LaunchAgent = "launch_agent";  // TaskKey, Prompt, Provider?, StartAnyway?
        public const string MessageAgent = "message_agent";// TaskKey, Text: a follow-up to the task's open pane
        public const string MoveTask = "move_task";        // TaskKey, Status (backlog, in_progress, qa, resolved, cancelled)
        public const string Schedule = "schedule";         // TaskKey, When, Prompt
        public const string SetDependencies = "set_dependencies";   // TaskKey, WaitsOn (TaskDependencies.cs)
        public const string NeedsYou = "needs_you";        // TaskKey?, Reason, Text
        public static readonly string[] Types = { CreateTask, LaunchAgent, MessageAgent, MoveTask, Schedule, SetDependencies, NeedsYou };
    }

    // What the orchestrator can see and do. MainWindow implements it; tests use a fake. Called on the UI thread.
    public interface IOrchestratorHost
    {
        string Snapshot();                                   // tasks, their agents and states, open NEEDS-YOU items, as compact text
        Task<string> Execute(OrchestratorAction action);     // runs one action; returns a one-line result ("Created SKR-14", "No task SKR-9")
    }

    // Something that happened to an agent, for the orchestrator's watcher.
    public sealed record AttentionEvent(
        string Kind,                        // "turn_done", "question", "error", "approval"
        long? TaskId,
        string TaskKey,
        string Agent,
        string Text,                        // the last reply's gist, the question or the error
        DateTime AtUtc);
}
