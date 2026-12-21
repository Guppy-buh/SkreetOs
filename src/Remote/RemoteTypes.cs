using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SkreetOs
{
    // What the phone web app sees and does (RemoteServer.cs serves it, src\Web draws it). Records go out as camelCase
    // JSON. Nothing here may carry a secret: no hook tokens, pairing codes or device tokens.
    public sealed record RemoteTaskAgent(string Text, string Tone, string AgentId);   // AgentId: its open pane, or null
    public sealed record RemoteTask(long Id, string Key, string Title, string Status, string Priority, bool Pinned, string Project,
                                    string Branch, string Schedule, IReadOnlyList<string> Moves, IReadOnlyList<RemoteTaskAgent> Agents);
    public sealed record RemoteTaskDetail(long Id, string Prompt, string Summary, string Folder);
    // What a task's agent changed in its worktree (RemoteDiffs.cs). Id stands for the file when asking for its diff.
    // Kind: added · modified · deleted · renamed (from OldPath). Note: "binary" or "large" when there's no text to show.
    public sealed record RemoteChange(string Id, string Path, string OldPath, string Kind, int Added, int Removed, string Note);
    // Files, Added and Removed count everything, even when Changes is cut short. Problem: why it couldn't be read, or null.
    public sealed record RemoteChanges(string Branch, string BaseBranch, int Files, int Added, int Removed, IReadOnlyList<RemoteChange> Changes, string Problem);
    // Note: shown instead of Lines when there are none. More: the diff was cut short.
    public sealed record RemoteDiff(RemoteChange File, IReadOnlyList<DiffLine> Lines, bool More, string Note);
    // Rev changes whenever the chat does, so an open chat knows when to fetch its messages again.
    public sealed record RemoteAgent(string Id, string Name, string Tool, string Title, string Tone, string State, string Activity,
                                     string Folder, long? TaskId, string TaskKey, int Queued, string Rev);
    public sealed record RemoteMessage(string Role, string Who, string Text, IReadOnlyList<string> Tools, DateTime? AtUtc);
    public sealed record RemoteNeed(long Id, long? TaskId, string TaskKey, string Agent, string Reason, string Text, DateTime AtUtc);
    public sealed record RemoteApproval(string Id, string AgentId, string Agent, string Tool, string Summary, string Detail, string Folder,
                                        string Risk, string RiskReason, bool CanStop, DateTime ExpiresUtc);
    public sealed record RemoteOrchestrator(bool Busy, bool Watching, IReadOnlyList<RemoteMessage> Messages);
    public sealed record RemoteProvider(string Id, string Name);
    public sealed record RemoteOptions(IReadOnlyList<string> Folders, string Folder, IReadOnlyList<RemoteProvider> Providers, string Provider,
                                       bool AnyFolder = false);   // AnyFolder: a folder may be typed in (the Linux app, whose only window this is)

    public sealed record RemoteState(IReadOnlyList<RemoteTask> Tasks, IReadOnlyList<RemoteAgent> Agents, IReadOnlyList<RemoteNeed> Needs,
                                     IReadOnlyList<RemoteApproval> Approvals, RemoteOrchestrator Orchestrator, RemoteOptions Options);

    public sealed record RemoteNewTask(string Title, string Prompt, string Folder, string Priority, string Provider, bool Launch, bool Worktree,
                                       IReadOnlyList<string> Files = null);   // Files: full paths of what the phone uploaded for its agent

    // Message is for the person: what happened, or why it couldn't. AgentId: the agent that was started, if it's open already.
    // Folder: the project folder that was made.
    public sealed record RemoteResult(bool Ok, string Message, string AgentId = null, string Folder = null);

    // The phone's second interface, /api/v2 (docs/SYNC.md 7.8): the other computers of a hub's profile, to look at only. Everything is named by
    // its uid. The hub's own tasks and agents stay in the types above, which is where you can do something with them.
    // Here: the hub itself. Since: when it connected. CopiedUtc: how new the copy is. ChatText: its messages are copied. Notice: what's missing.
    public sealed record RemoteComputer(string Uid, string Name, bool Here, bool Online, DateTime? SinceUtc, DateTime? LastSeenUtc, DateTime? CopiedUtc, bool ChatText, string Notice = null);
    public sealed record RemoteOtherAgent(string Text, string Tone, string ChatUid);
    public sealed record RemoteOtherTask(string Uid, string Owner, string Key, string Title, string Status, string Priority, bool Pinned, string Project,
                                         string Branch, string Schedule, IReadOnlyList<RemoteOtherAgent> Agents);
    public sealed record RemoteOtherTaskDetail(string Uid, string Prompt, string Summary, string Folder);
    // Rev: null = there are no messages of it here. Tone: null = its computer isn't connected, or the chat isn't open there.
    public sealed record RemoteOtherChat(string Uid, string Owner, string Name, string Tool, string Title, string Tone, string State, string Activity,
                                         string TaskUid, string TaskKey, int Queued, string Rev, DateTime LastActiveUtc);
    // First: the number of the first of these; ask for what's before it when Earlier says there's more.
    public sealed record RemoteOtherMessages(long First, bool Earlier, IReadOnlyList<RemoteMessage> Messages);
    public sealed record RemoteOtherNeed(string Uid, string Owner, string TaskUid, string TaskKey, string Agent, string Reason, string Text, DateTime AtUtc);
    public sealed record RemoteOtherApproval(string Id, string Owner, string ChatUid, string Agent, string Tool, string Summary, string Detail, string Folder,
                                             string Risk, string RiskReason, DateTime ExpiresUtc);
    public sealed record RemoteOthers(IReadOnlyList<RemoteComputer> Computers, IReadOnlyList<RemoteOtherTask> Tasks, IReadOnlyList<RemoteOtherChat> Chats,
                                      IReadOnlyList<RemoteOtherNeed> Needs, IReadOnlyList<RemoteOtherApproval> Approvals);

    // Only a hub has one (Sync\SyncView.cs). Called from server threads.
    public interface IRemoteComputers
    {
        event Action Changed;                                                  // on any thread
        RemoteOthers State();
        RemoteOtherTaskDetail Task(string uid);                                // null = no such task
        RemoteOtherMessages Messages(string chatUid, long? before = null);     // null = no such chat, or no messages of it here
    }

    // MainWindow implements it (MainWindow.Remote.cs), and so does the Linux app (linux/app/WebHost.cs); tests use a fake. Called from server threads: the host marshals.
    public interface IRemoteHost
    {
        Task<RemoteState> State();
        Task<RemoteTaskDetail> TaskDetail(long taskId);                       // null = no such task
        Task<RemoteChanges> TaskChanges(long taskId);                         // null = no such task, or no worktree
        Task<RemoteDiff> TaskDiff(long taskId, string fileId);                // null = not one of that task's changed files
        Task<IReadOnlyList<RemoteMessage>> AgentMessages(string agentId);     // null = no such agent
        Task<RemoteResult> CreateTask(RemoteNewTask task);
        Task<RemoteResult> CreateProject(string name);                        // a new, empty project folder
        Task<RemoteResult> MoveTask(long taskId, string to);
        Task<RemoteResult> LaunchTask(long taskId, string provider, string prompt);
        Task<RemoteResult> SendToAgent(string agentId, string text, IReadOnlyList<string> files);   // files: full paths of what the phone uploaded
        Task<RemoteResult> StopAgent(string agentId);
        Task<RemoteResult> SendToOrchestrator(string text);
        Task<RemoteResult> ResolveNeed(long id);
        Task<RemoteResult> AnswerApproval(string id, ApprovalChoice choice);
    }
}
