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
        const int Page = 60;
        static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);   // a first copy changes with every message: not read each time

        readonly SyncHub hub;
        readonly object gate = new();
        readonly Dictionary<string, SyncCopy> read = new();
        RemoteOthers last;
        (long Copies, long Live, string Pcs) lastOf;
        long readAt, readOf = -1;
        bool waiting;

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
                    read[p.Row.DeviceId] = new SyncCopy(hub.Copies.Summary(owner).Synced, hub.Copies.Records(owner, read.GetValueOrDefault(p.Row.DeviceId)?.Records), hub.Copies.TextVersions(owner));
                }
                readOf = changes;
                readAt = Environment.TickCount64;
            }
            catch (IOException) { }   // busy or damaged: what was read before stays, and the next question tries again
        }

        RemoteOthers Build(IReadOnlyList<SyncHub.Seen> pcs, string notice)
        {
            var all = new SyncShown(hub.Clock);
            all.Computers.Add(new(hub.DeviceId, Environment.MachineName, true, true, null, null, null, false, notice, hub.Commands.ControlOf(hub.DeviceId)));
            foreach (var pc in pcs)
            {
                var copy = read.GetValueOrDefault(pc.Row.DeviceId) ?? SyncCopy.Empty;
                all.Add(new SyncSeen(pc.Row.DeviceId, pc.Row.Name, pc.Online, pc.Since, pc.Row.LastSeenUtc, pc.Live, pc.Online ? pc.Text : copy.Texts.Count > 0, pc.Worked, hub.Commands.ControlOf(pc.Row.DeviceId), Allowed: pc.Row.Allowed != null), copy);
            }
            return all.Done(hub.Commands.List());
        }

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

        // ---------------- usage ----------------
        // Each PC's usage record, kept in its copy (docs/SYNC.md 4.1), in the form of GET /api/usage. The hub's own is that, so it isn't here.
        internal const string NoUsage = "That PC hasn't sent its usage yet. It sends it once SkreetOs there has scanned, if its version is new enough.";

        RemoteUsage UsageOf(string device) =>
            read.GetValueOrDefault(device)?.Records.Select(r => r.Body).OfType<SyncUsage>().FirstOrDefault()?.ToRemote() ?? RemoteUsage.None(NoUsage);

        public RemoteUsage Usage(string computer) => AllUsage().FirstOrDefault(u => u.Computer == computer)?.Usage;

        public IReadOnlyList<RemoteComputerUsage> AllUsage()
        {
            var state = State();
            lock (gate)
                return state.Computers.Where(c => !c.Here).Select(c => new RemoteComputerUsage(c.Uid, c.Name, c.Online, c.LastSeenUtc, UsageOf(c.Uid))).ToList();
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
