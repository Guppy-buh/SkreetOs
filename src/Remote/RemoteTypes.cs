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
    // Rev changes whenever the chat does, so an open chat knows when to fetch its messages again.
    public sealed record RemoteAgent(string Id, string Name, string Tool, string Title, string Tone, string State, string Activity,
                                     string Folder, long? TaskId, string TaskKey, int Queued, string Rev);
    public sealed record RemoteMessage(string Role, string Who, string Text, IReadOnlyList<string> Tools, DateTime? AtUtc);
    public sealed record RemoteNeed(long Id, long? TaskId, string TaskKey, string Agent, string Reason, string Text, DateTime AtUtc);
    public sealed record RemoteApproval(string Id, string AgentId, string Agent, string Tool, string Summary, string Detail, string Folder,
                                        string Risk, string RiskReason, bool CanStop, DateTime ExpiresUtc);
    public sealed record RemoteOrchestrator(bool Busy, bool Watching, IReadOnlyList<RemoteMessage> Messages);
    public sealed record RemoteProvider(string Id, string Name);
    public sealed record RemoteOptions(IReadOnlyList<string> Folders, string Folder, IReadOnlyList<RemoteProvider> Providers, string Provider);

    public sealed record RemoteState(IReadOnlyList<RemoteTask> Tasks, IReadOnlyList<RemoteAgent> Agents, IReadOnlyList<RemoteNeed> Needs,
                                     IReadOnlyList<RemoteApproval> Approvals, RemoteOrchestrator Orchestrator, RemoteOptions Options);

    public sealed record RemoteNewTask(string Title, string Prompt, string Folder, string Priority, string Provider, bool Launch, bool Worktree);

    // Message is for the person: what happened, or why it couldn't.
    public sealed record RemoteResult(bool Ok, string Message);

    // MainWindow implements it (MainWindow.Remote.cs); tests use a fake. Called from server threads: the host marshals.
    public interface IRemoteHost
    {
        Task<RemoteState> State();
        Task<RemoteTaskDetail> TaskDetail(long taskId);                       // null = no such task
        Task<IReadOnlyList<RemoteMessage>> AgentMessages(string agentId);     // null = no such agent
        Task<RemoteResult> CreateTask(RemoteNewTask task);
        Task<RemoteResult> MoveTask(long taskId, string to);
        Task<RemoteResult> LaunchTask(long taskId, string provider, string prompt);
        Task<RemoteResult> SendToAgent(string agentId, string text);
        Task<RemoteResult> StopAgent(string agentId);
        Task<RemoteResult> SendToOrchestrator(string text);
        Task<RemoteResult> ResolveNeed(long id);
        Task<RemoteResult> AnswerApproval(string id, ApprovalChoice choice);
    }
}
