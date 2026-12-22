using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // The hub and the profile's other PCs as this PC sees them (docs/SYNC.md 19): their records from this PC's copies, and what the hub says of them
    // while it's connected (SyncPeers). SyncPc owns it, and it never opens a connection of its own. What someone asks of the hub here goes out only while
    // the hub is connected: nothing waits on this PC. When the answer got lost, the hub is asked what became of that id; the order itself is never sent
    // again, so nothing runs late or twice. Texts that look like keys are never kept, and messages of chats are only passed to whoever has the chat open.
    internal sealed class SyncOthers : IOtherComputers
    {
        // The connection there is now. Able: the hub's version knows all this. Upload: a file for a chat (or a draft's id) → its id there, or why not.
        internal sealed record Line(Func<object, SyncOrder, Task> Send, Func<string, string, CancellationToken, Task<(string Id, string Problem)>> Upload, bool Able, CancellationToken End);

        sealed record Peer(string Name, bool Online, DateTime? Since, DateTime? Seen, DateTime? Copied, bool Text, bool Old, IReadOnlySet<Guid> Worked, SyncLive Live);

        // An order that went out and has no answer yet. Lost: whoever asked has been told so, and hears the rest from the list.
        sealed class Asked(RemoteCommand shown)
        {
            public RemoteCommand Shown = shown;
            public bool Lost;
            public bool Had;     // the hub took it, so if it doesn't know it any more, that's no word on what became of it
            public readonly TaskCompletionSource<RemoteOrdered> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        const int MostLost = 20, MostOrders = 200, MostOurs = 300;
        static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);   // a first copy changes with every message: not read each time
        static readonly IReadOnlySet<Guid> Nobody = new HashSet<Guid>();
        static readonly RemoteOthers Nothing = new(Array.Empty<RemoteComputer>(), Array.Empty<RemoteOtherTask>(), Array.Empty<RemoteOtherChat>(), Array.Empty<RemoteOtherNeed>(), Array.Empty<RemoteOtherApproval>(), Array.Empty<RemoteCommand>());

        public TimeSpan AskAgain { get; init; } = TimeSpan.FromSeconds(5);
        const int MostAsks = 30;
        // The hub throws away what became of an order after 30 days (Store.cs). After about that long "it never got here" may just be forgotten.
        public TimeSpan HubRemembers { get; init; } = TimeSpan.FromDays(29);
        // What was asked for here since the app started, as last heard. The hub's own list forgets after a day, and nobody may have looked by then: what
        // you wrote for one that wasn't done could no longer be had back. Listed: it was on that list. In memory only.
        readonly Dictionary<string, (RemoteCommand Command, bool Listed)> ours = new();
        public TimeSpan AnswerWait { get; init; } = TimeSpan.FromSeconds(30);   // long enough to connect again once or twice
        static readonly TimeSpan PageWait = TimeSpan.FromSeconds(20), ViewWait = TimeSpan.FromSeconds(50);

        internal const string Offline = "The hub can't be reached right now, so nothing was sent. Try again when it's connected.",
            OldHub = "SkreetOs on the hub is too old for this. Update it there.",
            NotThere = "The connection to the hub ended before this got there, so nothing was done. You can send it again.",
            NoAnswer = "The connection to the hub ended before it answered, so this may have been done. Don't send it again yet: SkreetOs asks the hub what became of it as soon as it's back.";

        readonly object reading = new(), gate = new();   // reading: the copies, which can take a moment. gate: everything else, never for long
        public event Action Changed;
        void Say() => Changed?.Invoke();

        // under gate
        string hub, grant, profileId;
        Line line;
        bool heard;   // whether the hub said in this connection if this PC may use it
        DateTime? since, lastHub;
        readonly Dictionary<string, Peer> peers = new();
        HashSet<string> listed;
        IReadOnlyList<RemoteCommand> orders = Array.Empty<RemoteCommand>();
        readonly Dictionary<string, Asked> asked = new();
        readonly Dictionary<string, TaskCompletionSource<JsonElement>> questions = new();
        long version;   // goes up with all of it

        // under reading
        SyncReplica copies;
        volatile IReadOnlyDictionary<string, SyncCopy> read = new Dictionary<string, SyncCopy>();
        readonly Dictionary<string, (SyncPosition, SyncPosition, int)> readAs = new();
        long readOf = -1, readAt, builtOf = -1;
        bool again;
        RemoteOthers built = Nothing;

        bool withdrawn;         // under gate: the last the hub said was no. That stays so while it can't be reached, unlike a yes
        volatile bool paired;   // of its own: the window asks this, and must never wait for the rest
        public bool Paired => paired;

        // ---------------- from SyncPc ----------------
        public void Open(string hubDevice, string profile, DateTime? synced)
        {
            lock (gate)
            {
                if (hub == hubDevice && profileId == profile) return;
                (hub, profileId, lastHub) = (hubDevice, profile, synced);
                paired = hubDevice != null;
                version++;
            }
            Say();
        }

        // The pairing is over: nothing of the others is left here.
        public void Clear()
        {
            lock (reading)
            {
                copies = null;
                read = new Dictionary<string, SyncCopy>();
                readAs.Clear();
                (readOf, built) = (-1, Nothing);
                lock (gate)
                {
                    (hub, grant, profileId, line, since, lastHub, listed) = (null, null, null, null, null, null, null);
                    paired = false;
                    peers.Clear();
                    orders = Array.Empty<RemoteCommand>();
                    foreach (var a in asked.Values) a.Answer.TrySetResult(new(null, "This PC isn't paired with that hub any more.", 409));
                    asked.Clear();
                    ours.Clear();
                    withdrawn = false;
                    Hush();
                    version++;
                }
            }
            Say();
        }

        // What was copied before, for while the hub can't be reached. The file isn't held on to.
        public void Load(string file, Profile kind, string profile)
        {
            if (!File.Exists(file)) return;
            lock (reading)
                try { using var c = SyncReplica.Open(file, kind, profile); ReadAll(c); lock (gate) version++; }
                catch (Exception ex) when (ex is IOException or SyncRefusedException or InvalidOperationException) { }   // connecting says what's wrong with it
            Say();
        }

        // Connected. Whatever still lacks its answer is asked for, and only that.
        public void Begin(SyncReplica copies, Line line)
        {
            List<string> lost;
            lock (reading)
            {
                (this.copies, readOf) = (copies, -1);
                lock (gate)
                {
                    (this.line, since, grant, listed, heard) = (line, DateTime.UtcNow, null, null, false);
                    // What the hub took before this connection is on its next list, unless it has ended.
                    foreach (var id in ours.Keys.ToList()) ours[id] = (ours[id].Command, true);
                    version++;
                    lost = line.Able ? asked.Where(a => a.Value.Shown.EndedUtc == null).Select(a => a.Key).ToList() : new();
                }
            }
            foreach (var id in lost) _ = Post(line, new { type = "order.ask", profileId, id }, SyncOrder.Command);
            Say();
        }

        // Disconnected: the copies are closed after this. What the others were doing right now isn't known any more.
        public void Ended(Line line)
        {
            lock (reading)
            {
                lock (gate) if (this.line != line) return;
                try { ReadAll(copies); } catch (Exception ex) when (ex is IOException or InvalidOperationException or SyncRefusedException) { }
                copies = null;
                lock (gate)
                {
                    (this.line, since, lastHub) = (null, null, DateTime.UtcNow);
                    foreach (var (owner, p) in peers.ToList())
                        peers[owner] = p with { Online = false, Since = null, Seen = p.Online ? DateTime.UtcNow : p.Seen, Live = null, Worked = p.Live == null ? p.Worked : p.Live.Chats.Where(c => c.Working).Select(c => c.ChatUid).ToHashSet() };
                    Hush();
                    version++;
                }
            }
            Say();
        }

        // Under gate. Nobody answers these any more.
        void Hush()
        {
            foreach (var q in questions.Values) q.TrySetCanceled();
            questions.Clear();
        }

        // Another record arrived, or a computer isn't on the hub's list any more. from: whose copies there may be.
        public void Copied(IEnumerable<Guid> from = null)
        {
            if (from != null)
                lock (gate)
                {
                    listed = from.Select(SyncId.ToDatabase).ToHashSet();
                    foreach (var gone in peers.Keys.Where(k => !listed.Contains(k)).ToList()) peers.Remove(gone);
                    version++;
                }
            Say();
        }

        // One message from the hub. True when it was about the others. me: this PC, which the hub never tells about.
        public bool Take(JsonElement m, string me)
        {
            try
            {
                switch (Util.Str(m, "type"))
                {
                    case "allowed":
                        var yes = Util.Bool(m, "on") ? Util.Str(m, "grant") : null;
                        if (Util.Bool(m, "on") && !SkreetStore.IsUid(yes)) throw new JsonException();
                        lock (gate) { grant = yes; heard = true; withdrawn = yes == null; version++; }
                        break;
                    case "peer":
                        var owner = Util.Str(m, "owner");
                        if (!SkreetStore.IsUid(owner)) throw new JsonException();
                        if (owner == me) throw SyncRules.Refusal(SyncCode.NotOwner);
                        var worked = Util.Has(m, "worked", out var w) && w.ValueKind == JsonValueKind.Array ? w.EnumerateArray().Select(x => SyncId.FromDatabase(x.GetString())).ToHashSet() : Nobody;
                        var live = Util.Has(m, "live", out var l) && l.ValueKind == JsonValueKind.Object ? SyncLive.Read(l) : null;
                        var peer = new Peer(Util.OneLine(Util.Str(m, "name") ?? "", 40), Util.Bool(m, "online"), Util.Date(Util.Str(m, "since")), Util.Date(Util.Str(m, "seen")), Util.Date(Util.Str(m, "copied")), Util.Bool(m, "text"), Util.Bool(m, "old"), worked, live);
                        lock (gate) { if (line == null) return true; peers[owner] = peer; version++; }
                        break;
                    case "orders":
                        if (!Util.Has(m, "list", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MostOrders) throw new JsonException();
                        var all = list.Deserialize<List<RemoteCommand>>(JsonSerializerOptions.Web);
                        if (all.Any(c => c == null || !SkreetStore.IsUid(c.Id))) throw new JsonException();
                        var ended = new List<string>();
                        Line to;
                        lock (gate)
                        {
                            to = line;
                            orders = all;
                            foreach (var c in all)
                                if (ours.ContainsKey(c.Id) || asked.TryGetValue(c.Id, out var a) && a.Lost) { asked.Remove(c.Id); ours[c.Id] = (c, true); }
                            // Ended before its own answer came: that's the answer. Else "no answer" would hide it when the connection breaks now.
                            foreach (var c in all.Where(c => !(c.State is "Waiting" or "Delivered")))
                                if (asked.Remove(c.Id, out var a)) { ours[c.Id] = (c, true); a.Answer.TrySetResult(new(c)); }
                            // The hub lists everything that's on its way, so this one ended without this PC hearing how. It knows that for longer than it lists it.
                            var here = all.Select(c => c.Id).ToHashSet();
                            foreach (var (id, was) in ours.Where(x => x.Value.Listed && (x.Value.Command.State is "Waiting" or "Delivered") && !here.Contains(x.Key)).ToList())
                            {
                                ours.Remove(id);
                                asked[id] = new(was.Command with { State = nameof(CommandState.Unknown), Message = "SkreetOs asks the hub what became of it." }) { Lost = true, Had = true };
                                ended.Add(id);
                            }
                            Trim();
                            version++;
                        }
                        foreach (var id in ended)
                        {
                            if (to is { Able: true }) _ = Post(to, new { type = "order.ask", profileId, id }, SyncOrder.Command);
                            _ = AskOn(id);
                        }
                        break;
                    case "ordered": Answered(m); break;
                    case "chat.page" or "view.result":
                        TaskCompletionSource<JsonElement> who;
                        lock (gate) questions.Remove(Util.Str(m, "id") ?? "", out who);
                        who?.TrySetResult(m);
                        return true;
                    default: return false;
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or NotSupportedException or ArgumentException or InvalidOperationException) { throw SyncRules.Refusal(SyncCode.Malformed); }
            Say();
            return true;
        }

        static RemoteCommand Unheard(RemoteCommand c) => c with { State = nameof(CommandState.Unknown), EndedUtc = DateTime.UtcNow, Message = "This PC didn't hear in time what became of it. Look on the hub before you ask for it again." };

        // Under gate. Only what was done: one that wasn't may be the way back to what you wrote.
        void Trim()
        {
            foreach (var id in ours.Where(x => x.Value.Command.State == nameof(CommandState.Done) && !SyncCommand.Partly(x.Value.Command)).OrderByDescending(x => x.Value.Command.AtUtc).Skip(MostOurs).Select(x => x.Key).ToList()) ours.Remove(id);
        }

        void Answered(JsonElement m)
        {
            var id = Util.Str(m, "id") ?? "";
            var command = Util.Has(m, "command", out var c) && c.ValueKind == JsonValueKind.Object ? c.Deserialize<RemoteCommand>(JsonSerializerOptions.Web) : null;
            var secret = Util.Has(m, "secret", out var s) && s.ValueKind == JsonValueKind.Object ? new SecretHit(Util.OneLine(Util.Str(s, "why") ?? "", 200), Util.OneLine(Util.Str(s, "masked") ?? "", 100), 0, 0) : null;
            bool unknown = Util.Bool(m, "unknown");
            lock (gate)
            {
                if (!asked.TryGetValue(id, out var a)) return;
                // The hub had a problem of its own. That doesn't say what became of it, so it stays on the list and is asked for again.
                if (Util.Bool(m, "unsure") && command == null) { a.Answer.TrySetResult(null); return; }
                var problem = Util.OneLine(Util.Str(m, "problem") ?? "The hub couldn't do that.", 400);
                // It wasn't done; whoever stopped waiting for it finds that on the list.
                bool forgotten = unknown && (a.Had || DateTime.UtcNow - a.Shown.AtUtc >= HubRemembers);
                if (a.Lost && forgotten) a.Shown = Unheard(a.Shown);
                else if (a.Lost && command == null) a.Shown = a.Shown with
                {
                    State = nameof(CommandState.NotSent), EndedUtc = DateTime.UtcNow,
                    Message = unknown ? "This never got to the hub, so nothing was done." : secret != null ? "The text looks like it contains a key or password, so nothing was done." : problem
                };
                else asked.Remove(id);
                if (command != null && !ours.ContainsKey(id)) ours[id] = (command, orders.Any(o => o.Id == id));
                version++;
                a.Answer.TrySetResult(command != null ? new(command) : secret != null ? new(null, Secret: secret) : new(null, forgotten ? Unheard(a.Shown).Message : unknown ? NotThere : problem, 409));
            }
        }

        // ---------------- to look at ----------------
        public RemoteOthers State()
        {
            lock (reading)
            {
                if (copies is SyncReplica c && c.Changes != readOf)
                {
                    if (readOf < 0 || Environment.TickCount64 - readAt >= Settle.TotalMilliseconds)
                    {
                        try { ReadAll(c); lock (gate) version++; }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }   // busy or damaged: what was read before stays, and the next question tries again
                    }
                    else if (!again) { again = true; _ = System.Threading.Tasks.Task.Delay(Settle).ContinueWith(_ => { lock (reading) again = false; Say(); }); }   // nothing else may change after this
                }
                lock (gate)
                {
                    if (hub == null) return Nothing;
                    if (builtOf == version) return built;
                    var all = new SyncShown(DateTime.UtcNow);
                    bool on = line != null, able = line?.Able != false;
                    var others = read.Keys.Union(peers.Keys).Where(o => o != hub && (listed == null || listed.Contains(o)));
                    string NameOf(string owner) => read.GetValueOrDefault(owner)?.Records.Select(r => r.Body).OfType<SyncComputer>().FirstOrDefault()?.Name ?? (peers.GetValueOrDefault(owner)?.Name is { Length: > 0 } name ? name : null);
                    var mine = peers.GetValueOrDefault(hub);
                    all.Add(new SyncSeen(hub, NameOf(hub) ?? "The hub", on, since, on ? null : lastHub, on ? mine?.Live : null, on && able, mine?.Worked ?? Nobody,
                        !able ? "update" : grant != null ? "on" : withdrawn || on && heard ? "off" : null, able ? null : "SkreetOs on the hub is older, so what it's doing right now and its chats can't be shown here. Update it there.", Hub: true), read.GetValueOrDefault(hub) ?? SyncCopy.Empty);
                    foreach (var owner in others.OrderBy(o => NameOf(o), StringComparer.CurrentCultureIgnoreCase).ThenBy(o => o, StringComparer.Ordinal))
                    {
                        var p = peers.GetValueOrDefault(owner);
                        var copy = read.GetValueOrDefault(owner) ?? SyncCopy.Empty;
                        var notice = !on ? "The hub can't be reached, so SkreetOs can't tell what this PC is doing."
                            : !able ? "What this PC is doing right now is shown once the hub is updated."
                            : p?.Old == true ? "SkreetOs on this PC is older, so its chat messages can't be shown here. Update it there." : null;
                        all.Add(new SyncSeen(owner, NameOf(owner) ?? "Another PC", on && p?.Online == true, p?.Since, p?.Seen, p?.Live, p?.Text == true, p?.Worked ?? Nobody, "phone", notice), copy with { Synced = Older(p?.Copied, copy.Synced, on) });
                    }
                    built = all.Done(asked.Values.Where(a => a.Lost).Select(a => a.Shown).Concat(orders).Concat(ours.Values.Select(x => x.Command)).DistinctBy(o => o.Id).OrderByDescending(o => o.AtUtc).ToList());
                    builtOf = version;
                    return built;
                }
            }
        }

        // How new what's shown is. While connected this PC has what the hub has, so it's as new as the hub's copy; after that the older of both.
        static DateTime? Older(DateTime? hubs, DateTime? own, bool on) => hubs is not DateTime h ? own : on || own is not DateTime o || h < o ? h : o;

        // Under reading. A computer whose records are where they were isn't read again.
        void ReadAll(SyncReplica c)
        {
            if (c == null) return;
            var at = c.Changes;
            var next = new Dictionary<string, SyncCopy>();
            foreach (var o in c.Owners())
            {
                var owner = SyncId.ToDatabase(o);
                var had = read.GetValueOrDefault(owner);
                var now = (c.Position(o), c.Seen(o), c.Generation);
                bool same = had != null && readAs.TryGetValue(owner, out var was) && was == now;
                next[owner] = new SyncCopy(c.SyncedAt(o), same ? had.Records : c.Records(o, had?.Records), SyncCopy.Empty.Texts);
                readAs[owner] = now;
            }
            foreach (var gone in readAs.Keys.Where(k => !next.ContainsKey(k)).ToList()) readAs.Remove(gone);
            (read, readOf, readAt) = (next, at, Environment.TickCount64);
        }

        (string Owner, T Data)? Find<T>(string uid) where T : SyncData
        {
            if (!SkreetStore.IsUid(uid)) return null;
            var id = SyncId.FromDatabase(uid);
            string first;
            lock (gate) first = hub;
            foreach (var (owner, copy) in read.OrderByDescending(o => o.Key == first))   // what's the hub's own is never taken for another's
                if (copy.Records.FirstOrDefault(r => r.Uid == id && r.Body is T) is ISyncRecord found) return (owner, (T)found.Body);
            return null;
        }

        public RemoteOtherTaskDetail Task(string uid)
        {
            if (Find<SyncTask>(uid) is not var (owner, t)) return null;
            return new(uid, t.Prompt, t.Summary, (read.GetValueOrDefault(owner)?.Records.FirstOrDefault(r => r.Uid == t.ProjectUid)?.Body as SyncProject)?.Folder);
        }

        // ---------------- asking the hub ----------------
        static async Task Post(Line line, object message, SyncOrder order)
        {
            try { await line.Send(message, order); }
            catch (Exception ex) when (SyncPc.Network(ex) || ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }   // the session ends, and that says the rest
        }

        // Something to show, asked while the connection lasts. The answer isn't kept.
        async Task<(JsonElement? Answer, string Problem)> Ask(string id, Func<string, object> message, TimeSpan wait)
        {
            Line to;
            var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if ((to = line) == null) return (null, "The hub can't be reached right now, so this can't be shown.");
                if (!to.Able) return (null, OldHub);
                questions[id] = answer;
            }
            try
            {
                await Post(to, message(id), SyncOrder.Live);
                var m = await answer.Task.WaitAsync(wait);
                return Util.Str(m, "problem") is string problem ? (null, Util.OneLine(problem, 400)) : (m, null);
            }
            catch (TimeoutException) { return (null, "The hub took too long. Try again in a moment."); }
            catch (OperationCanceledException) { return (null, "The connection to the hub ended, so this can't be shown right now."); }
            finally { lock (gate) questions.Remove(id); }
        }

        public async Task<OtherMessages> Messages(string chatUid, long? before = null, string have = null)
        {
            static OtherMessages No(string why) => new(null, null, 0, false, null, why);
            if (Find<SyncChat>(chatUid) is not var (owner, _)) return No("This chat isn't on that computer any more.");
            var (answer, problem) = await Ask(SkreetStore.NewUid(), id => new { type = "chat.open", profileId, id, owner, chat = chatUid, before, have }, PageWait);
            if (answer is not JsonElement a) return No(problem);
            try
            {
                string rev = Util.Str(a, "rev"), load = Util.Str(a, "load");
                if (Util.Bool(a, "same")) return new(rev, load, 0, false, null);
                if (!Util.Has(a, "messages", out var list) || list.ValueKind != JsonValueKind.Array) return No("The hub's answer couldn't be read.");
                // The type takes out what looks like a key once more.
                var messages = list.Deserialize<List<SyncMessage>>(JsonSerializerOptions.Web).Select(m => new RemoteMessage(m.Role == "user" ? "user" : "agent", m.Speaker, m.Text, m.Tools ?? Array.Empty<string>(), m.Time)).ToList();
                return new(rev, load, Util.Num(a, "first"), Util.Bool(a, "earlier"), messages);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or NullReferenceException) { return No("The hub's answer couldn't be read."); }
        }

        async Task<(T, string)> View<T>(string uid, string file, string part, Func<T, bool> whole) where T : class
        {
            string hubNow, yes;
            lock (gate) (hubNow, yes) = (hub, grant);
            if (Find<SyncTask>(uid) is not var (owner, _)) return (null, "That task isn't on that computer any more.");
            if (owner != hubNow) return (null, SyncHubCommands.OnlyPhone);
            if (yes == null) { lock (gate) if (line is { Able: true }) return (null, SyncHubCommands.NotFromPc); }
            var (answer, problem) = await Ask(SkreetStore.NewUid(), id => new { type = "view", profileId, id, view = file == null ? "changes" : "diff", task = uid, file, control = yes }, ViewWait);
            if (answer is not JsonElement a) return (null, problem);
            try { return Util.Has(a, part, out var p) && p.Deserialize<T>(JsonSerializerOptions.Web) is T t && whole(t) ? (t, null) : (null, "The hub's answer couldn't be read."); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { return (null, "The hub's answer couldn't be read."); }
        }

        public Task<(RemoteChanges Changes, string Problem)> TaskChanges(string uid) => View<RemoteChanges>(uid, null, "changes", c => c.Changes != null);
        public Task<(RemoteDiff Diff, string Problem)> TaskDiff(string uid, string fileId) => View<RemoteDiff>(uid, fileId ?? "", "diff", d => d is { Lines: not null, File: not null });

        public async Task<RemoteOrdered> Order(OtherOrder o)
        {
            static RemoteOrdered No(string why, int status = 409) => new(null, why, status);
            Line to;
            string yes;
            lock (gate)
            {
                if (hub == null || o.Target != hub) return No(SyncHubCommands.OnlyPhone, 403);
                if ((to = line) == null) return No(Offline, 503);
                if (!to.Able) return No(OldHub);
                if ((yes = grant) == null) return No(SyncHubCommands.NotFromPc, 403);
            }
            // Asked here first, so a key doesn't even leave this PC before the person said so. The hub looks as well.
            if (!o.Anyway && new[] { "text", "prompt", "title" }.Select(n => o.Args.GetValueOrDefault(n) as string).Where(t => t != null).Select(SecretFilter.Find).FirstOrDefault(h => h != null) is SecretHit hit) return new(null, Secret: hit);

            var files = o.Files ?? Array.Empty<string>();
            string draft = files.Count > 0 && !o.Args.ContainsKey("chat") ? "new-" + SkreetStore.NewUid() : null;
            var sent = new List<string>();
            if (files.Count > RemoteUploads.MaxPerMessage) return No($"At most {RemoteUploads.MaxPerMessage} files can go with one message.");
            foreach (var f in files)
            {
                var (file, why) = (default(string), default(string));
                try { (file, why) = await to.Upload(draft ?? o.Args["chat"] as string, f, to.End); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { why = $"{Path.GetFileName(f)} can't be read any more."; }
                catch (Exception ex) when (SyncPc.Network(ex) || ex is OperationCanceledException or ObjectDisposedException) { why = NotThere; }
                if (file == null) return No(why ?? "A file couldn't be sent.");
                sent.Add(file);
            }

            var id = SkreetStore.NewUid();
            var at = DateTime.UtcNow;
            // Without its text: this may be on the list for a while.
            var about = new[] { "chat", "task", "project", "need" }.Select(n => o.Args.GetValueOrDefault(n) as string).FirstOrDefault(v => v != null);
            var mine = new Asked(new RemoteCommand(id, o.Target, o.Command, about, nameof(CommandState.Unknown), "The connection ended before the hub answered. SkreetOs asks it what became of this when it's back.", null, at, null, at + SyncCommand.Day));
            lock (gate)
            {
                if (line != to) return No(NotThere);
                asked[id] = mine;
            }
            _ = Post(to, new { type = "order", profileId, id, target = o.Target, command = o.Command, grant = yes, args = o.Args, expect = o.Expect, anyway = o.Anyway, files = sent, draft }, SyncOrder.Command);
            try { if (await mine.Answer.Task.WaitAsync(AnswerWait) is RemoteOrdered answer) return answer; }
            catch (TimeoutException) { }
            Line now;
            lock (gate)
            {
                if (mine.Answer.Task.IsCompleted && mine.Answer.Task.Result is RemoteOrdered answer) return answer;
                now = line;
                mine.Lost = true;
                foreach (var old in asked.Where(a => a.Value.Lost && a.Value.Shown.EndedUtc != null).OrderByDescending(a => a.Value.Shown.AtUtc).Skip(MostLost).ToList()) { asked.Remove(old.Key); ours[old.Key] = (old.Value.Shown, false); }
                version++;
            }
            // Once more over the connection there is; after that with the next one.
            if (now is { Able: true }) _ = Post(now, new { type = "order.ask", profileId, id }, SyncOrder.Command);
            Say();
            _ = AskOn(id);
            return No(NoAnswer, 504) with { Lost = id };
        }

        // The hub may be unsure more than once. Asked less and less often, for about half an hour; after that the next connection asks.
        async Task AskOn(string id)
        {
            var wait = AskAgain;
            for (int i = 0; i < MostAsks; i++)
            {
                await System.Threading.Tasks.Task.Delay(wait);
                if (wait < TimeSpan.FromMinutes(1)) wait *= 2;
                Line to;
                lock (gate)
                {
                    if (!asked.TryGetValue(id, out var a) || a.Shown.EndedUtc != null) return;   // it's known
                    to = line;
                }
                if (to is { Able: true }) await Post(to, new { type = "order.ask", profileId, id }, SyncOrder.Command);
            }
        }
    }
}
