using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // What a PC sees of the hub and the profile's other PCs (docs/SYNC.md 19), the hub's side. Their records go through SyncFlow; this is the rest:
    //   allowed   {on, grant}      hub → PC: whether the person lets that PC control the hub, and under which yes
    //   peer      {owner, name, online, since, seen, copied, text, old, worked[], live}   one other computer as it is now, whenever that changed. The hub too
    //   chat.open {id, owner, chat, before, have}   PC → hub, when someone opens a chat there and while they look at it. Nothing is sent of chats nobody opens
    //   chat.page {id, rev, load, first, earlier, messages[] | same | problem}
    // A PC's messages only go on when that PC said so (sync_computers.shares_text). What a permission request is about in full only goes to a PC that can answer it.
    internal sealed class SyncPeers
    {
        const int Page = 60, KeptChats = 4;
        static readonly TimeSpan Fresh = TimeSpan.FromMilliseconds(200), Between = TimeSpan.FromMilliseconds(250), Look = TimeSpan.FromMilliseconds(500), KeepClosed = TimeSpan.FromMinutes(5);

        readonly SyncHub hub;
        readonly SkreetStore store;
        TaskCompletionSource changed = New();

        // The hub's own chats, or null when nothing here runs any (WebHost.cs).
        public ILocalChats Local { get; set; }

        public SyncPeers(SyncHub hub, SkreetStore store)
        {
            (this.hub, this.store) = (hub, store);
            hub.Changed += () => Interlocked.Exchange(ref changed, New()).TrySetResult();
        }

        static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        static string Id(Guid g) => SyncId.ToDatabase(g);

        // ---------------- the hub's own chats ----------------
        readonly SemaphoreSlim looking = new(1, 1), reading = new(1, 1);
        (string Key, SyncLive Live, long At) own = ("", new SyncLive(Array.Empty<SyncChatState>(), Array.Empty<SyncApproval>(), new SyncOrchestratorState(false, false)), 0);

        // Looked at once for all PCs that are connected.
        async Task<(string Key, SyncLive Live)> Own(CancellationToken stop)
        {
            if (Local == null) return (own.Key, own.Live);
            await looking.WaitAsync(stop);
            try
            {
                if (own.At == 0 || Environment.TickCount64 - own.At >= Fresh.TotalMilliseconds)
                {
                    var (now, key) = await Local.Look(n => (n, SyncLive.KeyOf(n)));
                    own = (key, key == own.Key ? own.Live : SyncLive.From(now), Environment.TickCount64);
                }
                return (own.Key, own.Live);
            }
            finally { looking.Release(); }
        }

        static SyncLive Brief(SyncLive live) => live == null || live.Approvals.Count == 0 ? live
            : live with { Approvals = live.Approvals.Select(a => new SyncApproval(a.Id, a.ChatUid, a.Tool, a.Summary, null, a.Folder, a.Risk, a.RiskReason, a.CanStop, a.Expires)).ToList() };

        // ---------------- as it is now ----------------
        // One PC's session. Ends only by failing or being stopped.
        // send: false when the last argument said no when the message's turn came, and then it wasn't sent.
        public async Task Tell(string device, Func<object, SyncOrder, Func<bool>, Task<bool>> send, CancellationToken stop)
        {
            var said = new Dictionary<string, object>();
            async Task Say(string what, object key, Func<object> message, Func<bool> still = null)
            {
                if (said.TryGetValue(what, out var had) && had.Equals(key)) return;
                if (await send(message(), SyncOrder.Live, still)) said[what] = key;   // else with the next look
            }
            while (true)
            {
                var wake = Volatile.Read(ref changed).Task;   // before looking, so nothing is missed
                var yes = store.AllowedOf(device);
                await Say("allowed", yes ?? "", () => new { type = "allowed", profileId = hub.ProfileId, on = yes != null, grant = yes });
                var (key, live) = await Own(stop);
                await Say(hub.DeviceId, (key, yes != null), () => Peer(hub.DeviceId, Environment.MachineName, true, null, null, null, true, false, null, yes != null ? live : Brief(live)),
                    yes == null ? null : () => store.AllowedOf(device) == yes);   // all of a permission request only goes to a PC that may answer it
                var others = hub.Now().Where(p => p.Row.DeviceId != device).ToList();
                foreach (var p in others)
                {
                    var copied = hub.Copies.SyncedAt(SyncId.FromDatabase(p.Row.DeviceId));
                    await Say(p.Row.DeviceId, (p.Online, p.Since, p.Row.LastSeenUtc, copied, p.Row.SharesText, p.Old, p.Worked, p.Live), () =>
                        Peer(p.Row.DeviceId, p.Row.Name, p.Online, p.Since, p.Row.LastSeenUtc, copied, p.Row.SharesText, p.Old, p.Worked, Brief(p.Live)));
                }
                foreach (var gone in said.Keys.Where(k => k is not ("allowed" or "orders") && k != hub.DeviceId && others.All(p => p.Row.DeviceId != k)).ToList()) said.Remove(gone);
                var orders = hub.Commands.List(device);
                await Say("orders", JsonSerializer.Serialize(orders, JsonSerializerOptions.Web), () => new { type = "orders", profileId = hub.ProfileId, list = orders });
                await Task.Delay(Between, stop);
                await Task.WhenAny(wake, Task.Delay(Look, stop));
                stop.ThrowIfCancellationRequested();
            }
        }

        // copied: when that PC's records last were all on the hub. text: whether its messages may be asked for. old: its SkreetOs doesn't know that question yet.
        object Peer(string owner, string name, bool online, DateTime? since, DateTime? seen, DateTime? copied, bool text, bool old, IReadOnlySet<Guid> worked, SyncLive live) => new
        {
            type = "peer", profileId = hub.ProfileId, owner, name, online, since, seen, copied, text, old, worked = (worked ?? new HashSet<Guid>()).Select(Id).ToArray(),
            live = live == null ? null : new { chats = live.Chats, approvals = live.Approvals, orchestrator = live.Orchestrator }
        };

        // ---------------- a chat someone opened ----------------
        const string NoChat = "The hub has no messages of this chat.";

        // Whether what Open answered may still go out: that PC may have said no while the answer waited for its turn.
        public bool MayShow(JsonElement m) => Util.Str(m, "owner") is var owner && (owner == hub.DeviceId || store.Computers().Any(c => c.Confirmed && c.DeviceId == owner && c.SharesText));

        // Never throws for anything that's wrong with the question.
        public async Task<object> Open(string device, JsonElement m, CancellationToken stop)
        {
            var id = Util.Str(m, "id");
            object No(string why) => new { type = "chat.page", profileId = hub.ProfileId, id, problem = why };
            string owner = Util.Str(m, "owner"), chat = Util.Str(m, "chat"), have = Util.Str(m, "have");
            long? before = Util.Has(m, "before", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var n) ? n : null;
            if (!SkreetStore.IsUid(owner) || !SkreetStore.IsUid(chat) || owner == device) return No(NoChat);
            object Answer(string rev, string load, long first, bool earlier, IReadOnlyList<SyncMessage> messages)
            {
                // The newest that fit in one message. What's left out comes with "earlier".
                int from = messages.Count;
                for (int bytes = 0; from > 0; from--)
                    if ((bytes += JsonSerializer.SerializeToUtf8Bytes(messages[from - 1], JsonSerializerOptions.Web).Length) > SyncWire.MaxBytes && from < messages.Count) break;
                return new { type = "chat.page", profileId = hub.ProfileId, id, rev, load, first = first + from, earlier = earlier || from > 0, messages = messages.Skip(from).ToList() };
            }
            object Same(string rev, string load) => new { type = "chat.page", profileId = hub.ProfileId, id, rev, load, same = true };
            try
            {
                if (owner == hub.DeviceId)
                {
                    if (!store.HasChat(chat) || await Mine(chat, before, have, stop) is not { } mine) return No("This chat's messages aren't on the hub any more.");
                    return mine.Raw == null ? Same(mine.Rev, mine.Load) : Answer(mine.Rev, mine.Load, mine.First, mine.First > 0, mine.Raw.Select(r => r.Filtered()).ToList());
                }
                SyncComputerRow Pc() => store.Computers().FirstOrDefault(c => c.Confirmed && c.DeviceId == owner);
                static string Closed(SyncComputerRow pc) => $"{pc.Name} doesn't show its chat messages on your other PCs. Turn that on there: Settings → Connections → SkreetOs hub.";
                if (Pc() is not SyncComputerRow pc) return No(SyncRules.Say(SyncCode.NoTarget));
                if (!pc.SharesText) return No(Closed(pc));
                var (o, c) = (SyncId.FromDatabase(owner), SyncId.FromDatabase(chat));
                if (hub.Copies.TextVersion(o, c) is not string version) return No(NoChat);
                var load = version.Split('.')[0];
                if (before == null && version == have) return Same(version, load);
                if (hub.Copies.Text(o, c, Page, before) is not { } text) return No(NoChat);
                if (Pc() is not { SharesText: true }) return No(Closed(pc));   // turned off meanwhile
                return Answer(version, load, text.First, text.Earlier, text.Messages);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { return No("The hub couldn't read this chat just now. SkreetOs tries again."); }
        }

        // A list of messages keeps its name for as long as it's the same list; reading a chat again makes another.
        readonly ConditionalWeakTable<object, string> names = new();
        string NameOf(object list) => names.GetValue(list, _ => SkreetStore.NewUid()[..8]);
        readonly Dictionary<string, (DateTime Active, DateTime At, IReadOnlyList<ChatMessage> Messages)> closed = new();

        // Raw: null when `have` is still right. Null: there's nothing of it.
        async Task<(string Rev, string Load, long First, IReadOnlyList<SyncChats.Raw> Raw)?> Mine(string chat, long? before, string have, CancellationToken stop)
        {
            (string, string, long, IReadOnlyList<SyncChats.Raw>) Part(IReadOnlyList<ChatMessage> all)
            {
                var load = NameOf(all);
                var last = all[^1];
                var rev = $"{load}.{all.Count}.{SyncChats.Raw.TextOf(last)?.Length}.{last.Tools.Count}";
                if (before == null && rev == have) return (rev, load, 0, null);
                int end = (int)Math.Clamp(before ?? all.Count, 0, all.Count), from = Math.Max(0, end - Page);
                return (rev, load, from, all.Skip(from).Take(end - from).Select(SyncChats.Raw.Of).ToList());
            }
            if (Local == null) return null;
            // The one that's working, when it's open twice.
            var open = await Local.Look(now => now.Chats.Where(c => c.Uid == chat && c.Chat.Messages.Any(m => !m.IsNote)).OrderByDescending(c => c.Working).FirstOrDefault() is LocalChat c
                ? Part(c.Chat.Messages) : ((string, string, long, IReadOnlyList<SyncChats.Raw>)?)null);
            if (open != null) return open;
            if (store.SessionOf(chat) is not var (provider, session, active) || session == null) return null;
            await reading.WaitAsync(stop);   // a CLI's history: one at a time
            try
            {
                var now = DateTime.UtcNow;
                if (!closed.TryGetValue(chat, out var had) || had.Active != active || now - had.At > KeepClosed)
                {
                    if (await Task.Run(() => Local.Transcript(provider, session), stop) is not { Count: > 0 } messages) return null;
                    if (closed.Count >= KeptChats) closed.Remove(closed.MinBy(c => c.Value.At).Key);
                    closed[chat] = had = (active, now, messages);
                }
                return Part(had.Messages);
            }
            finally { reading.Release(); }
        }
    }
}
