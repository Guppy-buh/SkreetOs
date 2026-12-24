using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace SkreetOs
{
    // What the phone web app sees and does (RemoteServer.cs serves it, src\Web draws it). Records go out as camelCase
    // JSON. Nothing here may carry a secret: no hook tokens, pairing codes or device tokens.
    // A task that waits on others (TaskDependencies.cs), in words: "Waits on SKR-041". Attention: one of them was cancelled.
    public sealed record RemoteWaits(string Text, bool Attention);
    public sealed record RemoteTaskAgent(string Text, string Tone, string AgentId);   // AgentId: its open pane, or null
    public sealed record RemoteTask(long Id, string Key, string Title, string Status, string Priority, bool Pinned, string Project,
                                    string Branch, string Schedule, IReadOnlyList<string> Moves, IReadOnlyList<RemoteTaskAgent> Agents,
                                    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Uid = null,   // Uid: only on a hub, where /api/v2 knows it by that
                                    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemoteWaits Waits = null);
    public sealed record RemoteTaskDetail(long Id, string Prompt, string Summary, string Folder, RemoteLostWorktree Lost = null);
    // The task's worktree folder is gone, so no agent starts on it. Archive: what's in the archive that can be restored, or null.
    public sealed record RemoteLostWorktree(string Archive);
    // Whether a new task in a folder can have its own worktree, else why not.
    public sealed record RemoteWorktreeChoice(bool Can, string Problem);
    // What a task's agent changed in its worktree (RemoteDiffs.cs). Id stands for the file when asking for its diff.
    // Kind: added · modified · deleted · renamed (from OldPath). Note: "binary" or "large" when there's no text to show.
    public sealed record RemoteChange(string Id, string Path, string OldPath, string Kind, int Added, int Removed, string Note);
    // Files, Added and Removed count everything, even when Changes is cut short. Problem: why it couldn't be read, or null.
    public sealed record RemoteChanges(string Branch, string BaseBranch, int Files, int Added, int Removed, IReadOnlyList<RemoteChange> Changes, string Problem);
    // Note: shown instead of Lines when there are none. More: the diff was cut short.
    public sealed record RemoteDiff(RemoteChange File, IReadOnlyList<DiffLine> Lines, bool More, string Note);
    // Rev changes whenever the chat does, so an open chat knows when to fetch its messages again.
    public sealed record RemoteAgent(string Id, string Name, string Tool, string Title, string Tone, string State, string Activity,
                                     string Folder, long? TaskId, string TaskKey, int Queued, string Rev,
                                     [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string ChatUid = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string TurnId = null);
    public sealed record RemoteMessage(string Role, string Who, string Text, IReadOnlyList<string> Tools, DateTime? AtUtc);
    public sealed record RemoteNeed(long Id, long? TaskId, string TaskKey, string Agent, string Reason, string Text, DateTime AtUtc,
                                    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Uid = null);
    public sealed record RemoteApproval(string Id, string AgentId, string Agent, string Tool, string Summary, string Detail, string Folder,
                                        string Risk, string RiskReason, bool CanStop, DateTime ExpiresUtc);
    // A task's earlier chats (TaskChats.cs, SKR-5003). Id: what to ask for its transcript with. Kind: agent · orchestrator. Preview: its first
    // message (the orchestrator's: the newest that names the task). AgentId: it's open here now, as that agent. Count: messages, when known.
    public sealed record RemotePastChat(string Id, string Kind, string Name, string Tool, string Preview, DateTime StartedUtc, DateTime ActiveUtc,
                                        string AgentId, int? Count = null);
    // Earlier: how many older messages were left out. Problem: why there are none to show, for the person.
    public sealed record RemoteTranscript(RemotePastChat Chat, int Earlier, IReadOnlyList<RemoteMessage> Messages, string Problem);
    public sealed record RemoteOrchestrator(bool Busy, bool Watching, IReadOnlyList<RemoteMessage> Messages);
    public sealed record RemoteProvider(string Id, string Name);
    public sealed record RemoteOptions(IReadOnlyList<string> Folders, string Folder, IReadOnlyList<RemoteProvider> Providers, string Provider,
                                       bool AnyFolder = false);   // AnyFolder: a folder may be typed in (the Linux app, whose only window this is)

    // GET /api/usage: what Settings → Usage shows (UsageReport.cs). Not part of the state: the page asks for it when it shows it.
    // Reason: why there's nothing (Available is false), for the person. Tool: an id, like "claude". Date: this computer's own.
    public sealed record RemoteUsage(bool Available, string Reason, DateTime? Updated, IReadOnlyList<RemotePlanUsage> Plan, IReadOnlyList<RemoteTokenUsage> Tokens,
                                     IReadOnlyList<RemoteDayUsage> Daily, IReadOnlyList<RemoteModelUsage> Models)
    {
        public static RemoteUsage None(string reason) =>
            new(false, reason, null, Array.Empty<RemotePlanUsage>(), Array.Empty<RemoteTokenUsage>(), Array.Empty<RemoteDayUsage>(), Array.Empty<RemoteModelUsage>());
    }
    public sealed record RemotePlanUsage(string Tool, string Name, double UsedPercent, DateTime? ResetsAt);   // Name: the window, like "5 hours"
    public sealed record RemoteTokenUsage(string Tool, string Period, long Tokens);
    public sealed record RemoteDayUsage(DateOnly Date, long Tokens);
    public sealed record RemoteModelUsage(string Model, long Tokens);

    // GET /api/v2/usage on a hub: each of its PCs' usage as the PC last sent it (docs/SYNC.md 4.1), in the form of GET /api/usage. A PC that has sent
    // none (an older SkreetOs, or no scan yet) has Available false and says why. The hub's own usage is its GET /api/usage.
    public sealed record RemoteComputerUsage(string Computer, string Name, bool Online, DateTime? LastSeenUtc, RemoteUsage Usage);

    // The running version and its automatic updates (UpdateStatus.cs). Label and Detail are fixed sentences, never a tool's output.
    public sealed record RemoteUpdate(string Version, string State, string Label, string Detail, DateTime? CheckedUtc);

    public sealed record RemoteState(IReadOnlyList<RemoteTask> Tasks, IReadOnlyList<RemoteAgent> Agents, IReadOnlyList<RemoteNeed> Needs,
                                     IReadOnlyList<RemoteApproval> Approvals, RemoteOrchestrator Orchestrator, RemoteOptions Options,
                                     RemoteUpdate Update = null);   // null = this host doesn't say

    public sealed record RemoteNewTask(string Title, string Prompt, string Folder, string Priority, string Provider, bool Launch, bool? Worktree,   // Worktree: null = its own, if the folder can have one
                                       IReadOnlyList<string> Files = null);   // Files: full paths of what the phone uploaded for its agent

    // Message is for the person: what happened, or why it couldn't. AgentId: the agent that was started, if it's open already.
    // Folder: the project folder that was made. Waiting: nothing was started because the task waits on others; asking again with startWaiting starts it.
    public sealed record RemoteResult(bool Ok, string Message, string AgentId = null, string Folder = null, bool Waiting = false);

    // The phone's second interface, /api/v2 (docs/SYNC.md 7.8): the other computers of a hub's profile. Everything is named by its uid, and
    // changed by a command (RemoteOrder). The hub's own tasks and agents are in the types above too; there they carry their uid as well.
    // Here: the hub itself. Since: when it connected. CopiedUtc: how new the copy is. ChatText: its messages are copied. Notice: what's missing.
    // Control: on · off (not allowed there yet) · update (its SkreetOs is too old). OrchestratorRev changes with its orchestrator chat.
    // Allowed: whether that PC may control the hub, null when that can't be said of it. Only on a PC (Sync\SyncOthers.cs): Hub = it's the hub, the only
    // one a PC can control, and any other one's Control is phone.
    public sealed record RemoteComputer(string Uid, string Name, bool Here, bool Online, DateTime? SinceUtc, DateTime? LastSeenUtc, DateTime? CopiedUtc, bool ChatText, string Notice = null,
                                        string Control = null, IReadOnlyList<RemoteProject> Projects = null, IReadOnlyList<RemoteProvider> Providers = null, bool OrchestratorBusy = false, string OrchestratorRev = null,
                                        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Allowed = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Hub = false);
    public sealed record RemoteProject(string Uid, string Name);
    public sealed record RemoteOtherAgent(string Text, string Tone, string ChatUid);
    public sealed record RemoteOtherTask(string Uid, string Owner, string Key, string Title, string Status, string Priority, bool Pinned, string Project,
                                         string Branch, string Schedule, IReadOnlyList<RemoteOtherAgent> Agents, IReadOnlyList<string> Moves = null, bool Worktree = false,
                                         [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemoteWaits Waits = null,
                                         [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemoteWaits WaitsIfReopened = null);   // of a closed one: not shown, but asked about before an agent reopens it
    public sealed record RemoteOtherTaskDetail(string Uid, string Prompt, string Summary, string Folder);
    // Rev: null = there are no messages of it here. Tone: null = its computer isn't connected, or the chat isn't open there.
    public sealed record RemoteOtherChat(string Uid, string Owner, string Name, string Tool, string Title, string Tone, string State, string Activity,
                                         string TaskUid, string TaskKey, int Queued, string Rev, DateTime LastActiveUtc, string TurnId = null, bool Open = false);
    // First: the number of the first of these; ask for what's before it when Earlier says there's more.
    public sealed record RemoteOtherMessages(long First, bool Earlier, IReadOnlyList<RemoteMessage> Messages);
    public sealed record RemoteOtherNeed(string Uid, string Owner, string TaskUid, string TaskKey, string Agent, string Reason, string Text, DateTime AtUtc);
    public sealed record RemoteOtherApproval(string Id, string Owner, string ChatUid, string Agent, string Tool, string Summary, string Detail, string Folder,
                                             string Risk, string RiskReason, DateTime ExpiresUtc, bool CanStop = false);
    public sealed record RemoteOthers(IReadOnlyList<RemoteComputer> Computers, IReadOnlyList<RemoteOtherTask> Tasks, IReadOnlyList<RemoteOtherChat> Chats,
                                      IReadOnlyList<RemoteOtherNeed> Needs, IReadOnlyList<RemoteOtherApproval> Approvals, IReadOnlyList<RemoteCommand> Commands = null);

    // What a phone asks for (Sync\SyncCommand.cs says what there is). Id: made by the phone, so asking again doesn't do it twice. Files: ids of
    // uploads, made for this chat, or for Draft when the agent doesn't exist yet.
    public sealed record RemoteOrder(string Id, string Target, string Command, JsonElement Args, string Expect, bool Anyway, IReadOnlyList<string> Files, string Draft, string Device);
    // State: Waiting · Delivered · Done · Refused · NotSent · Expired · Cancelled · Unknown (docs/SYNC.md 7.6). About: the uid of what it's about.
    // Text: the start of what was written, while the hub still has it.
    public sealed record RemoteCommand(string Id, string Owner, string Command, string About, string State, string Message, string Text, DateTime AtUtc, DateTime? EndedUtc, DateTime ExpiresUtc);
    // Command: it's on its way. Else why it wasn't taken: Secret when the text looks like a key, Problem (with an HTTP status) for anything else.
    // Lost: the connection ended before the answer, so it may have been done. It's the order's id: the list of commands says what became of it.
    public sealed record RemoteOrdered(RemoteCommand Command, string Problem = null, int Status = 200, SecretHit Secret = null, string Lost = null);

    // Only a hub has one (Sync\SyncView.cs). Called from server threads.
    public interface IRemoteComputers
    {
        event Action Changed;                                                  // on any thread
        RemoteOthers State();
        RemoteOtherTaskDetail Task(string uid);                                // null = no such task
        RemoteOtherMessages Messages(string chatUid, long? before = null);     // null = no such chat, or no messages of it here
        IReadOnlyList<RemoteMessage> Orchestrator(string computerUid);         // null = no such computer
        Task<(RemoteChanges Changes, string Problem)> TaskChanges(string uid); // straight from its computer, never kept
        Task<(RemoteDiff Diff, string Problem)> TaskDiff(string uid, string fileId);
        Task<RemoteOrdered> Order(RemoteOrder order);                          // waits a moment for how it ended
        bool Cancel(string commandId);                                         // false = too late
        string Allow(string computerUid, bool on);                             // whether that PC may control the hub. null = done, else why not
        RemoteUploads Files { get; }                                           // where files wait for the command they go with
        bool TakesFiles(string chatUid);
        RemoteUsage Usage(string computerUid) => null;                         // as that PC last sent it. null = no such PC
        IReadOnlyList<RemoteComputerUsage> AllUsage() => Array.Empty<RemoteComputerUsage>();   // each PC's, in the order of State's computers
    }

    // The Linux app implements it (linux/app/WebHost.cs); tests use a fake. Called from server threads: the host marshals.
    public interface IRemoteHost
    {
        Task<RemoteState> State();
        Task<RemoteTaskDetail> TaskDetail(long taskId);                       // null = no such task
        Task<RemoteChanges> TaskChanges(long taskId);                         // null = no such task, or no worktree
        Task<RemoteDiff> TaskDiff(long taskId, string fileId);                // null = not one of that task's changed files
        Task<IReadOnlyList<RemoteMessage>> AgentMessages(string agentId);     // null = no such agent
        Task<RemoteFolders> AgentFolders(string agentId) => Task.FromResult<RemoteFolders>(null);   // null = no such agent. Its files: RemoteFiles.cs
        Task<IReadOnlyList<RemotePastChat>> TaskChats(long taskId) => Task.FromResult<IReadOnlyList<RemotePastChat>>(null);   // null = no such task. The last used first
        Task<RemoteTranscript> TaskTranscript(long taskId, string chatId) => Task.FromResult<RemoteTranscript>(null);            // null = not one of that task's chats
        Task<RemoteUsage> Usage() => Task.FromResult(RemoteUsage.None("Usage is not available on this computer"));   // a host that measures none
        Task<RemoteResult> CreateTask(RemoteNewTask task);
        Task<RemoteResult> CreateProject(string name);                        // a new, empty project folder
        Task<RemoteResult> MoveTask(long taskId, string to);
        Task<RemoteWorktreeChoice> WorktreeFor(string folder) => Task.FromResult(new RemoteWorktreeChoice(false, "Worktrees aren't available on this computer."));
        Task<RemoteResult> FixWorktree(long taskId, string use) => Task.FromResult(new RemoteResult(false, "Worktrees aren't available on this computer."));   // its folder is gone. use: archive · project
        Task<RemoteResult> LaunchTask(long taskId, string provider, string prompt, bool startWaiting = false);   // startWaiting: also when it waits on other tasks
        Task<RemoteResult> SendToAgent(string agentId, string text, IReadOnlyList<string> files);   // files: full paths of what the phone uploaded
        Task<RemoteResult> StopAgent(string agentId);
        Task<RemoteResult> SendToOrchestrator(string text);
        Task<RemoteResult> ClearOrchestrator() => Task.FromResult(new RemoteResult(false, "Clearing the orchestrator chat isn't available on this computer."));   // forgets the chat for good
        Task<RemoteResult> ResolveNeed(long id);
        Task<RemoteResult> AnswerApproval(string id, ApprovalChoice choice);
    }
}
