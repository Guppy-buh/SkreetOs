using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SkreetOs;
using Hub = SyncPairingTests.Hub;
using Pc = SyncPairingTests.Pc;

// Each PC's usage, from its scan to the hub's /api/v2/usage (SyncUsage in src/SyncRecords.cs, SyncPc.ShareUsage, SkreetStore.SaveUsage, SyncOwner,
// SyncView; docs/SYNC.md 4.1). Real TLS and WebSockets on this computer. Made-up numbers only. Also compiled into the Linux checks.
static class SyncUsageTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync usage: " + message);
    }
    static Task Until(Func<bool> done, string what) => SyncPairingTests.Until(done, what);
    static Guid G(string id) => SyncId.FromDatabase(id);
    static string Json(object o) => JsonSerializer.Serialize(o, JsonSerializerOptions.Web);

    public static async Task Run(string temp)
    {
        SyncPairingTests.UseFolder(Directory.CreateDirectory(Path.Combine(temp, "sync usage")).FullName);
        TheRecord();
        NotPaired();
        await EachPc();
        await Phone();
    }

    static readonly DateTime At = new(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc);

    static RemoteUsage Some(long tokens, DateTime? at = null, string model = "claude-opus") => new(true, null, at ?? At,
        new[] { new RemotePlanUsage("claude", "5 hours", 12.3, At.AddHours(6)) },
        new[] { new RemoteTokenUsage("claude", "Today", tokens), new RemoteTokenUsage("claude", "All time", tokens * 10) },
        new[] { new RemoteDayUsage(new DateOnly(2026, 3, 15), tokens) },
        new[] { new RemoteModelUsage(model, tokens) });

    // What the hub serves for a PC: the same as that PC's own GET /api/usage.
    static string Served(SyncView view, Pc pc) => view.Usage(pc.Device) is RemoteUsage u ? Json(u) : null;

    // ---------------- the record by itself ----------------
    static void TheRecord()
    {
        var some = Some(5);
        Check(Json(SyncUsage.From(some).ToRemote()) == Json(some), "the hub gives back what the PC measured: " + Json(SyncUsage.From(some).ToRemote()));
        var none = RemoteUsage.None("No usage reported yet");
        Check(Json(SyncUsage.From(none).ToRemote()) == Json(none), "and that it measured nothing, with why");

        // On the wire, as one record of its own type, with the computer's id as its uid.
        var owner = Guid.NewGuid();
        var sent = new SyncRecord<SyncUsage>(owner, owner, 3, Guid.NewGuid(), false, SyncUsage.From(some));
        var wire = JsonSerializer.Serialize(sent, JsonSerializerOptions.Web);
        var back = SyncWire.Read(JsonDocument.Parse(wire).RootElement);
        Check(back is SyncRecord<SyncUsage> { Type: "usage" } r && r.Uid == owner && Json(r.Data.ToRemote()) == Json(some), "through the wire: " + wire);
        Check(SyncWire.Make("usage", owner, owner, 3, sent.ChangeId, false, SyncWire.Data(sent)) is SyncRecord<SyncUsage> kept && Json(kept.Data) == Json(sent.Data), "and as a copy keeps it");

        // Fields it doesn't know are dropped, and lists it lacks are empty: a newer or a smaller PC.
        var odd = SyncWire.Read(JsonDocument.Parse($$$"""{"type":"usage","uid":"{{{owner}}}","owner":"{{{owner}}}","rev":1,"changeId":"{{{Guid.NewGuid()}}}","deleted":false,"data":{"available":true,"email":"me@example.com"}}""").RootElement);
        Check(odd is SyncRecord<SyncUsage> o && o.Data.Plan.Length == 0 && o.Data.Tokens.Length == 0 && o.Data.Daily.Length == 0 && o.Data.Models.Length == 0 && !SyncWire.Data(o).Contains("example.com"),
            "only the allowlist stays: " + (odd == null ? "null" : SyncWire.Data(odd)));

        // Keys in its text are masked, numbers stay sane, lists are capped.
        string key = "sk-ant-api03-" + new string('F', 40) + "Fake";
        var bad = SyncUsage.From(new RemoteUsage(false, "Broken: " + key, null, new[] { new RemotePlanUsage("claude", key, double.NaN, null) },
            Enumerable.Range(0, 500).Select(i => new RemoteTokenUsage("claude", "Today", -i)).ToArray(), Array.Empty<RemoteDayUsage>(), new[] { new RemoteModelUsage(key, -1) }));
        var data = SyncWire.Data(new SyncRecord<SyncUsage>(owner, owner, 1, Guid.NewGuid(), false, bad));
        Check(!data.Contains(key[16..]) && bad.Plan[0].UsedPercent == 0 && bad.Tokens.Length == SyncUsage.Most && bad.Tokens.All(t => t.Tokens == 0) && bad.Models[0].Tokens == 0, "masked and capped: " + data);

        // Sent again only when something changed, or the time is a quarter of an hour newer.
        var saved = Json(SyncUsage.From(some));
        Check(SyncUsage.From(Some(5, At.AddMinutes(1))).SameAs(saved), "a minute later, the same numbers");
        Check(!SyncUsage.From(Some(5, At + SyncUsage.Refresh)).SameAs(saved), "a quarter of an hour later");
        Check(!SyncUsage.From(Some(6)).SameAs(saved) && !SyncUsage.From(Some(5, model: "gpt")).SameAs(saved) && !SyncUsage.From(some).SameAs(null) && !SyncUsage.From(some).SameAs("{"), "other numbers, or nothing sent");
    }

    // A PC that isn't paired keeps nothing and lists no change.
    static void NotPaired()
    {
        using var pc = new Pc(Profile.Personal);
        Check(!pc.Sync.SharesUsage, "nothing to share it with");
        pc.Sync.ShareUsage(Some(5));
        Check(pc.Store.Usage() == null && pc.Store.Position() == null, "not kept, no line");
    }

    // ---------------- from the PCs to the hub ----------------
    static async Task EachPc()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var one = new Pc(Profile.Personal);
        using var older = new Pc(Profile.Personal);   // never sends any, as a SkreetOs from before this
        await one.Join(hub);
        await older.Join(hub);
        var view = new SyncView(hub.Sync, hub.Store);

        var all = view.AllUsage();
        Check(all.Count == 2 && all.All(u => !u.Usage.Available && u.Usage.Reason == SyncView.NoUsage) && all.Select(u => u.Computer).OrderBy(d => d).SequenceEqual(new[] { one.Device, older.Device }.OrderBy(d => d)),
            "each PC, none sent yet: " + Json(all));
        Check(view.Usage(hub.Device) == null && view.Usage("nope") == null && view.Usage(null) == null, "only the hub's PCs");

        Check(one.Sync.SharesUsage, "paired: shares it");
        one.Sync.ShareUsage(Some(5));
        await Until(() => Served(view, one) == Json(Some(5)), "the hub has the first: " + Served(view, one));
        Check(Served(view, older) == Json(RemoteUsage.None(SyncView.NoUsage)), "the older PC still says it sent none");
        Check(hub.Sync.Copies.Records(G(one.Device)).Count(r => r.Type == "usage") == 1 && hub.Sync.Copies.Records(G(older.Device)).All(r => r.Type != "usage"), "one record, in that PC's copy");

        // The same numbers a minute later add no change; new ones do.
        await Until(() => one.Sync.Status.UpToDate, "sent");
        var at = one.Store.Position();
        one.Sync.ShareUsage(Some(5, At.AddMinutes(1)));
        Check(one.Store.Position() == at, "nothing new to send");
        one.Sync.ShareUsage(Some(7));
        Check(one.Store.Position() != at, "a change");
        await Until(() => Served(view, one) == Json(Some(7)), "the hub has the newer: " + Served(view, one));

        // The profile's other PC gets it in its copy too, as any record.
        using (var copy = SyncReplica.Open(SyncReplica.FileFor(older.Store), Profile.Personal, hub.Sync.ProfileId))
            await Until(() => copy.Records(G(one.Device)).Select(r => r.Body).OfType<SyncUsage>().SingleOrDefault()?.Tokens[0].Tokens == 7, "on the other PC");

        // Kept while the PC is away, and when the hub starts again.
        await one.Sync.Stop();
        await Until(() => view.AllUsage().Single(u => u.Computer == one.Device) is { Online: false } u && Json(u.Usage) == Json(Some(7)), "kept while it's away");
        await hub.Restart(hub.Sync.Port);
        view = new SyncView(hub.Sync, hub.Store);
        Check(Served(view, one) == Json(Some(7)), "and after the hub's restart");

        // Measured while away: the next connection brings it.
        one.Sync.ShareUsage(Some(9));
        one.Sync.Start();
        await Until(() => Served(view, one) == Json(Some(9)), "after being away: " + Served(view, one));

        // A PC that's removed takes its usage with it.
        Check(hub.Sync.Remove(one.Device), "removed");
        Check(view.AllUsage().Select(u => u.Computer).SequenceEqual(new[] { older.Device }) && view.Usage(one.Device) == null, "gone from the hub");
    }

    // ---------------- the hub's phone port ----------------
    static async Task Phone()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        pc.Sync.ShareUsage(Some(5));
        var view = new SyncView(hub.Sync, hub.Store);
        await Until(() => Served(view, pc) == Json(Some(5)), "copied");

        var auth = new RemoteAuth();
        var server = new RemoteServer(new NoHost(), auth, Path.Combine(Path.GetDirectoryName(hub.Store.FilePath), "uploads"), "personal") { Others = view };
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false }) { BaseAddress = new Uri("http://127.0.0.1:" + server.Port) };
            async Task<(int Status, string Body)> Ask(string path)
            {
                using var a = await http.GetAsync("/api/v2/" + path);
                return ((int)a.StatusCode, await a.Content.ReadAsStringAsync());
            }
            Check((await Ask("usage")).Status == 401 && (await Ask($"computers/{pc.Device}/usage")).Status == 401, "only for a paired phone");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Pair(auth.NewCode(), "Phone"));

            var (status, body) = await Ask("usage");
            using var list = JsonDocument.Parse(body);
            var first = list.RootElement[0];
            Check(status == 200 && list.RootElement.GetArrayLength() == 1 && string.Join(",", first.EnumerateObject().Select(p => p.Name)) == "computer,name,online,lastSeenUtc,usage", "the list: " + body);
            Check(first.GetProperty("computer").GetString() == pc.Device && first.GetProperty("online").GetBoolean() && first.GetProperty("usage").GetRawText() == Json(Some(5)), "the PC's own numbers: " + body);
            Check(first.GetProperty("usage").GetProperty("tokens")[0].GetRawText() == """{"tool":"claude","period":"Today","tokens":5}""", "in the form of GET /api/usage: " + body);

            (status, body) = await Ask($"computers/{pc.Device}/usage");
            Check(status == 200 && body == Json(Some(5)), "one PC's: " + body);
            Check((await Ask("computers/nope/usage")).Status == 404 && (await Ask($"computers/{hub.Device}/usage")).Status == 404, "not a PC of this hub");
        }
        finally { await server.StopAsync(); }
    }

    // The hub's own side of the page, which this doesn't use.
    sealed class NoHost : IRemoteHost
    {
        static readonly RemoteResult No = new(false, "Not here.");
        public Task<RemoteState> State() => Task.FromResult(new RemoteState(Array.Empty<RemoteTask>(), Array.Empty<RemoteAgent>(), Array.Empty<RemoteNeed>(), Array.Empty<RemoteApproval>(),
            new RemoteOrchestrator(false, false, Array.Empty<RemoteMessage>()), new RemoteOptions(Array.Empty<string>(), null, Array.Empty<RemoteProvider>(), null)));
        public Task<RemoteTaskDetail> TaskDetail(long taskId) => Task.FromResult<RemoteTaskDetail>(null);
        public Task<RemoteChanges> TaskChanges(long taskId) => Task.FromResult<RemoteChanges>(null);
        public Task<RemoteDiff> TaskDiff(long taskId, string fileId) => Task.FromResult<RemoteDiff>(null);
        public Task<IReadOnlyList<RemoteMessage>> AgentMessages(string agentId) => Task.FromResult<IReadOnlyList<RemoteMessage>>(null);
        public Task<RemoteResult> CreateTask(RemoteNewTask task) => Task.FromResult(No);
        public Task<RemoteResult> CreateProject(string name) => Task.FromResult(No);
        public Task<RemoteResult> MoveTask(long taskId, string to) => Task.FromResult(No);
        public Task<RemoteResult> LaunchTask(long taskId, string provider, string prompt, bool startWaiting = false) => Task.FromResult(No);
        public Task<RemoteResult> SendToAgent(string agentId, string text, IReadOnlyList<string> files) => Task.FromResult(No);
        public Task<RemoteResult> StopAgent(string agentId) => Task.FromResult(No);
        public Task<RemoteResult> SendToOrchestrator(string text) => Task.FromResult(No);
        public Task<RemoteResult> ResolveNeed(long id) => Task.FromResult(No);
        public Task<RemoteResult> AnswerApproval(string id, ApprovalChoice choice) => Task.FromResult(No);
    }
}
