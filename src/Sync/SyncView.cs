using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace SkreetOs
{
    // The hub's copies of its PCs as the phone shows them (docs/SYNC.md 7.8, served by RemoteServer under /api/v2), and the way to its list of
    // commands (SyncHubCommands). Reads the copies again when they changed. What a PC is doing right now is only there while it's connected.
    internal sealed class SyncView : IRemoteComputers
    {
        const int ClosedTasks = 30, MostChats = 60, Page = 60;
        static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);   // a first copy changes with every message: not read each time

        readonly SyncHub hub;
        readonly object gate = new();
        readonly Dictionary<string, Copy> read = new();
        RemoteOthers last;
        (long Copies, long Live, string Pcs) lastOf;
        long readAt, readOf = -1;
        bool waiting;

        // What a PC's copy held when it was last read.
        sealed record Copy(DateTime? Synced, IReadOnlyList<ISyncRecord> Records, IReadOnlyDictionary<Guid, string> Texts)
        {
            public Dictionary<Guid, T> All<T>() where T : SyncData => Records.Where(r => r.Body is T).ToDictionary(r => r.Uid, r => (T)r.Body);
        }

        // The hub's own name and what it still lacks, for the top of the page.
        public Func<string> Notice { get; init; } = () => null;
        public event Action Changed;

        readonly SkreetStore own;   // the hub's own tasks

        public SyncView(SyncHub hub, SkreetStore own)
        {
            (this.hub, this.own) = (hub, own);
            hub.Changed += () => Changed?.Invoke();
        }

        static string Id(Guid g) => SyncId.ToDatabase(g);
        static Guid? Uid(string text) => SkreetStore.IsUid(text) ? SyncId.FromDatabase(text) : null;

        public RemoteOthers State()
        {
            lock (gate)
            {
                IReadOnlyList<SyncHub.Seen> pcs;
                try { pcs = hub.Now(); }
                catch (InvalidOperationException) when (last != null) { return last; }   // the database is busy
                var now = (hub.Copies.Changes, hub.LiveChanges, string.Join(' ', pcs.Select(p => p.Row.DeviceId)));
                var notice = Notice();
                if (last != null && now == lastOf && last.Computers[0].Notice == notice) return last;
                Read(pcs, now.Changes);
                last = Build(pcs, notice);
                // What was left for later isn't marked as shown, so the next question brings it.
                lastOf = (readOf, now.LiveChanges, now.Item3);
                return last;
            }
        }

        // Under the lock.
        void Read(IReadOnlyList<SyncHub.Seen> pcs, long changes)
        {
            bool all = pcs.All(p => read.ContainsKey(p.Row.DeviceId));
            foreach (var gone in read.Keys.Where(d => pcs.All(p => p.Row.DeviceId != d)).ToList()) read.Remove(gone);
            if (all && changes == readOf) return;
            if (all && Environment.TickCount64 - readAt < Settle.TotalMilliseconds)
            {
                // Nothing else may change after this, so it says so itself.
                if (!waiting) { waiting = true; _ = System.Threading.Tasks.Task.Delay(Settle).ContinueWith(_ => { lock (gate) waiting = false; Changed?.Invoke(); }); }
                return;
            }
            try
            {
                foreach (var p in pcs)
                {
                    var owner = SyncId.FromDatabase(p.Row.DeviceId);
                    read[p.Row.DeviceId] = new Copy(hub.Copies.Summary(owner).Synced, hub.Copies.Records(owner, read.GetValueOrDefault(p.Row.DeviceId)?.Records), hub.Copies.TextVersions(owner));
                }
                readOf = changes;
                readAt = Environment.TickCount64;
            }
            catch (IOException) { }   // busy or damaged: what was read before stays, and the next question tries again
        }

        RemoteOthers Build(IReadOnlyList<SyncHub.Seen> pcs, string notice)
        {
            var computers = new List<RemoteComputer> { new(hub.DeviceId, Environment.MachineName, true, true, null, null, null, false, notice, hub.Commands.ControlOf(hub.DeviceId)) };
            var tasks = new List<RemoteOtherTask>();
            var chats = new List<RemoteOtherChat>();
            var needs = new List<RemoteOtherNeed>();
            var approvals = new List<RemoteOtherApproval>();
            foreach (var pc in pcs)
            {
                var owner = pc.Row.DeviceId;
                var copy = read.GetValueOrDefault(owner) ?? new Copy(null, Array.Empty<ISyncRecord>(), new Dictionary<Guid, string>());
                var name = copy.All<SyncComputer>().Values.FirstOrDefault()?.Name ?? pc.Row.Name;
                var ownTasks = copy.All<SyncTask>();
                var ownChats = copy.All<SyncChat>();
                var projects = copy.All<SyncProject>();
                var said = copy.Records.Where(r => r.Body is SyncOrchestratorMessage).ToList();
                computers.Add(new(owner, name, false, pc.Online, pc.Since, pc.Row.LastSeenUtc, copy.Synced, pc.Online ? pc.Text : copy.Texts.Count > 0, null, hub.Commands.ControlOf(owner),
                    projects.OrderBy(p => p.Value.Name, StringComparer.CurrentCultureIgnoreCase).Select(p => new RemoteProject(Id(p.Key), p.Value.Name)).ToList(),
                    (copy.All<SyncComputer>().Values.FirstOrDefault()?.InstalledAgents ?? Array.Empty<SyncInstalledAgent>()).Where(a => Providers.Get(a.Id) != null).Select(a => new RemoteProvider(a.Id, Provider(a.Id))).ToList(),
                    pc.Live?.Orchestrator.Busy == true, said.Count == 0 ? null : said.Count + "-" + said.Max(r => r.Rev)));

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

                static bool Closed(SyncTask t) => t.Status is "Resolved" or "Cancelled";
                tasks.AddRange(ownTasks.Where(t => !Closed(t.Value)).OrderByDescending(t => t.Value.Pinned).ThenBy(t => t.Value.OrderKey, StringComparer.Ordinal)
                    .Concat(ownTasks.Where(t => Closed(t.Value)).OrderByDescending(t => t.Value.Closed ?? t.Value.Updated).Take(ClosedTasks))
                    .Select(t => new RemoteOtherTask(Id(t.Key), owner, t.Value.Key, t.Value.Title, t.Value.Status, t.Value.Priority, t.Value.Pinned,
                        projects.GetValueOrDefault(t.Value.ProjectUid)?.Name, t.Value.Branch, schedules.TryGetValue(t.Key, out var s) ? When(s) : null,
                        agents.TryGetValue(t.Key, out var mine) ? mine.TakeLast(5).Select(Line).ToList() : new List<RemoteOtherAgent>(), Moves(t.Value.Status), t.Value.HasWorktree)));

                var since = hub.Clock - SyncReplica.KeepText;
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
            return new RemoteOthers(computers, tasks, chats, needs, approvals, hub.Commands.List());
        }

        static List<string> Moves(string status) => Enum.TryParse<TaskState>(status, out var from)
            ? Enum.GetValues<TaskState>().Where(to => Domain.CanMove(from, to, byUser: true)).Select(to => to.ToString()).ToList() : new();

        // A chat's tone, in words, and its activity. Null: its computer isn't connected, or it isn't open there.
        static (string Tone, string State, string Doing) Doing(SyncHub.Seen pc, Guid? chat, Dictionary<Guid, SyncChatState> live)
        {
            if (chat is not Guid uid) return (null, null, null);
            if (live.TryGetValue(uid, out var s) && Enum.TryParse<AgentTone>(s.Tone, out var tone) && Enum.IsDefined(tone)) return (tone.ToString(), Tones.Label(tone), string.IsNullOrEmpty(s.Activity) ? null : s.Activity);
            return pc.Worked.Contains(uid) ? (null, "Was working", null) : (null, null, null);
        }

        static string Provider(string id) => Providers.Get(id)?.Speaker ?? id;
        static string When(SyncSchedule s) => "Starts " + s.NextTime.ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture) + (s.Repeat is null or "none" ? "" : ", " + s.Repeat);

        // The record with that uid, whoever owns it.
        (SyncHub.Seen Pc, T Data)? Find<T>(string uid) where T : SyncData
        {
            if (Uid(uid) is not Guid id) return null;
            State();
            lock (gate)
                foreach (var pc in hub.Now())
                    if (read.GetValueOrDefault(pc.Row.DeviceId)?.Records.FirstOrDefault(r => r.Uid == id && r.Body is T) is ISyncRecord found) return (pc, (T)found.Body);
            return null;
        }

        public RemoteOtherTaskDetail Task(string uid)
        {
            if (Mine(uid) is TaskItem m) return new(uid, m.Prompt, m.Summary, m.ProjectFolder);
            if (Find<SyncTask>(uid) is not { } t) return null;
            lock (gate)
                return new(uid, t.Data.Prompt, t.Data.Summary, (read.GetValueOrDefault(t.Pc.Row.DeviceId)?.Records.FirstOrDefault(r => r.Uid == t.Data.ProjectUid)?.Body as SyncProject)?.Folder);
        }

        public RemoteOtherMessages Messages(string chatUid, long? before = null)
        {
            if (Find<SyncChat>(chatUid) is not { } c) return null;
            if (hub.Copies.Text(SyncId.FromDatabase(c.Pc.Row.DeviceId), Uid(chatUid).Value, Page, before) is not { } text) return null;
            return new(text.First, text.Earlier, text.Messages.Select(m => new RemoteMessage(m.Role == "user" ? "user" : "agent", m.Speaker, m.Text, m.Tools ?? Array.Empty<string>(), m.Time)).ToList());
        }

        // The hub's own task with that uid.
        TaskItem Mine(string uid) => own.IdOfUid("tasks", uid) is long id ? own.GetTask(id) : null;

        public IReadOnlyList<RemoteMessage> Orchestrator(string computer)
        {
            State();
            lock (gate)
                return read.GetValueOrDefault(computer ?? "")?.Records.Select(r => r.Body).OfType<SyncOrchestratorMessage>().OrderBy(m => m.Time).TakeLast(Page * 2)
                    .Select(m => new RemoteMessage(m.Role == "user" ? "user" : "agent", m.Role == "user" ? null : "Orchestrator", m.Text, Array.Empty<string>(), m.Time)).ToList();
        }

        // ---------------- doing something ----------------
        public RemoteUploads Files => hub.Commands.Files;
        public bool TakesFiles(string chatUid) => Find<SyncChat>(chatUid) != null || own.HasChat(chatUid);

        string NameOf(string device) => State().Computers.FirstOrDefault(c => c.Uid == device)?.Name;

        public Task<RemoteOrdered> Order(RemoteOrder o) => hub.Commands.Order(o, NameOf(o.Target), uid => Task(uid)?.Prompt);
        public string Allow(string computerUid, bool on) => hub.Allow(computerUid, on);
        public bool Cancel(string commandId) => hub.Commands.Cancel(commandId);

        public async Task<(RemoteChanges Changes, string Problem)> TaskChanges(string uid)
        {
            if (Mine(uid) is TaskItem mine) return (await System.Threading.Tasks.Task.Run(() => RemoteDiffs.List(mine)), "That task has no worktree of its own any more.");
            var (answer, problem) = await View(uid, null);
            return answer is JsonElement a && Read<RemoteChanges>(a, "changes") is { Changes: not null } changes ? (changes, null) : (null, problem ?? Unread);
        }

        public async Task<(RemoteDiff Diff, string Problem)> TaskDiff(string uid, string fileId)
        {
            if (Mine(uid) is TaskItem mine) return (await System.Threading.Tasks.Task.Run(() => RemoteDiffs.Diff(mine, fileId)), "That file isn't one of the task's changes any more.");
            var (answer, problem) = await View(uid, fileId);
            return answer is JsonElement a && Read<RemoteDiff>(a, "diff") is { Lines: not null, File: not null } diff ? (diff, null) : (null, problem ?? Unread);
        }

        const string Unread = "That computer's answer couldn't be read.";

        static T Read<T>(JsonElement answer, string name) where T : class
        {
            try { return Util.Has(answer, name, out var part) ? part.Deserialize<T>(JsonSerializerOptions.Web) : null; }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { return null; }
        }

        async Task<(JsonElement?, string)> View(string uid, string file) => Find<SyncTask>(uid) is { } t
            ? await hub.Commands.View(t.Pc.Row.DeviceId, NameOf(t.Pc.Row.DeviceId), uid, file) : (null, "The hub has no copy of that task any more.");
    }
}
