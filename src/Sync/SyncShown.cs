using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SkreetOs
{
    // What a computer's copy held when it was last read. Texts: a version for each chat whose messages are here (only on a hub).
    internal sealed record SyncCopy(DateTime? Synced, IReadOnlyList<ISyncRecord> Records, IReadOnlyDictionary<Guid, string> Texts)
    {
        public static readonly SyncCopy Empty = new(null, Array.Empty<ISyncRecord>(), new Dictionary<Guid, string>());
        public Dictionary<Guid, T> All<T>() where T : SyncData => Records.Where(r => r.Body is T).ToDictionary(r => r.Uid, r => (T)r.Body);
    }

    // Another computer as it is now. Live: null while that isn't known. Worked: chats that were working when it went away. Hub, Allowed: as in RemoteComputer.
    internal sealed record SyncSeen(string Device, string Name, bool Online, DateTime? Since, DateTime? LastSeen, SyncLive Live, bool Text, IReadOnlySet<Guid> Worked, string Control,
                                    string Notice = null, bool Hub = false, bool? Allowed = null);

    // Puts copies and live state together into what a screen shows of other computers: the phone's page on the hub (SyncView), and Windows (SyncOthers).
    internal sealed class SyncShown(DateTime now)
    {
        const int ClosedTasks = 30, MostChats = 60;

        public readonly List<RemoteComputer> Computers = new();
        readonly List<RemoteOtherTask> tasks = new();
        readonly List<RemoteOtherChat> chats = new();
        readonly List<RemoteOtherNeed> needs = new();
        readonly List<RemoteOtherApproval> approvals = new();

        public RemoteOthers Done(IReadOnlyList<RemoteCommand> commands) => new(Computers, tasks, chats, needs, approvals, commands);

        static string Id(Guid g) => SyncId.ToDatabase(g);

        public void Add(SyncSeen pc, SyncCopy copy)
        {
            var owner = pc.Device;
            var computer = copy.All<SyncComputer>().Values.FirstOrDefault();
            var name = computer?.Name ?? pc.Name;
            var ownTasks = copy.All<SyncTask>();
            var ownChats = copy.All<SyncChat>();
            var projects = copy.All<SyncProject>();
            var said = copy.Records.Where(r => r.Body is SyncOrchestratorMessage).ToList();
            Computers.Add(new(owner, name, false, pc.Online, pc.Since, pc.LastSeen, copy.Synced, pc.Text, pc.Notice, pc.Control,
                projects.OrderBy(p => p.Value.Name, StringComparer.CurrentCultureIgnoreCase).Select(p => new RemoteProject(Id(p.Key), p.Value.Name)).ToList(),
                (computer?.InstalledAgents ?? Array.Empty<SyncInstalledAgent>()).Where(a => Providers.Get(a.Id) != null).Select(a => new RemoteProvider(a.Id, Provider(a.Id))).ToList(),
                pc.Live?.Orchestrator.Busy == true, said.Count == 0 ? null : said.Count + "-" + said.Max(r => r.Rev), pc.Allowed, pc.Hub));

            var live = (pc.Live?.Chats ?? Array.Empty<SyncChatState>()).GroupBy(c => c.ChatUid).ToDictionary(g => g.Key, g => g.Last());
            var agents = copy.All<SyncAgent>().Values.GroupBy(a => a.TaskUid).ToDictionary(g => g.Key, g => g.OrderBy(a => a.Updated).ToList());
            var schedules = copy.All<SyncSchedule>().Values.Where(s => s.Enabled).GroupBy(s => s.TaskUid).ToDictionary(g => g.Key, g => g.MinBy(s => s.NextTime));
            bool Listed(Guid? chat) => chat is Guid c && ownChats.ContainsKey(c);

            RemoteOtherAgent Line(SyncAgent a)
            {
                var (tone, state, doing) = Doing(pc, a.ChatUid, live);
                var what = tone is null or "Idle" ? state ?? a.Activity ?? "not open" : state;
                return new($"{Provider(a.Provider)} · {what}{(doing != null ? " · " + doing : "")}", tone, Listed(a.ChatUid) ? Id(a.ChatUid.Value) : null);
            }

            // By the task's lasting id, which may name one that isn't here: it comes later, or it's gone.
            RemoteWaits Waits(SyncTask t, bool closed) => Closed(t) != closed || t.WaitsOn == null ? null : TaskDependencies.Line(t.WaitsOn.Select(u => ownTasks.GetValueOrDefault(u))
                .OrderBy(o => o?.Key?.Length).ThenBy(o => o?.Key, StringComparer.Ordinal).Select(o => (o?.Key, o?.Status)));

            static bool Closed(SyncTask t) => t.Status is "Resolved" or "Cancelled";
            tasks.AddRange(ownTasks.Where(t => !Closed(t.Value)).OrderByDescending(t => t.Value.Pinned).ThenBy(t => t.Value.OrderKey, StringComparer.Ordinal)
                .Concat(ownTasks.Where(t => Closed(t.Value)).OrderByDescending(t => t.Value.Closed ?? t.Value.Updated).Take(ClosedTasks))
                .Select(t => new RemoteOtherTask(Id(t.Key), owner, t.Value.Key, t.Value.Title, t.Value.Status, t.Value.Priority, t.Value.Pinned,
                    projects.GetValueOrDefault(t.Value.ProjectUid)?.Name, t.Value.Branch, schedules.TryGetValue(t.Key, out var s) ? When(s) : null,
                    agents.TryGetValue(t.Key, out var mine) ? mine.TakeLast(5).Select(Line).ToList() : new List<RemoteOtherAgent>(), Moves(t.Value.Status), t.Value.HasWorktree, Waits(t.Value, false), Waits(t.Value, true))));

            var since = now - SyncReplica.KeepText;
            chats.AddRange(ownChats.Where(c => live.ContainsKey(c.Key) || c.Value.LastActive >= since).OrderByDescending(c => live.ContainsKey(c.Key)).ThenByDescending(c => c.Value.LastActive).Take(MostChats).Select(c =>
            {
                var (tone, state, doing) = Doing(pc, c.Key, live);
                return new RemoteOtherChat(Id(c.Key), owner, c.Value.Name ?? Provider(c.Value.Provider), Provider(c.Value.Provider), c.Value.Title, tone, state ?? (c.Value.Closed != null ? "Closed" : "Not open"), doing,
                    c.Value.TaskUid is Guid t && ownTasks.ContainsKey(t) ? Id(t) : null, c.Value.TaskUid is Guid k ? ownTasks.GetValueOrDefault(k)?.Key : null, live.GetValueOrDefault(c.Key)?.Queued ?? 0,
                    copy.Texts.GetValueOrDefault(c.Key), c.Value.LastActive, live.GetValueOrDefault(c.Key) is { Working: true, TurnId: Guid turn } ? Id(turn) : null, live.ContainsKey(c.Key));
            }));

            needs.AddRange(copy.Records.Where(r => r.Body is SyncNeed { Resolved: null }).Select(r => (r.Uid, Need: (SyncNeed)r.Body)).OrderBy(n => n.Need.Created).Select(n => new RemoteOtherNeed(
                Id(n.Uid), owner, n.Need.TaskUid is Guid t && ownTasks.ContainsKey(t) ? Id(t) : null, n.Need.TaskUid is Guid k ? ownTasks.GetValueOrDefault(k)?.Key : null, n.Need.Agent, n.Need.Reason, n.Need.Text, n.Need.Created)));

            foreach (var a in pc.Live?.Approvals ?? Array.Empty<SyncApproval>())
                approvals.Add(new(a.Id, owner, Listed(a.ChatUid) ? Id(a.ChatUid) : null, ownChats.GetValueOrDefault(a.ChatUid) is SyncChat asks ? asks.Name ?? Provider(asks.Provider) : name,
                    a.Tool, a.Summary, a.Detail, a.Folder, a.Risk, a.RiskReason, a.Expires, a.CanStop));
        }

        static List<string> Moves(string status) => Enum.TryParse<TaskState>(status, out var from)
            ? Enum.GetValues<TaskState>().Where(to => Domain.CanMove(from, to, byUser: true)).Select(to => to.ToString()).ToList() : new();

        // A chat's tone, in words, and its activity. Null: its computer isn't connected, or it isn't open there.
        static (string Tone, string State, string Doing) Doing(SyncSeen pc, Guid? chat, Dictionary<Guid, SyncChatState> live)
        {
            if (chat is not Guid uid) return (null, null, null);
            if (live.TryGetValue(uid, out var s) && Enum.TryParse<AgentTone>(s.Tone, out var tone) && Enum.IsDefined(tone)) return (tone.ToString(), Tones.Label(tone), string.IsNullOrEmpty(s.Activity) ? null : s.Activity);
            return pc.Worked.Contains(uid) ? (null, "Was working", null) : (null, null, null);
        }

        static string Provider(string id) => Providers.Get(id)?.Speaker ?? id;
        static string When(SyncSchedule s) => "Starts " + s.NextTime.ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture) + (s.Repeat is null or "none" ? "" : ", " + s.Repeat);
    }
}
