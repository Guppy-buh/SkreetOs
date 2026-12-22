using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // A chat that's open in the app, as it is right now. Nothing here is filtered yet, and nothing here is ever sent as it is.
    internal sealed record LocalChat(string Uid, ChatSession Chat, string Tone, string Activity, bool Working, Guid? TurnId, int Queued);
    internal sealed record LocalApproval(ApprovalRequest Request, string ChatUid, bool CanStop);
    internal sealed record LocalNow(IReadOnlyList<LocalChat> Chats, IReadOnlyList<LocalApproval> Approvals, bool OrchestratorBusy, bool OrchestratorWatching);

    // The app's side of it: MainWindow (MainWindow.Sync.cs), a pretend one in tests.
    internal interface ILocalChats
    {
        // Runs look where the chats may be read, which is the window's thread. So it only picks things up.
        Task<T> Look<T>(Func<LocalNow, T> look);

        // A chat from its CLI's own history, for one that isn't open. Null: it's gone, or it isn't this profile's. On a background thread.
        IReadOnlyList<ChatMessage> Transcript(string provider, string sessionId);
    }

    // What the hub knows of a PC only while it's connected (docs/SYNC.md 4.3).
    internal sealed record SyncLive(IReadOnlyList<SyncChatState> Chats, IReadOnlyList<SyncApproval> Approvals, SyncOrchestratorState Orchestrator)
    {
        const int MostChats = 200, MostApprovals = 50, MostDetail = 8000;

        // Goes through the filter here, before anything is cut. All of it has to fit in one message, so a lot of it is cut shorter.
        public static SyncLive From(LocalNow now)
        {
            var live = From(now, MostDetail, 500);
            return Fits(live) ? live : Fits(live = From(now, 1000, 200)) ? live : From(now, 200, 60);
        }

        static bool Fits(SyncLive live) => JsonSerializer.SerializeToUtf8Bytes(live, JsonSerializerOptions.Web).Length <= SyncRules.MaxMessage / 2;

        static SyncLive From(LocalNow now, int detail, int line)
        {
            string Short(string text) => text == null ? null : Util.OneLine(SyncText.Clean(text), line);
            return new(
                now.Chats.Take(MostChats).Select(c => new SyncChatState(SyncId.FromDatabase(c.Uid), c.Tone, Short(c.Activity), c.Working, c.TurnId, c.Queued)).ToList(),
                now.Approvals.Take(MostApprovals).Select(a => new SyncApproval(a.Request.Id, SyncId.FromDatabase(a.ChatUid), Short(a.Request.Tool), Short(a.Request.Summary),
                    Util.Clip(SyncText.Clean(a.Request.Detail ?? ""), detail), Short(a.Request.Folder), a.Request.Risk.ToString(), Short(a.Request.RiskReason), a.CanStop, a.Request.ExpiresUtc)).ToList(),
                new SyncOrchestratorState(now.OrchestratorBusy, now.OrchestratorWatching));
        }

        // What it would show, compared before the filter runs, which is most of the work.
        public static string KeyOf(LocalNow n) => JsonSerializer.Serialize(new
        {
            chats = n.Chats.Select(c => new { c.Uid, c.Tone, c.Activity, c.Working, c.TurnId, c.Queued }),
            approvals = n.Approvals.Select(a => new { a.Request.Id, a.ChatUid, a.CanStop }), n.OrchestratorBusy, n.OrchestratorWatching
        });

        // As it arrived. The types filter it again.
        public static SyncLive Read(JsonElement m)
        {
            static List<T> All<T>(JsonElement m, string name, int most) =>
                Util.Has(m, name, out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() <= most
                    ? list.EnumerateArray().Select(x => x.Deserialize<T>(JsonSerializerOptions.Web) ?? throw new JsonException()).ToList() : throw new JsonException();
            var orchestrator = Util.Has(m, "orchestrator", out var o) && o.ValueKind == JsonValueKind.Object ? o.Deserialize<SyncOrchestratorState>(JsonSerializerOptions.Web) : new SyncOrchestratorState(false, false);
            return new(All<SyncChatState>(m, "chats", MostChats), All<SyncApproval>(m, "approvals", MostApprovals), orchestrator);
        }
    }

    // A PC's live state and the text of its chats, on their way to the hub (docs/SYNC.md 7.4 and 7.5). Records go through SyncFlow.
    //   live       {owner, chats[], approvals[], orchestrator}     all of it, whenever something changed
    //   chat.copy  {owner, on, share}                              what the person chose; share: the profile's other PCs may show them too. on → chat.have {chats[{chat, load, next}]}: where the hub's
    //                                                              copies end. off → the hub deletes what it has → chat.copied {on: false}
    //   chat.text  {owner, chat, load, first, start, more, active, messages[]} → chat.ack {chat, load, next}
    // Without a yes on the card not one message leaves this PC (SkreetStore.ChatText). Only chats in the chats table, so only ones held in SkreetOs.
    internal sealed class SyncChats
    {
        readonly SkreetStore store;
        readonly ILocalChats local;
        public SyncChats(SkreetStore store, ILocalChats local) => (this.store, this.local) = (store, local);

        public const int MostTools = 200;
        static readonly TimeSpan Answer = TimeSpan.FromMinutes(2);

        public TimeSpan EveryLive { get; init; } = TimeSpan.FromMilliseconds(250);
        public TimeSpan EveryText { get; init; } = TimeSpan.FromMilliseconds(500);
        public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;
        // A chat is on its way for the first time. Not for each new message: that's all the time.
        public bool Copying { get; private set; }
        // Copying changed, or the hub said that its messages are gone. On any thread.
        public event Action Changed;

        void SetCopying(bool on)
        {
            if (Copying == on) return;
            Copying = on;
            Changed?.Invoke();
        }

        // An open chat's messages under one numbering. It outlives a lost connection, but not the messages themselves: reopening or reloading
        // the chat makes another list, and so another load. Only used on the thread of Look and while a session waits for it.
        sealed class Load
        {
            public readonly Guid Id = Guid.NewGuid();
            public object List;
            public string Session;
            public int Count;
            public (string Text, int Tools) Last;   // the newest message as it was sent
            public bool Complete;                   // the database says that the hub has all of it
        }
        readonly Dictionary<string, Load> loads = new();

        Load LoadOf(LocalChat c)
        {
            var (list, session) = (c.Chat.Messages, c.Chat.SessionId);
            if (!loads.TryGetValue(c.Uid, out var l) || !ReferenceEquals(l.List, list) || list.Count < l.Count || l.Session != null && session != l.Session)
                loads[c.Uid] = l = new Load { List = list };
            (l.Session, l.Count) = (session, list.Count);
            return l;
        }

        // A message as it is in memory: the texts never change, only the lists around them.
        internal sealed record Raw(bool User, string Speaker, string Text, DateTime? Time, string[] Tools)
        {
            public static Raw Of(ChatMessage m) => new(m.IsUser, m.IsUser ? m.PcName == null ? null : "You, from " + m.PcName : string.IsNullOrEmpty(m.Model) ? m.Speaker : m.Model, TextOf(m), m.WrittenUtc,
                m.Tools.Select(t => t.Name + (string.IsNullOrEmpty(t.Input) ? "" : ": " + t.Input)).ToArray());

            // A tool call goes as one line, never what it returned (docs/SYNC.md 4.2).
            public static string TextOf(ChatMessage m) => m.CopyAs ?? m.Text;

            public SyncMessage Filtered() => new(User ? "user" : "agent", Speaker, Text, Time?.ToUniversalTime(),
                Tools.Length <= MostTools ? Tools : Tools.TakeLast(MostTools - 1).Prepend($"{Tools.Length - MostTools + 1} earlier tool calls").ToArray());
        }

        // Some of a chat, picked up to be sent. First: the number of the first message. Count: how many the chat had then. Whole: a load the hub
        // doesn't show yet.
        sealed record Part(string Uid, Load Load, Guid Id, long First, bool Start, bool Whole, List<Raw> Messages, long Count, bool Working, DateTime Active, DateTime At);

        // The same chat can be open in two panes. The hub gets the one that's working, else the one with the newest message, and otherwise
        // always the same one: they aren't the same list, so taking turns would send the whole chat again each time.
        IEnumerable<LocalChat> OnePane(LocalNow now) => now.Chats.Where(c => HasText(c.Chat)).GroupBy(c => c.Uid).Select(g => !g.Skip(1).Any() ? g.First() : g
            .OrderByDescending(c => c.Working).ThenByDescending(c => c.Chat.Messages.Where(m => !m.IsNote).Max(m => m.Ts?.ToUniversalTime()) ?? DateTime.MinValue)   // error messages have no time
            .ThenByDescending(c => loads.TryGetValue(c.Uid, out var l) && ReferenceEquals(l.List, c.Chat.Messages)).ThenByDescending(c => c.Chat.Messages.Count).First());

        // False: still being read, or its history is gone or can't be read, and all there is, is SkreetOs saying so. The hub keeps what it has.
        static bool HasText(ChatSession chat) => chat.Messages.Any(m => !m.IsNote);

        // send: false when the message wasn't sent, because the last argument said no when its turn came.
        // settled: said again and again while the hub has all it should have, and for each chat it got for the first time.
        public Session Begin(string profileId, Guid me, Func<object, SyncOrder, Func<bool>, Task<bool>> send, Action settled = null) => new(this, profileId, me, send, settled);

        internal sealed class Session(SyncChats all, string profileId, Guid me, Func<object, SyncOrder, Func<bool>, Task<bool>> send, Action settled)
        {
            readonly string owner = SyncId.ToDatabase(me);
            readonly object gate = new();
            TaskCompletionSource<Dictionary<string, (Guid Load, long Next)>> have;
            TaskCompletionSource gone;
            (string Chat, Guid Load, long Next, TaskCompletionSource Done) waiting;

            Dictionary<string, (Guid Load, long Next)> theirs = new();                // what the hub shows of each chat
            readonly Dictionary<string, (Guid Load, long Next)> halfway = new();      // a new load it doesn't show yet
            readonly HashSet<string> again = new();                                   // chats whose last message was sent once more in this session
            readonly Dictionary<string, DateTime> tried = new();                      // closed chats that were looked up, and when they had last been used
            Dictionary<string, ChatToCopy> known = new();
            DateTime knownAt = DateTime.MinValue;
            bool shared;                                                              // what the hub was told about the profile's other PCs

            // ---------------- live state ----------------
            public async Task Live(CancellationToken stop)
            {
                string said = null;
                while (true)
                {
                    var (now, key) = await all.local.Look(n => (n, SyncLive.KeyOf(n)));
                    if (key != said)
                    {
                        var live = SyncLive.From(now);
                        await send(new { type = "live", profileId, owner, chats = live.Chats, approvals = live.Approvals, orchestrator = live.Orchestrator }, SyncOrder.Live, null);
                        said = key;
                    }
                    await Task.Delay(all.EveryLive, stop);
                }
            }

            // ---------------- chat text ----------------
            // records: done once the hub has had a first round of records, so it knows the chats these messages belong to.
            public async Task Text(Task records, CancellationToken stop)
            {
                (ChatTextAnswer, bool)? told = null;
                try
                {
                    while (true)
                    {
                        var answer = all.store.ChatText();
                        bool share = all.store.ChatTextForOthers() == true;
                        if ((answer, share) != told)
                        {
                            shared = share;
                            told = (await Tell(answer, share, stop), share);
                            // Another answer doesn't wait for the records either.
                            while (answer == ChatTextAnswer.Yes && !records.IsCompleted && Same())
                            {
                                await Task.WhenAny(records, Task.Delay(all.EveryText, stop));
                                stop.ThrowIfCancellationRequested();   // WhenAny doesn't throw, and a session that ends would wait for this for ever
                            }
                            if (answer == ChatTextAnswer.Yes && records.IsCompleted) await records;
                            stop.ThrowIfCancellationRequested();
                            continue;   // it may have changed meanwhile
                        }
                        if (answer == ChatTextAnswer.Yes) await Round(stop);
                        all.SetCopying(false);
                        settled?.Invoke();
                        await Task.Delay(all.EveryText, stop);
                    }
                }
                finally { all.SetCopying(false); }
            }

            // Still a yes, and the same one. If not, what's being copied stops, so the hub hears of it first.
            bool Same() => all.store.ChatText() == ChatTextAnswer.Yes && all.store.ChatTextForOthers() == true == shared;

            async Task<ChatTextAnswer> Tell(ChatTextAnswer answer, bool share, CancellationToken stop)
            {
                bool on = answer == ChatTextAnswer.Yes;
                var here = new TaskCompletionSource<Dictionary<string, (Guid, long)>>(TaskCreationOptions.RunContinuationsAsynchronously);
                var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate) { have = here; gone = deleted; }
                await send(new { type = "chat.copy", profileId, owner, on, share }, SyncOrder.Live, null);
                if (on)
                {
                    theirs = await here.Task.WaitAsync(Answer, stop);
                    halfway.Clear(); again.Clear(); tried.Clear();
                    return answer;
                }
                await deleted.Task.WaitAsync(Answer, stop);
                if (answer == ChatTextAnswer.Deleting)
                {
                    all.store.ChatTextDeleted();
                    all.Changed?.Invoke();
                }
                return ChatTextAnswer.No;
            }

            // Everything the hub lacks: open chats first, each up to its newest message, then the ones that aren't open.
            async Task Round(CancellationToken stop)
            {
                var done = new HashSet<string>();
                while (true)
                {
                    if (all.Now() - knownAt > TimeSpan.FromSeconds(1) || all.Now() < knownAt) Refresh();
                    var chats = known;
                    var (part, marks, open) = await all.local.Look(n => (Pick(n, chats, done, out var m), m, n.Chats.Where(c => c.Chat.Messages.Count > 0 || c.Chat.SessionId != null).Select(c => c.Uid).ToHashSet()));
                    foreach (var (uid, load, next, at) in marks) all.store.SentText(uid, SyncId.ToDatabase(load), next, at);
                    if (part != null)
                    {
                        if (await Send(part, stop) is not bool more) return;
                        if (!more) done.Add(part.Uid);
                        continue;
                    }
                    var closed = chats.Values.FirstOrDefault(c => !open.Contains(c.Uid) && c.SessionId != null && Lacks(c) && (!tried.TryGetValue(c.Uid, out var at) || at != c.ActiveUtc));
                    if (closed == null) return;
                    tried[closed.Uid] = closed.ActiveUtc;
                    if (!await SendClosed(closed, stop)) return;
                    done.Clear();   // the open ones may have gone on
                }
            }

            void Refresh()
            {
                known = all.store.ChatsToCopy(all.Now() - SyncReplica.KeepText).ToDictionary(c => c.Uid);
                knownAt = all.Now();
            }

            bool Lacks(ChatToCopy c) => !c.Complete || !theirs.TryGetValue(c.Uid, out var there) || SyncId.ToDatabase(there.Load) != c.Load || there.Next != c.Next;

            // On the thread of the chats: the next messages of the first open chat that has news. marks: chats that turned out to be all there.
            Part Pick(LocalNow now, Dictionary<string, ChatToCopy> chats, HashSet<string> done, out List<(string Uid, Guid Load, long Next, DateTime At)> marks)
            {
                marks = new();
                foreach (var c in all.OnePane(now))
                {
                    var messages = c.Chat.Messages;
                    if (done.Contains(c.Uid) || !chats.TryGetValue(c.Uid, out var row)) continue;
                    var load = all.LoadOf(c);
                    long first;
                    bool start = false, whole = false;
                    if (halfway.TryGetValue(c.Uid, out var half) && half.Load == load.Id) (first, whole) = (half.Next, true);
                    else if (theirs.TryGetValue(c.Uid, out var there) && there.Load == load.Id && there.Next <= messages.Count)
                    {
                        first = there.Next;
                        // The last one it has goes again after a reconnect, and when it has grown.
                        if (first > 0 && (!again.Contains(c.Uid) || (Raw.TextOf(messages[(int)first - 1]), messages[(int)first - 1].Tools.Count) != load.Last)) first--;
                    }
                    else (first, start, whole) = (Math.Max(0, messages.Count - SyncReplica.KeepMessages), true, true);
                    if (first < messages.Count)
                        return new Part(c.Uid, load, load.Id, first, start, whole, messages.Skip((int)first).Take(SyncReplica.MostInOne).Select(Raw.Of).ToList(), messages.Count, c.Working, row.ActiveUtc, all.Now());
                    if (c.Working) load.Complete = false;
                    else if (!load.Complete) { load.Complete = true; marks.Add((c.Uid, load.Id, first, all.Now())); }
                }
                return null;
            }

            // True: there's more of this chat. Null: the person gave another answer meanwhile.
            async Task<bool?> Send(Part p, CancellationToken stop)
            {
                if (p.Whole) all.SetCopying(true);
                var messages = Fill(p.Messages);
                long next = p.First + messages.Count;
                bool more = next < p.Count;
                if (!await Acknowledged(p.Uid, p.Id, next, new
                {
                    type = "chat.text", profileId, owner, chat = p.Uid, load = SyncId.ToDatabase(p.Id), first = p.First, start = p.Start, more, active = p.Active, messages
                }, stop)) return null;
                if (p.Whole && more) halfway[p.Uid] = (p.Id, next);
                else
                {
                    halfway.Remove(p.Uid);
                    theirs[p.Uid] = (p.Id, next);
                    again.Add(p.Uid);
                }
                bool complete = !more && !p.Working;
                if (p.Load != null)
                {
                    var last = p.Messages[messages.Count - 1];
                    p.Load.Last = (last.Text, last.Tools.Length);
                    p.Load.Complete = complete;
                }
                if (!p.Whole || !more) all.store.SentText(p.Uid, SyncId.ToDatabase(p.Id), next, complete ? p.At : null);
                if (p.Whole && !more) settled?.Invoke();   // not for a last message that goes again after each reconnect: that's no progress
                return more;
            }

            // As many as fit in one message, and at least one.
            static List<SyncMessage> Fill(List<Raw> raw)
            {
                var messages = new List<SyncMessage>();
                int bytes = 0;
                foreach (var r in raw)
                {
                    var m = r.Filtered();
                    bytes += JsonSerializer.SerializeToUtf8Bytes(m, JsonSerializerOptions.Web).Length;
                    if (bytes > SyncWire.MaxBytes && messages.Count > 0) break;
                    messages.Add(m);
                }
                return messages;
            }

            // A chat that isn't open, from its CLI's history: written while the hub was away, or before the yes. False: the person turned it off.
            async Task<bool> SendClosed(ChatToCopy c, CancellationToken stop)
            {
                var at = all.Now();
                var messages = await Task.Run(() => all.local.Transcript(c.Provider, c.SessionId), stop);
                if (messages == null || messages.Count == 0) return true;
                var id = Guid.NewGuid();
                bool start = true;
                for (long first = Math.Max(0, messages.Count - SyncReplica.KeepMessages); first < messages.Count; start = false)
                {
                    var part = new Part(c.Uid, null, id, first, start, true, messages.Skip((int)first).Take(SyncReplica.MostInOne).Select(Raw.Of).ToList(), messages.Count, false, c.ActiveUtc, at);
                    if (await Send(part, stop) is null) return false;
                    first = halfway.TryGetValue(c.Uid, out var half) ? half.Next : messages.Count;
                }
                return true;
            }

            // False: the person gave another answer, also when that was while the message waited for its turn.
            async Task<bool> Acknowledged(string chat, Guid load, long next, object message, CancellationToken stop)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate) waiting = (chat, load, next, done);
                if (!await send(message, SyncOrder.Text, Same)) return false;
                await done.Task.WaitAsync(Answer, stop);   // TimeoutException: the connection starts again
                return true;
            }

            // ---------------- what the hub says ----------------
            // True when it was one of these.
            public bool Take(JsonElement m)
            {
                try
                {
                    switch (Util.Str(m, "type"))
                    {
                        case "chat.have":
                            if (!Util.Has(m, "chats", out var list) || list.ValueKind != JsonValueKind.Array) throw new JsonException();
                            var there = list.EnumerateArray().ToDictionary(c => SyncId.ToDatabase(IdOf(c, "chat")), c => (IdOf(c, "load"), Util.Num(c, "next")));
                            lock (gate) have?.TrySetResult(there);
                            return true;
                        case "chat.copied":
                            lock (gate) gone?.TrySetResult();
                            return true;
                        case "chat.ack":
                            var (chat, load, next) = (SyncId.ToDatabase(IdOf(m, "chat")), IdOf(m, "load"), Util.Num(m, "next"));
                            lock (gate) if (waiting.Done != null && waiting.Chat == chat && waiting.Load == load && waiting.Next == next) waiting.Done.TrySetResult();
                            return true;
                        default: return false;
                    }
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { throw SyncRules.Refusal(SyncCode.Malformed); }
            }
        }

        internal static Guid IdOf(JsonElement e, string name) => Guid.TryParse(Util.Str(e, name), out var id) && id != Guid.Empty ? id : throw new JsonException();

        // ---------------- a CLI's history ----------------
        // Looking through all of it takes a while, so the list is kept for a short time. One caller at a time.
        internal sealed class Transcripts(Func<AppConfig> config)
        {
            static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
            readonly Dictionary<string, (DateTime At, string Root, List<SessionInfo> Sessions)> lists = new();

            public IReadOnlyList<ChatMessage> Read(string provider, string sessionId)
            {
                if (string.IsNullOrEmpty(sessionId) || !Providers.IsChat(provider) || Scanner.ById(provider) is not Source source) return null;
                try
                {
                    var root = Scanner.RootOf(config(), source);
                    if (Profiles.Refusal(root, orAbove: true) != null) return null;
                    if (!lists.TryGetValue(provider, out var l) || l.Root != root || DateTime.UtcNow - l.At > Fresh || l.At > DateTime.UtcNow)
                        lists[provider] = l = (DateTime.UtcNow, root, source.List(root));
                    return l.Sessions.FirstOrDefault(s => s.Id == sessionId) is SessionInfo found ? source.Get(root, found).Where(m => m.HasText || m.HasTools).ToList() : null;
                }
                catch (Exception) { return null; }   // unreadable: the hub keeps what it has
            }
        }
    }
}
