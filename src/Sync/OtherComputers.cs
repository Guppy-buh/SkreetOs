using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SkreetOs
{
    // What this PC asks of the hub (docs/SYNC.md 19). Args: as Sync\SyncCommand.cs lists them. Expect: the value the person saw, for a change to a task.
    // Files: full paths on this PC. Anyway: the person was told that the text looks like a key, and said Send anyway.
    internal sealed record OtherOrder(string Target, string Command, IReadOnlyDictionary<string, object> Args, string Expect = null, bool Anyway = false, IReadOnlyList<string> Files = null);

    // Some of a chat, oldest first. Rev: give it back as `have`, and Messages stays null while nothing is new. Load: another one means that the numbers
    // changed, so what was shown before goes. First, Earlier: as in RemoteOtherMessages. Problem: why there's nothing, for the person.
    internal sealed record OtherMessages(string Rev, string Load, long First, bool Earlier, IReadOnlyList<RemoteMessage> Messages, string Problem = null);

    // The hub and the profile's other PCs as this PC sees them. Sync\SyncOthers.cs is the real one; tests and the screens' checks use one with made-up
    // data. Only to look at, except for what belongs to the hub (RemoteComputer.Hub): that takes orders while it's online and its Control is "on".
    // Nothing in here is this PC's own. It must never get into openTasks, panes, schedules, alerts or the orchestrator.
    internal interface IOtherComputers
    {
        event Action Changed;                       // on any thread
        bool Paired { get; }                        // false: nothing is shown, and the app is as it is without sync
        RemoteOthers State();                       // the same object while nothing changed. Can take a moment: not on the window's thread
        RemoteOtherTaskDetail Task(string uid);     // from memory
        Task<OtherMessages> Messages(string chatUid, long? before = null, string have = null);
        Task<(RemoteChanges Changes, string Problem)> TaskChanges(string uid);   // the hub's own tasks only
        Task<(RemoteDiff Diff, string Problem)> TaskDiff(string uid, string fileId);
        // Never throws. Command: it got there, and State().Commands goes on saying what becomes of it. Secret: ask Edit or Send anyway. Else Problem.
        Task<RemoteOrdered> Order(OtherOrder order);
    }
}
