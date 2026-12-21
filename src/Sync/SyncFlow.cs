using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SkreetOs
{
    // The records of one session, the same on the PC and the hub (docs/SYNC.md 7.3). Both first say where their copies end ("have"). Then each
    // sends what the other lacks, one message at a time: the next one goes out once the last is saved over there ("ack").
    //   computers       {owners[]}                              hub: whose records it passes on; copies of anyone else go
    //   have            {owners[{owner, rev, changeId, seen}], keys}  keys, from the hub: the highest task numbers it knows in this PC's block
    //   changes         {owner, from, to, seen, records[]}      → ack {owner, rev, changeId}
    //   snapshot.begin  {owner, id, rev, changeId}, snapshot.records {owner, id, records[]} …, snapshot.end {owner, id, count, seen} → ack
    //   seen: SyncBatch.Seen, as {rev, changeId}
    //   synced          {owner}                                 the sender's own records are all there
    // It knows nothing of sockets or profiles: whoever calls Take has checked the message's profileId (SyncHub, SyncPc).
    internal sealed class SyncFlow
    {
        static readonly TimeSpan Answer = TimeSpan.FromMinutes(2), SayAgain = TimeSpan.FromMinutes(1);

        readonly string profileId;
        readonly Func<object, SyncOrder, Task> send;
        readonly SyncReplica copies;
        // Each side waits for an answer before it sends more, so there are never many.
        readonly Channel<object> answers = Channel.CreateBounded<object>(MostAnswers);
        internal const int MostAnswers = 1000;
        readonly TaskCompletionSource<Dictionary<Guid, Place>> have = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly object gate = new();
        (Guid Owner, SyncPosition At, TaskCompletionSource Done) waiting;

        // This computer's own records.
        public ISyncSource Own { get; init; }
        // Whose copies are passed on: asked again every round, because PCs come and go. Null on a PC, which passes nothing on.
        public Func<IReadOnlyList<ISyncSource>> Relayed { get; init; }
        // Which copies the other side may write, and the writing itself: throws when it may not.
        public Action<IReadOnlyCollection<Guid>, Action> Writing { get; init; }
        // The other side's list of whose records it passes on. Only a PC takes one.
        public Action<IReadOnlyCollection<Guid>> Listed { get; init; }
        public Func<IReadOnlyDictionary<string, long>> Keys { get; init; }
        public Action<IReadOnlyDictionary<string, long>> KeysSeen { get; init; }
        // True: the other side has everything. False: there's more than a moment's work ahead.
        public Action<bool> UpToDate { get; init; }
        public Func<Task> AfterOwn { get; init; }   // own records were sent
        public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;
        public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(1);

        // send: finishes a message once it has begun, whatever else stops.
        public SyncFlow(string profileId, SyncReplica copies, Func<object, SyncOrder, Task> send) => (this.profileId, this.copies, this.send) = (profileId, copies, send);

        // Where a copy ends, and how new its records are.
        readonly record struct Place(SyncPosition At, SyncPosition Seen);

        static string Id(Guid g) => g.ToString("N");
        static object Wire(SyncPosition p) => p == null ? null : new { rev = p.Rev, changeId = p.ChangeId };

        // ---------------- sending ----------------
        // Ends only by failing or being stopped. Answers go their own way: if taking a message had to wait for a large one going out,
        // both sides could wait for each other.
        public Task Run(CancellationToken stop) => Session(Answers, Send, stop);

        async Task Answers(CancellationToken stop)
        {
            await foreach (var a in answers.Reader.ReadAllAsync(stop)) await send(a, SyncOrder.Live);
        }

        async Task Send(CancellationToken stop)
        {
            var told = await Tell(null);
            int made = copies.Generation;
            await send(new
            {
                type = "have", profileId, keys = Keys?.Invoke(),
                owners = copies.Owners().Select(o => (Owner: o, Seen: copies.Seen(o), At: copies.Position(o))).Where(x => x.At != null).Select(x => new { owner = Id(x.Owner), rev = x.At.Rev, changeId = x.At.ChangeId, seen = Wire(x.Seen) }).ToArray()
            }, SyncOrder.Live);
            var at = await have.Task.WaitAsync(stop);   // a version without records never says, and then gets none
            UpToDate?.Invoke(false);
            bool first = true;
            var said = DateTime.MinValue;
            while (true)
            {
                // What the other side was told is here may be gone, also when another session noticed the damage.
                if (copies.Generation != made) throw new SyncTroubleException("The copy of other computers' records was damaged. It's fetched again.");
                told = await Tell(told);
                bool sent = await Bring(Own, at, stop);
                if (sent && AfterOwn != null) await AfterOwn();
                if (sent || first || Now() - said >= SayAgain || Now() < said)
                {
                    await send(new { type = "synced", profileId, owner = Id(Own.Owner) }, SyncOrder.Records);
                    said = Now();
                    UpToDate?.Invoke(true);
                }
                first = false;
                foreach (var s in Relayed?.Invoke() ?? Array.Empty<ISyncSource>()) if (told.Contains(s.Owner)) await Bring(s, at, stop);
                await Task.Delay(Every, stop);
            }
        }

        // The hub's list, before anything of someone who's new on it.
        async Task<HashSet<Guid>> Tell(HashSet<Guid> told)
        {
            if (Relayed == null) return null;
            var list = Relayed().Select(s => s.Owner).Append(Own.Owner).ToHashSet();
            if (told?.SetEquals(list) == true) return told;
            await send(new { type = "computers", profileId, owners = list.Select(Id).ToArray() }, SyncOrder.Live);
            return list;
        }

        // Everything of one owner that the other side doesn't have yet. True when there was something.
        async Task<bool> Bring(ISyncSource s, Dictionary<Guid, Place> at, CancellationToken stop)
        {
            var owner = Id(s.Owner);
            for (int n = 0; ; n++)
            {
                stop.ThrowIfCancellationRequested();
                var there = at.GetValueOrDefault(s.Owner);
                if (s.After(there.At, there.Seen) is not SyncBatch batch)
                {
                    if (s.Snapshot() is not SyncSnapshot all) return n > 0;
                    if (ReferenceEquals(s, Own)) UpToDate?.Invoke(false);
                    var id = SkreetStore.NewUid();
                    long count = 0;
                    await send(new { type = "snapshot.begin", profileId, owner, id, rev = all.At.Rev, changeId = all.At.ChangeId }, SyncOrder.Snapshot);
                    foreach (var part in all.Parts)
                    {
                        stop.ThrowIfCancellationRequested();
                        count += part.Count;
                        await send(new { type = "snapshot.records", profileId, owner, id, records = part.ToArray<object>() }, SyncOrder.Snapshot);
                    }
                    var last = all.Seen?.Invoke() ?? all.At;
                    await Acknowledged(s.Owner, all.At, new { type = "snapshot.end", profileId, owner, id, count, seen = Wire(last) }, SyncOrder.Snapshot, stop);
                    at[s.Owner] = new(all.At, last);
                    continue;
                }
                if (batch.To == batch.From) return n > 0;
                if (n == 1 && ReferenceEquals(s, Own)) UpToDate?.Invoke(false);
                await Acknowledged(s.Owner, batch.To, new
                {
                    type = "changes", profileId, owner, from = Wire(batch.From), to = Wire(batch.To), seen = Wire(batch.Seen ?? batch.To),
                    records = batch.Records.ToArray<object>()
                }, SyncOrder.Records, stop);
                at[s.Owner] = new(batch.To, batch.Seen ?? batch.To);
            }
        }

        async Task Acknowledged(Guid owner, SyncPosition at, object message, SyncOrder order, CancellationToken stop)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate) waiting = (owner, at, done);
            await send(message, order);
            await done.Task.WaitAsync(Answer, stop);   // TimeoutException: the connection starts again
        }

        // ---------------- receiving ----------------
        // One message, in the order they came. True when it was one of these. Nothing here waits for the network.
        public bool Take(JsonElement m)
        {
            try
            {
                switch (Util.Str(m, "type"))
                {
                    case "computers":
                        if (Listed == null) return false;
                        Listed(Owners(m).ToHashSet());
                        return true;
                    case "have": Have(m); return true;
                    case "ack": Acked(m); return true;
                    case "synced": Write(m, o => copies.Synced(o, Now())); return true;
                    case "changes":
                        Allowed(m);
                        var batch = new SyncBatch(At(m, "from"), At(m, "to"), Records(m), Seen(m));
                        Write(m, o => copies.Apply(o, batch, Now()));
                        Ack(m, batch.To);
                        return true;
                    case "snapshot.begin":
                        var at = SyncWire.Position(m) ?? throw new JsonException();
                        Write(m, o => copies.BeginSnapshot(o, Text(m, "id"), at));
                        snapshots[Owner(m)] = (at, 0);
                        return true;
                    case "snapshot.records":
                        Allowed(m);
                        var records = Records(m);
                        if (!snapshots.TryGetValue(Owner(m), out var open)) throw new JsonException("A snapshot that never began.");
                        Write(m, o => copies.AddToSnapshot(o, Text(m, "id"), records));
                        snapshots[Owner(m)] = (open.At, open.Unknown + Count(m) - records.Count);
                        return true;
                    case "snapshot.end":
                        if (!snapshots.Remove(Owner(m), out var end)) throw new JsonException("A snapshot that never began.");
                        Write(m, o => copies.EndSnapshot(o, Text(m, "id"), Util.Num(m, "count") - end.Unknown, Now(), Seen(m)));
                        Ack(m, end.At);
                        return true;
                    default: return false;
                }
            }
            catch (JsonException) { throw SyncRules.Refusal(SyncCode.Malformed); }
        }

        // Snapshots coming in: where each ends, and how many of its records are of a type this version doesn't know (7.7).
        readonly Dictionary<Guid, (SyncPosition At, long Unknown)> snapshots = new();

        static string Text(JsonElement m, string name) => Util.Str(m, name) is string s && SkreetStore.IsUid(s) ? s : throw new JsonException();
        static Guid Owner(JsonElement m) => Guid.TryParse(Util.Str(m, "owner"), out var id) ? id : Guid.Empty;
        static SyncPosition At(JsonElement m, string name) => Util.Has(m, name, out var p) && SyncWire.Position(p) is SyncPosition at ? at : throw new JsonException();
        static SyncPosition Seen(JsonElement m) => Util.Has(m, "seen", out var p) && p.ValueKind != JsonValueKind.Null ? At(m, "seen") : null;
        static int Count(JsonElement m) => m.GetProperty("records").GetArrayLength();

        static List<ISyncRecord> Records(JsonElement m)
        {
            if (Count(m) > SyncWire.MaxRecords) throw new JsonException("Too many records.");
            return m.GetProperty("records").EnumerateArray().Select(SyncWire.Read).Where(r => r != null).ToList();
        }

        static List<Guid> Owners(JsonElement m) =>
            Util.Has(m, "owners", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() <= 1000
                ? list.EnumerateArray().Select(o => o.ValueKind == JsonValueKind.String && Guid.TryParse(o.GetString(), out var id) ? id : throw new JsonException()).ToList()
                : throw new JsonException();

        // Whose records they are comes before what's in them.
        void Allowed(JsonElement m) => Writing(SyncRules.Owners(m).ToHashSet(), () => { });
        void Write(JsonElement m, Action<Guid> what) => Writing(new[] { Owner(m) }, () => what(Owner(m)));
        void Ack(JsonElement m, SyncPosition at) => Reply(new { type = "ack", profileId, owner = Id(Owner(m)), rev = at.Rev, changeId = at.ChangeId });

        // Goes out by itself, so whoever takes messages never waits for the network.
        public void Reply(object answer)
        {
            // Someone who keeps sending without listening doesn't get to fill the memory.
            if (!answers.Writer.TryWrite(answer)) throw SyncRules.Refusal(SyncCode.Malformed);
        }

        // The task numbers a hub says are taken, by prefix.
        internal static Dictionary<string, long> KeysOf(JsonElement m)
        {
            var seen = new Dictionary<string, long>();
            if (Util.Has(m, "keys", out var keys) && keys.ValueKind == JsonValueKind.Object)
                foreach (var k in keys.EnumerateObject().Take(10000)) if (k.Value.ValueKind == JsonValueKind.Number && k.Value.TryGetInt64(out var n)) seen[k.Name] = n;
            return seen;
        }

        void Have(JsonElement m)
        {
            if (!Util.Has(m, "owners", out var list) || list.ValueKind != JsonValueKind.Array) throw new JsonException();
            KeysSeen?.Invoke(KeysOf(m));
            var at = new Dictionary<Guid, Place>();
            foreach (var o in list.EnumerateArray()) if (o.ValueKind == JsonValueKind.Object) at[Owner(o)] = new(SyncWire.Position(o), Seen(o));   // one that makes no sense: a snapshot
            have.TrySetResult(at);
        }

        void Acked(JsonElement m)
        {
            lock (gate)
                if (waiting.Done != null && waiting.Owner == Owner(m) && waiting.At == SyncWire.Position(m)) waiting.Done.TrySetResult();   // an old or repeated one says nothing
        }

        // ---------------- a whole session ----------------
        public static Task Session(Func<CancellationToken, Task> one, Func<CancellationToken, Task> other, CancellationToken stop) => Session(stop, one, other);

        // Does all of them until one ends or fails; what the first one did is the result.
        public static async Task Session(CancellationToken stop, params Func<CancellationToken, Task>[] parts)
        {
            using var all = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var running = parts.Select(p => p(all.Token)).ToArray();
            var first = await Task.WhenAny(running);
            all.Cancel();
            try { await Task.WhenAll(running); } catch (Exception) { }
            await first;
        }
    }
}
