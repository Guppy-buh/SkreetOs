using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using SkreetOs;

// Pairing a PC with a hub, and refusing the wrong profile (src/Sync, Store.Pairing.cs; docs/SYNC.md 8, 9 and 12: P2 to P8, P10, P12, P13,
// W4). Real TLS and WebSockets, on this computer only, with made-up data in the scratch folder and tokens in memory. Also compiled into
// the Linux checks (linux/tests), where the hub really runs.
static class SyncPairingTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Sync pairing: " + message);
    }

    static async Task<SyncRefusedException> Refused(Func<Task> action, string code, string what)
    {
        try { await action(); }
        catch (SyncRefusedException ex) { Check(ex.Code == code, $"{what}: {ex.Code} instead of {code}: {ex.Message}"); return ex; }
        throw new InvalidOperationException("Sync pairing: not refused: " + what);
    }

    internal static async Task Until(Func<bool> done, string what)
    {
        for (var until = DateTime.UtcNow.AddSeconds(20); !done(); await Task.Delay(10))
            if (DateTime.UtcNow > until) throw new TimeoutException("Sync pairing: timed out: " + what);
    }

    static string root;
    internal static void UseFolder(string temp) => root = Directory.CreateDirectory(Path.Combine(temp, "sync pairing")).FullName;
    static int made;

    // host: makes a phone web app host, to try a PC's token on the phone's port (null = skip that part).
    public static async Task Run(string temp, Func<IRemoteHost> host = null)
    {
        UseFolder(temp);
        Links();
        Keys();
        await Pairs();
        await WrongProfileAtPairing();
        await UnclearKinds();
        await WrongProfileLater();
        await LyingHub();
        await BadLinks();
        await OnePcOneHub();
        await NeverConfirmed();
        await HubRefuses();
        await Versions();
        await Messages();
        await WrittenDownTwice();
        await WrongKey();
        await ComesAndGoes();
        await Hurried();
        await HandedSocket();
        if (host != null) await OtherPort(host);
    }

    // ---------------- the two sides ----------------
    internal sealed class MemoryVault : ITokenVault
    {
        public string Token;
        public string Read() => Token;
        public void Save(string token) => Token = token;
        public void Delete() => Token = null;
    }

    // A database of that profile with a project, a task and a chat in it.
    internal static SkreetStore NewStore(Profile p, out string dir)
    {
        dir = Directory.CreateDirectory(Path.Combine(root, ++made + " " + p)).FullName;
        Profiles.UseForTests(p);
        try
        {
            var store = new SkreetStore(Path.Combine(dir, "skreetos.db"));
            store.CreateTask(store.ProjectFor(Path.Combine(dir, "marker" + p)), "Marker " + p);
            store.SaveChat(new ChatRow(SkreetStore.NewUid(), "claude") { Title = "Marker chat " + p });
            return store;
        }
        finally { Profiles.UseForTests(Profile.Personal); }
    }

    internal static SkreetStore PersonalStore() => NewStore(Profile.Personal, out _);   // for SyncCardLive

    internal sealed class Pc : IDisposable
    {
        public SkreetStore Store;
        public readonly MemoryVault Vault = new();
        public readonly string Device = SkreetStore.NewUid();
        public Profile? Kind;
        public SyncBinding Copy;
        public int Retries;
        public readonly List<int> Waits = new();   // seconds, before each new try
        public SyncPc Sync;
        public ILocalChats Local;   // counts from the next Restart
        public ICommandHost Host;   // that too
        public TimeSpan AnswerWait = TimeSpan.FromSeconds(10);
        public Func<int, CancellationToken, Task> Hold;   // instead of the short pause before each new try, when set
        public string Folder => Path.GetDirectoryName(Store.FilePath);
        public string Uploads => Path.Combine(Folder, "phone");

        public Pc(Profile kind, Profile? database = null)
        {
            Kind = kind;
            Store = NewStore(database ?? kind, out _);
            Restart();
        }

        // As after closing and starting SkreetOs again: only what was saved is left. The copy goes through JSON, as config.json does.
        public void Restart(string protocol = SyncRules.Protocol) => Sync = new SyncPc(Store, () => Kind, () => Device, Vault,
            () => JsonSerializer.Deserialize<SyncBinding>(JsonSerializer.Serialize(Copy)), b => Copy = b)
            { Protocol = protocol, Every = TimeSpan.FromMilliseconds(20), EveryLive = TimeSpan.FromMilliseconds(20), Local = Local, Host = Host, CommandFiles = Uploads, Others = new SyncOthers { AnswerWait = AnswerWait }, Pause = async (wait, stop) => { Retries++; lock (Waits) Waits.Add(wait); await (Hold?.Invoke(wait, stop) ?? Task.Delay(20, stop)); } };

        public string State => Dump(Store) + Vault.Token + JsonSerializer.Serialize(Copy);

        public async Task Join(Hub hub)
        {
            await Sync.Pair(hub.Link());
            await Sync.Confirm();
            // Until the first copy is done, so whatever changes later isn't part of it.
            await Until(() => Sync.Status is { State: SyncState.Connected } s && (s.UpToDate || s.Message != null), "the first connection: " + Sync.Status);
        }

        // Connects again and waits for the refusal.
        public async Task<string> Stops(string code, string what)
        {
            await Sync.Stop();
            Retries = 0;
            var before = Sync.Status;
            Sync.Start();
            await Until(() => Sync.Status.State == SyncState.Stopped && !ReferenceEquals(Sync.Status, before), what + ": " + Sync.Status);
            Check(Sync.Status.Code == code, $"{what}: {Sync.Status}");
            await Task.Delay(80);
            Check(Retries == 0 && Sync.Status.State == SyncState.Stopped, what + ": a refusal isn't retried");
            return Sync.Status.Message;
        }

        public void Dispose() { Sync.Stop().GetAwaiter().GetResult(); Store.Dispose(); }
    }

    internal sealed class Hub : IAsyncDisposable
    {
        public readonly SkreetStore Store;
        public readonly string KeyFile, Device = SkreetStore.NewUid();
        public readonly Profile Kind;
        public DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public SyncHub Sync;
        public ICommandHost Host;   // for what the phone asks of the hub itself; counts from the next Restart
        public ILocalChats Local;   // the hub's own open chats; that too
        public string Files => Path.Combine(Path.GetDirectoryName(Store.FilePath), "sync", "files");

        Hub(Profile kind, string keyFile)
        {
            Kind = kind;
            Store = NewStore(kind, out var dir);
            KeyFile = keyFile ?? Path.Combine(dir, "sync", "hub-key.p12");
        }

        public static async Task<Hub> Start(Profile kind, string keyFile = null)
        {
            var hub = new Hub(kind, keyFile);
            await hub.Restart();
            return hub;
        }

        // profileId: set up again as another hub, which has no copies.
        public async Task Restart(int port = 0, string protocol = SyncRules.Protocol, string profileId = null)
        {
            if (Sync != null) { await Sync.StopAsync(); Sync.Dispose(); }
            if (profileId != null)
            {
                SyncReplica.Delete(SyncReplica.FileFor(Store), Kind, Sync.ProfileId);
                Store.Db.Exec("UPDATE sync_hub SET profile_id=?", profileId);
            }
            Sync = new SyncHub(Store, Kind, Device, KeyFile, "test", () => Now) { Protocol = protocol, Every = TimeSpan.FromMilliseconds(20) };
            Sync.Commands.Wait = TimeSpan.FromMilliseconds(100);
            Sync.Peers.Local = Local;
            if (Host != null) Sync.Commands.Serve(Host, Path.Combine(Path.GetDirectoryName(Store.FilePath), "phone"));
            await Sync.StartAsync(new[] { IPAddress.Loopback }, port, "local");
        }

        public string Link() => Sync.NewLink("127.0.0.1");
        public string State => Dump(Store) + Convert.ToHexString(File.ReadAllBytes(KeyFile));
        public async ValueTask DisposeAsync() { await Sync.StopAsync(); Sync.Dispose(); Store.Dispose(); }
    }

    // Everything in a database except its log, so any change shows.
    static string Dump(SkreetStore s) => string.Join("\n", s.Db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT IN ('events', 'sqlite_sequence') ORDER BY name")
        .Select(t => t["name"] + ": " + JsonSerializer.Serialize(s.Db.Query("SELECT * FROM " + t["name"] + " ORDER BY 1"))))
        + JsonSerializer.Serialize(s.Db.Query("SELECT name, sql FROM sqlite_master ORDER BY name"));

    // Its own tasks and chats, without what sync adds to a row: its id, and where its repository comes from.
    static string Tasks(SkreetStore s) => JsonSerializer.Serialize(new[] { "projects", "tasks", "chats", "agents" }.Select(t => s.Db.Query("SELECT * FROM " + t)
        .Select(r => r.Where(c => t == "chats" || c.Key is not ("uid" or "repo")).ToDictionary(c => c.Key, c => c.Value))));
    static string Log(SkreetStore s) => string.Join("\n", s.Db.Query("SELECT kind, data FROM events").Select(r => r["kind"] + " " + r["data"]));

    // Requests as any program could make them, with the hub's certificate accepted unseen.
    static async Task<(int Status, string Code, string Body)> Post(Hub hub, string path, object body, string token = null, string host = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{hub.Sync.Port}/sync/{path}")
        { Content = body is string raw ? new StringContent(raw, Encoding.UTF8, "application/json") : JsonContent.Create(body) };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (host != null) request.Headers.Host = host;
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.StartsWith('{') ? Util.Str(JsonDocument.Parse(text).RootElement, "code") : null, text);
    }

    internal static async Task<SyncSocket> Open(Hub hub, string token)
    {
        var web = new ClientWebSocket();
        web.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        web.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await web.ConnectAsync(new Uri($"wss://127.0.0.1:{hub.Sync.Port}/sync/session"), default);
        return new SyncSocket(web);
    }

    // Without the hub's first words about records (SyncFlow), which come by themselves.
    static async Task<JsonElement?> Next(SyncSocket ws)
    {
        while (true)
            if (await ws.Receive(TimeSpan.FromSeconds(10), default) is not JsonElement m) return null;
            else if (Util.Str(m, "type") is not ("computers" or "have")) return m;
    }

    internal static object Hello(Hub hub, string device, object kind = null, string profileId = null, string type = "hello") =>
        new { type, protocol = "1.0", kind = kind ?? Profiles.Name(hub.Kind), profileId = profileId ?? hub.Sync.ProfileId, deviceId = device };

    // What the hub says to a first message; the session has ended after a refusal.
    static async Task<JsonElement> Greet(Hub hub, string token, object hello)
    {
        using var ws = await Open(hub, token);
        await ws.Send(hello, default);
        var answer = (await Next(ws)).Value;
        if (Util.Str(answer, "type") == "refused") Check(await Next(ws) == null, "a refusal ends the session");
        return answer;
    }

    static string Code(string link) => link[(link.IndexOf("code=", StringComparison.Ordinal) + 5)..];

    // ---------------- pieces ----------------
    static void Links()
    {
        string id = SkreetStore.NewUid(), key = new string('A', 64);
        var good = SyncLink.Make("hub.tail1.ts.net", 8387, Profile.Work, id, key, "ABCD-2345");
        var link = SyncLink.Parse("  " + good + "\r\n");
        Check(link is { Address: "hub.tail1.ts.net:8387", Kind: Profile.Work, Code: "ABCD-2345" } && link.ProfileId == id && link.HubKey == key, "a link goes both ways");
        Check(!link.ToString().Contains("ABCD"), "a link's text form leaves the code out");
        foreach (var bad in new[]
        {
            null, "", "hello", good[..^1], good.Replace("Work", "work"), good.Replace("Work", ""), good.Replace("kind=Work&", ""), good + "&kind=Personal", good.Replace(key, key.ToLowerInvariant()),
            good.Replace(id, "x"), good.Replace("skreetos-pair", "https"), good.Replace("hub.", "me@hub."), good.Replace("/#", "/x#"), good.Replace("/#", "/?a=b#"), good.Replace("#", "")
        }) Check(SyncLink.Parse(bad) == null, "not a link: " + bad);
    }

    static void Keys()
    {
        var file = Path.Combine(root, "keys", "hub-key.p12");
        string first;
        using (var key = HubKey.Create(file)) first = key.Fingerprint;
        using (var again = HubKey.Load(file)) Check(again.Fingerprint == first && SyncLink.IsKey(first), "the hub's key survives a restart");
        try { HubKey.Create(file).Dispose(); Check(false, "a key was replaced"); } catch (IOException) { }
        using (var still = HubKey.Load(file)) Check(still.Fingerprint == first, "a key is never replaced");
        Check(Directory.GetFiles(Path.GetDirectoryName(file)).Length == 1, "nothing is left beside the key");
        if (!OperatingSystem.IsWindows())
        {
            Check(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "only the hub's own user can read its key");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            try { HubKey.Load(file).Dispose(); Check(false, "a key others can read was used"); } catch (IOException) { }
        }
        File.WriteAllText(file + "2", "not a key");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file + "2", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try { HubKey.Load(file + "2").Dispose(); Check(false, "a damaged key was used"); } catch (IOException) { }
    }

    // ---------------- a pairing that works ----------------
    static async Task Pairs()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        string pcTasks = Tasks(pc.Store), hubTasks = Tasks(hub.Store);
        pc.Sync.Start();
        await Task.Delay(50);
        Check(pc.Sync.Status.State == SyncState.Off && pc.Retries == 0 && !pc.Store.Tracking, "without a pairing nothing runs");

        var link = hub.Link();
        var offer = await pc.Sync.Pair(link);
        Check(offer is { Kind: Profile.Personal, Projects: 1, Tasks: 1, Chats: 1 } && pc.Sync.Status.State == SyncState.Unconfirmed, "it asks first: " + offer);
        Check(pc.Store.Binding() is { Bound: false, Binding.Confirmed: false } && hub.Store.Computers().Single() is { Confirmed: false }, "both sides call it unconfirmed");
        try { (await Open(hub, pc.Vault.Token)).Dispose(); Check(false, "an unconfirmed PC got a session"); } catch (WebSocketException) { }

        await pc.Sync.Confirm();
        await Until(() => pc.Sync.Status.State == SyncState.Connected, "connected: " + pc.Sync.Status);
        var row = pc.Store.Binding();
        Check(row.Bound && row.Binding == pc.Copy && row.Binding is { Kind: "Personal", Confirmed: true } b && b.ProfileId == hub.Sync.ProfileId && b.HubKey == hub.Sync.Fingerprint && b.HubDeviceId == hub.Device, "the PC knows its hub: " + row);
        var known = hub.Store.Computers().Single();
        Check(known.Confirmed && known.DeviceId == pc.Device && known.LastSeenUtc == hub.Now && hub.Sync.IsConnected(pc.Device), "the hub knows its PC: " + known);
        Check(row.Block == new SyncKeyBlock(1, 4999) && known.Block == row.Block && hub.Store.Hub().Block == new SyncKeyBlock(5001, 9999), "blocks of task numbers");

        // No secret in any database, log or copy: only the hash of the token.
        foreach (var text in new[] { pc.Store, hub.Store }.Select(s => Dump(s) + Log(s)).Append(JsonSerializer.Serialize(pc.Copy)))
            Check(!text.Contains(pc.Vault.Token) && !text.Contains(Code(link)), "a token or code was written down");

        await pc.Sync.Stop();
        pc.Restart();
        pc.Sync.Start();
        await Until(() => pc.Sync.Status.State == SyncState.Connected, "connected again after a restart: " + pc.Sync.Status);
        await hub.Restart(hub.Sync.Port);
        await Until(() => pc.Retries > 0 && pc.Sync.Status.State == SyncState.Connected, "connected again after the hub's restart: " + pc.Sync.Status);

        using var second = new Pc(Profile.Personal);
        await second.Join(hub);
        Check(second.Store.Binding().Block == new SyncKeyBlock(10001, 14999) && hub.Store.Hub().Block.Start == 5001, "the next PC gets the next block");
        await Until(() => hub.Sync.IsConnected(pc.Device) && hub.Sync.IsConnected(second.Device), "two PCs at once");
        Check(Tasks(pc.Store) == pcTasks && Tasks(hub.Store) == hubTasks, "pairing changes no task or chat, and adds none");
        Console.WriteLine("  Paired and connected again: a Personal PC with a Personal hub.");
    }

    // ---------------- the wrong profile ----------------
    static async Task WrongProfileAtPairing()
    {
        // P4: refused on the PC before any connection is opened.
        foreach (var kind in new[] { Profile.Personal, Profile.Work })
        {
            using var trap = new TcpListener(IPAddress.Loopback, 0);
            trap.Start();
            using var pc = new Pc(kind);
            var before = pc.State;
            var other = Profiles.Other(kind);
            var link = SyncLink.Make("127.0.0.1", ((IPEndPoint)trap.LocalEndpoint).Port, other, SkreetStore.NewUid(), new string('A', 64), "ABCD-2345");
            var no = await Refused(() => pc.Sync.Pair(link), SyncCode.ProfileMismatch, "a link of the other profile");
            Check(no.Message == $"This PC is set to {kind}, and this is the {other} hub. Nothing was synced.", no.Message);
            await Task.Delay(50);
            Check(!trap.Pending() && pc.State == before, "nothing was sent or saved");
            Console.WriteLine("  Refused at pairing: " + no.Message);
        }

        // The hub checks for itself: here the link was changed to look like the PC's own profile.
        await using var hub = await Hub.Start(Profile.Work);
        using var fooled = new Pc(Profile.Personal);
        string hubBefore = hub.State, pcBefore = fooled.State, real = hub.Link();
        var no2 = await Refused(() => fooled.Sync.Pair(real.Replace("kind=Work", "kind=Personal")), SyncCode.ProfileMismatch, "the hub refuses the other profile");
        Check(no2.Message == "This PC is set to Personal, and this is the Work hub. Nothing was synced.", no2.Message);
        Check(hub.State == hubBefore && fooled.State == pcBefore, "a refusal changes nothing on either side");

        // The right and a wrong code get the same answer, which holds only the code and the sentence.
        var claims = new { protocol = "1.0", kind = "Personal", profileId = hub.Sync.ProfileId, deviceId = fooled.Device, name = "x", code = Code(real) };
        var right = await Post(hub, "pair", claims);
        var wrong = await Post(hub, "pair", claims with { code = "AAAA-AAAA" });
        Check(right == wrong && right.Status == 403 && JsonDocument.Parse(right.Body).RootElement.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] { "code", "message" }), "the answer doesn't say whether the code was right: " + right.Body);
        Check(!right.Body.Contains(hub.Device) && !right.Body.Contains("Marker"), "nor anything about the hub");
        Check(Log(hub.Store).Contains("sync.refused PROFILE_MISMATCH " + fooled.Device) && !Log(hub.Store).Contains(Code(real)), "the hub logs the refusal, never the code");
        using var work = new Pc(Profile.Work);
        await work.Sync.Pair(real);
        Check(hub.Store.Computers().Count == 1, "a mismatch doesn't use the link up");
    }

    // P3: missing, empty, unknown, or in other letters. Never taken for Personal.
    static async Task UnclearKinds()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await pc.Sync.Stop();
        await Until(() => !hub.Sync.IsConnected(pc.Device), "the session to end");
        var before = hub.State;
        string code = Code(hub.Link()), id = SkreetStore.NewUid();
        foreach (var (kind, expected) in new (object, string)[]
        {
            (null, SyncCode.ProfileUnset), ("", SyncCode.ProfileUnset), (" ", SyncCode.ProfileUnset), (1, SyncCode.ProfileUnset),
            ("personal", SyncCode.ProfileMismatch), ("PERSONAL", SyncCode.ProfileMismatch), ("Personal ", SyncCode.ProfileMismatch), ("Home", SyncCode.ProfileMismatch), ("Work", SyncCode.ProfileMismatch)
        })
        {
            var paired = await Post(hub, "pair", new Dictionary<string, object> { ["protocol"] = "1.0", ["kind"] = kind, ["profileId"] = hub.Sync.ProfileId, ["deviceId"] = id, ["code"] = code });
            Check(paired.Status == 403 && paired.Code == expected, $"pairing as '{kind}': {paired}");
            var met = await Greet(hub, pc.Vault.Token, new Dictionary<string, object> { ["type"] = "hello", ["protocol"] = "1.0", ["kind"] = kind, ["profileId"] = hub.Sync.ProfileId, ["deviceId"] = pc.Device });
            Check(Util.Str(met, "code") == expected, $"connecting as '{kind}': {met}");
        }
        Check(hub.State == before, "none of them changed the hub");
        using var unset = new Pc(Profile.Personal) { Kind = null };
        var no = await Refused(() => unset.Sync.Pair(hub.Link()), SyncCode.ProfileUnset, "a PC without a profile");
        Check(no.Message == "This PC has no profile yet. Choose Personal or Work first.", no.Message);
    }

    // A paired PC that connects again and meets the wrong profile, in every way that can happen.
    static async Task WrongProfileLater()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await pc.Sync.Stop();
        int port = hub.Sync.Port;
        await hub.Sync.StopAsync();

        // The Work hub answers at that address: its key is another one, so it never hears a word.
        await using (var other = await Hub.Start(Profile.Work))
        {
            await other.Restart(port);
            string mine = pc.State, theirs = other.State;
            var said = await pc.Stops(SyncCode.WrongHub, "another hub at the address");
            Check(said == "This isn't the hub this PC is paired with. Nothing was sent to it.", said);
            Check(pc.State == mine && other.State == theirs && Log(other.Store) == "", "neither side changed or heard anything");
            Console.WriteLine("  Refused on reconnecting: " + said);
        }

        // Even with this hub's key and this PC's token, a Work hub refuses it by its profile.
        await using (var twin = await Hub.Start(Profile.Work, hub.KeyFile))
        {
            twin.Store.AddComputer(pc.Device, "PC", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pc.Vault.Token))), 0, twin.Now);
            twin.Store.ConfirmComputer(pc.Device);
            await twin.Restart(port);
            string mine = pc.State, theirs = twin.State;
            var said = await pc.Stops(SyncCode.ProfileMismatch, "a Work hub");
            Check(said == "This PC is set to Personal, and this is the Work hub. Nothing was synced.", said);
            Check(pc.State == mine && twin.State == theirs && !twin.Sync.IsConnected(pc.Device), "a refusal on reconnecting changes nothing on either side");
            Console.WriteLine("  Refused on reconnecting: " + said);
        }

        // Another Personal hub, set up again with the same key.
        var was = hub.Sync.ProfileId;
        await hub.Restart(port, profileId: SkreetStore.NewUid());
        string before = pc.State, hubBefore = hub.State;
        var replaced = await pc.Stops(SyncCode.ProfileReplaced, "a different Personal hub");
        Check(replaced.StartsWith("This is a different Personal hub") && pc.State == before && hub.State == hubBefore, replaced);

        await hub.Restart(port, profileId: was);
        hubBefore = hub.State;
        // The PC itself was set to Work, or got Work's database: it doesn't connect at all.
        pc.Kind = Profile.Work;
        Check((await pc.Stops(SyncCode.Database, "this PC became Work")).Contains("doesn't belong to Work"), "says why");
        pc.Kind = Profile.Personal;
        using (var swapped = new Pc(Profile.Personal, database: Profile.Work))
            await Refused(() => swapped.Sync.Pair(hub.Link()), SyncCode.Database, "a database of the other profile");
        Check(pc.State == before && hub.State == hubBefore, "still nothing changed");
        pc.Sync.Start();
        await Until(() => pc.Sync.Status.State == SyncState.Connected, "with everything right again it connects: " + pc.Sync.Status);
    }

    // A hub that has the right key but says or sends the wrong thing: the PC checks it just as strictly.
    static async Task LyingHub()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await pc.Sync.Stop();
        var b = pc.Copy;
        bool NoCopies(Pc p) { using var copies = SyncReplica.Open(SyncReplica.FileFor(p.Store), Profile.Personal, b.ProfileId); return copies.Owners().All(o => o == Guid.Parse(b.HubDeviceId)); }
        var before = pc.State;
        object Welcome(string protocol = "1.0", string kind = "Personal", string profileId = null, string device = null) =>
            new { type = "welcome", protocol, kind, profileId = profileId ?? b.ProfileId, hubDeviceId = device ?? b.HubDeviceId };
        var ready = new { type = "ready", profileId = b.ProfileId };
        object Changes(string owner, string profileId = null, string record = null) =>
            new { type = "changes", profileId = profileId ?? b.ProfileId, owner, records = new[] { new { owner = record ?? owner, type = "task" } } };

        foreach (var (what, code, first, later) in new (string, string, object, object[])[]
        {
            ("says it's Work", SyncCode.ProfileMismatch, Welcome(kind: "Work"), null),
            ("doesn't say its profile", SyncCode.HubProfileUnset, Welcome(kind: null), null),
            ("has another profile id", SyncCode.ProfileReplaced, Welcome(profileId: SkreetStore.NewUid()), null),
            ("is another computer", SyncCode.ProfileReplaced, Welcome(device: SkreetStore.NewUid()), null),
            ("is older", SyncCode.Version, Welcome("0.9"), null),
            ("starts with something else", SyncCode.Malformed, Changes(b.HubDeviceId), null),
            ("sends another profile's message", SyncCode.ProfileMismatch, Welcome(), new object[] { ready, Changes(b.HubDeviceId, profileId: SkreetStore.NewUid()) }),
            ("claims this PC's own records", SyncCode.NotOwner, Welcome(), new object[] { ready, Changes(pc.Device) }),
            ("hides one in its own batch", SyncCode.NotOwner, Welcome(), new object[] { ready, Changes(b.HubDeviceId, record: pc.Device) }),
            ("sends records of nobody it listed", SyncCode.NotOwner, Welcome(), new object[] { ready, Changes(SkreetStore.NewUid()) })
        })
        {
            bool heardReady = false;
            await using var fake = await Fake(hub.KeyFile, async ws =>
            {
                await Next(ws);
                await ws.Send(first, default);
                heardReady = await Next(ws) != null;
                if (later == null || !heardReady) return;
                foreach (var m in later) await ws.Send(m, default);
                await Next(ws);
            });
            Move(pc, fake.Port);
            await pc.Stops(code, "a hub that " + what);
            Check(NoCopies(pc) && (later != null || !heardReady), "nothing from a hub that " + what);
        }
        Move(pc, hub.Sync.Port);
        Check(pc.State == before, "none of them changed this PC");
    }

    // The hub's address changed, in both places.
    internal static void Move(Pc pc, int port)
    {
        var b = pc.Copy with { Address = "127.0.0.1:" + port };
        pc.Store.SaveBinding(b, pc.Store.Binding().Block);
        pc.Copy = b;
    }

    // W3: a hub that says nothing at all, and ones that say nonsense at every point. use: what the window does meanwhile.
    internal static async Task BadHubs(Pc pc, Hub hub, Action use)
    {
        await pc.Sync.Stop();
        var b = pc.Copy;
        var welcome = new { type = "welcome", protocol = "1.1", kind = "Personal", profileId = b.ProfileId, hubDeviceId = b.HubDeviceId };
        var ready = new { type = "ready", profileId = b.ProfileId };
        foreach (var nonsense in new object[]
        {
            null, new { type = "have", profileId = b.ProfileId }, new { type = "computers", profileId = b.ProfileId, owners = 7 }, new { type = "changes", profileId = b.ProfileId, owner = b.HubDeviceId, records = new[] { new { owner = b.HubDeviceId } } },
            new { type = "snapshot.end", profileId = b.ProfileId, owner = b.HubDeviceId, id = SkreetStore.NewUid(), count = 1 }, new { type = "block", profileId = b.ProfileId, start = 9, end = 1 }
        })
        {
            using var over = new CancellationTokenSource();
            await using var fake = await Fake(hub.KeyFile, async ws =>
            {
                try
                {
                    await ws.Receive(over.Token);
                    if (nonsense != null)
                    {
                        await ws.Send(welcome, over.Token);
                        await ws.Receive(over.Token);
                        await ws.Send(ready, over.Token);
                        await ws.Send(nonsense, over.Token);
                    }
                    await Task.Delay(-1, over.Token);
                }
                catch (OperationCanceledException) { }
            });
            Move(pc, fake.Port);
            pc.Sync.Start();
            if (nonsense != null) await Until(() => { use(); return pc.Sync.Status is { State: SyncState.Stopped, Code: SyncCode.Malformed }; }, "nonsense: " + nonsense + ": " + pc.Sync.Status);
            else for (int i = 0; i < 50; i++) { use(); await Task.Delay(5); }
            pc.Store.CreateTask(1, "Work goes on");
            await pc.Sync.Stop();
            over.Cancel();
        }
        Move(pc, hub.Sync.Port);
        pc.Sync.Start();
        await Until(() => pc.Sync.Status.UpToDate, "a good hub again: " + pc.Sync.Status);
    }

    sealed class FakeHub(WebApplication app, HubKey key) : IAsyncDisposable
    {
        public int Requests;
        public int Port => new Uri(app.Urls.First()).Port;
        public async ValueTask DisposeAsync()
        {
            try { await app.StopAsync(new CancellationToken(true)); } catch (OperationCanceledException) { }
            await app.DisposeAsync();
            key.Dispose();
        }
    }

    static async Task<FakeHub> Fake(string keyFile, Func<SyncSocket, Task> talk)
    {
        var key = HubKey.Load(keyFile);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0,
            o => o.UseHttps(new Microsoft.AspNetCore.Server.Kestrel.Https.HttpsConnectionAdapterOptions { ServerCertificate = key.Certificate })));
        var app = builder.Build();
        var fake = new FakeHub(app, key);
        app.UseWebSockets();
        ((IApplicationBuilder)app).Run(async c =>
        {
            Interlocked.Increment(ref fake.Requests);
            if (!c.WebSockets.IsWebSocketRequest) return;
            using var ws = new SyncSocket(await c.WebSockets.AcceptWebSocketAsync());
            try { await talk(ws); } catch (Exception ex) when (SyncPc.Network(ex)) { }
            await ws.Close();
        });
        await app.StartAsync();
        return fake;
    }

    // ---------------- links that don't work, and pairing again ----------------
    static async Task BadLinks()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        using var late = new Pc(Profile.Personal);
        string before = late.State;
        await Refused(() => late.Sync.Pair("hello"), SyncCode.BadLink, "not a link");

        var used = hub.Link();
        await pc.Sync.Pair(used);
        var hubBefore = hub.State;
        var no = await Refused(() => late.Sync.Pair(used), SyncCode.PairingCode, "a link that was used");
        Check(no.Message == "That pairing link is wrong, was already used or has expired. Make a new one on the Steam Machine.", no.Message);
        Console.WriteLine("  Refused a used link: " + no.Message);

        var expired = hub.Link();
        hub.Now += OneTimeCode.Life;
        await Refused(() => late.Sync.Pair(expired), SyncCode.PairingCode, "a link after 10 minutes");
        var old = hub.Link();
        hub.Link();
        await Refused(() => late.Sync.Pair(old), SyncCode.PairingCode, "a link replaced by a newer one");
        var guessed = hub.Link();
        for (int i = 0; i < OneTimeCode.MaxTries; i++) await Refused(() => late.Sync.Pair(guessed.Replace(Code(guessed), "AAAA-AAAA")), SyncCode.PairingCode, "a guess");
        await Refused(() => late.Sync.Pair(guessed), SyncCode.PairingCode, "the right code after five guesses");

        foreach (var body in new[] { "", "[]", "{", "\"x\"" }) Check((await Post(hub, "pair", body)).Code == SyncCode.Malformed, "not a request: " + body);
        Check((await Post(hub, "pair", "{\"code\":\"" + new string('A', 20000) + "\"}")).Status is 400 or 413, "a request that is too large");
        foreach (var id in new[] { null, "", "x", hub.Device, hub.Device.ToUpperInvariant() })
            Check((await Post(hub, "pair", new { protocol = "1.0", kind = "Personal", profileId = hub.Sync.ProfileId, deviceId = id, code = Code(hub.Link()) })).Code == SyncCode.DeviceMismatch, "not another computer's id: " + id);
        Check(hub.State == hubBefore && late.State == before, "none of it changed either side");

        // The hub is off: said as such, and nothing is saved.
        var link = hub.Link();
        await hub.Sync.StopAsync();
        bool failed = false;
        try { await late.Sync.Pair(link); } catch (Exception ex) when (SyncPc.Network(ex)) { failed = true; }
        Check(failed && late.State == before, "a hub that can't be reached changes nothing");
    }

    // P5, and unpairing: bound to one hub for good.
    static async Task OnePcOneHub()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        await using var another = await Hub.Start(Profile.Personal);
        await using var work = await Hub.Start(Profile.Work);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        string before = pc.State, hubBefore = hub.State, anotherBefore = another.State, tasks = Tasks(pc.Store);
        await Refused(() => pc.Sync.Pair(hub.Link()), SyncCode.AlreadyPaired, "pairing twice");
        await Refused(() => pc.Sync.Pair(another.Link()), SyncCode.ProfileReplaced, "a second hub of the same kind");
        await Refused(() => pc.Sync.Pair(work.Link()), SyncCode.ProfileMismatch, "a hub of the other kind");
        Check(pc.State == before && hub.State == hubBefore && another.State == anotherBefore && pc.Sync.Status.State == SyncState.Connected, "the pairing it has goes on");

        var token = pc.Vault.Token;
        Check(await pc.Sync.Unpair() && pc.Vault.Token == null && hub.Store.Computers().Count == 0 && !hub.Sync.IsConnected(pc.Device), "unpaired on both sides");
        Check((await Post(hub, "confirm", Hello(hub, pc.Device), token)).Code == SyncCode.Unpaired, "the old token opens nothing");
        Check(pc.Store.Binding() is { Bound: true, Paired: false } && Tasks(pc.Store) == tasks, "still bound; its tasks and chats are untouched");
        pc.Restart();
        await Refused(() => pc.Sync.Pair(another.Link()), SyncCode.ProfileReplaced, "another hub after unpairing");
        await Refused(() => pc.Sync.Pair(work.Link()), SyncCode.ProfileMismatch, "the other profile after unpairing");
        await pc.Join(hub);
        Check(hub.Store.Computers().Single().Block.Start == 10001, "a block is never given out twice");

        // Pairing again while the hub still lists it: one entry, a new token, the same block.
        await hub.Sync.StopAsync();
        Check(!await pc.Sync.Unpair() && pc.Vault.Token == null && pc.Store.Binding() is { Paired: false }, "unpairing works without the hub");
        await hub.Restart();
        await pc.Join(hub);
        Check(hub.Store.Computers().Single() is { Confirmed: true, Block.Start: 10001 }, "one entry for one PC");
    }

    // P13.
    static async Task NeverConfirmed()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        var before = pc.State;
        await pc.Sync.Pair(hub.Link());
        pc.Restart();   // closed before the answer
        pc.Sync.Start();
        await Until(() => pc.Store.Binding() == null && hub.Store.Computers().Count == 0, "unpaired at the next start");
        Check(pc.State == before && !hub.Sync.IsConnected(pc.Device), "as before pairing");
        await Refused(() => pc.Sync.Confirm(), SyncCode.Unpaired, "nothing to confirm");

        await pc.Sync.Pair(hub.Link());
        Check(await pc.Sync.Unpair() && pc.State == before && hub.Store.Computers().Count == 0, "Cancel does the same");

        await pc.Sync.Pair(hub.Link());
        hub.Now += TimeSpan.FromHours(2);
        await Refused(() => pc.Sync.Confirm(), SyncCode.Unpaired, "too late to confirm");
        await hub.Restart();
        Check(hub.Store.Computers().Count == 0, "the hub forgets pairings nobody confirmed");
    }

    // ---------------- section 9, row by row ----------------
    static async Task HubRefuses()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await pc.Sync.Stop();
        await Until(() => !hub.Sync.IsConnected(pc.Device), "the session to end");
        var before = hub.State;

        Check((await Post(hub, "confirm", Hello(hub, pc.Device), pc.Vault.Token, host: "evil.example")).Code == SyncCode.NotAllowed, "a name the hub doesn't go by");
        foreach (var token in new[] { null, "", new string('0', 64), hub.Store.Db.Scalar("SELECT token_hash FROM sync_computers") as string })
            Check(await Post(hub, "confirm", Hello(hub, pc.Device), token) is { Status: 401, Code: SyncCode.Unpaired }, "a token it doesn't know");
        Check((await Post(hub, "confirm", Hello(hub, pc.Device, "Work"), pc.Vault.Token)).Code == SyncCode.ProfileMismatch, "confirming as Work");
        Check((await Post(hub, "unpair", Hello(hub, pc.Device, "Work"), pc.Vault.Token)).Code == SyncCode.ProfileMismatch, "leaving as Work");
        Check(Util.Str(await Greet(hub, pc.Vault.Token, Hello(hub, SkreetStore.NewUid())), "code") == SyncCode.DeviceMismatch, "another computer with this token");
        Check(Util.Str(await Greet(hub, pc.Vault.Token, Hello(hub, pc.Device, profileId: SkreetStore.NewUid())), "code") == SyncCode.ProfileReplaced, "another profile id");
        Check(Util.Str(await Greet(hub, pc.Vault.Token, Hello(hub, pc.Device, type: "changes")), "code") == SyncCode.Malformed, "no hello");
        Check(hub.State == before, "none of it changed the hub");

        // The hub lost track of who it is: its pairing data says Work.
        hub.Store.Db.Exec("UPDATE sync_hub SET kind='Work'");
        Check((await pc.Stops(SyncCode.HubProfileUnset, "a hub that isn't sure")).StartsWith("The hub doesn't know which profile it is"), "says so");
        bool started = true;
        try { await hub.Restart(); } catch (ProfileException) { started = false; }
        Check(!started, "a hub doesn't start with another profile's data");
        hub.Store.Db.Exec("UPDATE sync_hub SET kind='Personal'");

        // Its key is gone while PCs rely on it: it doesn't quietly become another hub.
        File.Move(hub.KeyFile, hub.KeyFile + ".away");
        string why = null;
        try { new SyncHub(hub.Store, Profile.Personal, hub.Device, hub.KeyFile, "").Dispose(); } catch (IOException ex) { why = ex.Message; }
        Check(why?.Contains("is gone") == true && !File.Exists(hub.KeyFile), "no new key: " + why);
        File.Move(hub.KeyFile + ".away", hub.KeyFile);
        await hub.Restart();
        Move(pc, hub.Sync.Port);

        pc.Sync.Start();
        await Until(() => hub.Sync.IsConnected(pc.Device), "connected");
        Check(hub.Sync.Remove(pc.Device) && !hub.Sync.Remove(pc.Device), "removed on the hub");
        await Until(() => pc.Sync.Status is { State: SyncState.Stopped, Code: SyncCode.Unpaired }, "a removed PC is cut off and stops trying: " + pc.Sync.Status);
    }

    // W4 for as far as there are versions.
    static async Task Versions()
    {
        foreach (var (h, p, older) in new[] { ("1.0", "1.0", null), ("1.0", "1.7", null), ("2.0", "1.3", null), ("3.0", "1.0", "pc"), ("1.0", "2.0", "hub"), ("1.0", null, "pc"), ("1.0", "x", "pc"), ("1.0", "0.9", "pc"), (null, "1.0", "hub") })
            Check(SyncRules.Older(h, p) == older, $"hub {h}, PC {p}: {SyncRules.Older(h, p)}");

        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await pc.Sync.Stop();
        int port = hub.Sync.Port;
        await hub.Restart(port, "2.0");
        pc.Sync.Start();
        await Until(() => pc.Sync.Status.State == SyncState.Connected, "a hub one version ahead: " + pc.Sync.Status);
        await pc.Sync.Stop();
        await hub.Restart(port, "3.0");
        Check(await pc.Stops(SyncCode.Version, "a hub two ahead") == "Update SkreetOs on this PC to sync again.", "says what to update");
        await hub.Restart(port);
        pc.Restart("2.0");
        Check(await pc.Stops(SyncCode.Version, "a PC ahead of its hub") == "Update SkreetOs on the hub to sync again.", "says what to update");
    }

    // P7 and the second table of section 9, with made-up records.
    static async Task Messages()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        await Until(() => pc.Sync.Status.UpToDate, "the first copy");
        await pc.Sync.Stop();
        await Until(() => !hub.Sync.IsConnected(pc.Device), "the session to end");
        var before = Tasks(hub.Store);

        async Task<SyncSocket> Ready()
        {
            var ws = await Open(hub, pc.Vault.Token);
            await ws.Send(Hello(hub, pc.Device), default);
            Check(Util.Str((await Next(ws)).Value, "type") == "welcome", "welcome");
            await ws.Send(new { type = "ready", profileId = hub.Sync.ProfileId }, default);
            Check(Util.Str((await Next(ws)).Value, "type") == "ready", "ready");
            return ws;
        }
        // Ids inside a record have hyphens. It starts where the hub's copy ends, so only what's wrong with it can be why it's refused.
        var mine = Guid.ParseExact(pc.Device, "N");
        var at = hub.Sync.Copies.Position(mine);
        var to = new { rev = at.Rev + 1, changeId = SkreetStore.NewUid() };
        object Record(string owner) => new { owner = Guid.Parse(owner), type = "chat", uid = Guid.NewGuid(), to.rev, changeId = Guid.Parse(to.changeId), deleted = false, data = new { name = "Made up", provider = "claude", created = hub.Now, lastActive = hub.Now } };
        object Batch(string owner, params object[] records) => new { type = "changes", profileId = hub.Sync.ProfileId, owner, from = new { rev = at.Rev, changeId = at.ChangeId }, to, records };
        int Copied() => hub.Sync.Copies.Records(mine).Count;
        int had = Copied();

        using (var ws = await Ready())
        {
            await ws.Send(new { type = "something new", profileId = hub.Sync.ProfileId }, default);
            foreach (var target in new[] { null, "x", SkreetStore.NewUid() })
            {
                await ws.Send(new { type = "command", profileId = hub.Sync.ProfileId, id = "1", target }, default);
                var no = (await Next(ws)).Value;
                Check(Util.Str(no, "state") == "Refused" && Util.Str(no, "code") == SyncCode.NoTarget, "a command for nobody: " + no);
            }
            await ws.Send(new { type = "command", profileId = hub.Sync.ProfileId, id = "2", target = hub.Device }, default);
            Check(Util.Str((await Next(ws)).Value, "code") == "UNKNOWN_COMMAND", "no command works yet");
            await ws.Send(Batch(mine.ToString(), Record(pc.Device)), default);   // records write ids with hyphens
            var yes = (await Next(ws)).Value;
            Check(Util.Str(yes, "type") == "ack" && Copied() == had + 1 && hub.Sync.IsConnected(pc.Device), $"its own records pass, and the session goes on: {yes}, {had} and then {Copied()}");
            at = hub.Sync.Copies.Position(mine);
            to = new { rev = at.Rev + 1, changeId = SkreetStore.NewUid() };
        }

        var foreign = SkreetStore.NewUid();
        foreach (var (what, code, message) in new (string, string, object)[]
        {
            ("another profile's id", SyncCode.ProfileMismatch, new { type = "changes", profileId = foreign, owner = pc.Device, records = new[] { Record(pc.Device) } }),
            ("no profile id", SyncCode.ProfileMismatch, new { type = "changes", owner = pc.Device, records = new[] { Record(pc.Device) } }),
            ("an unknown type with another profile's id", SyncCode.ProfileMismatch, new { type = "whatever", profileId = foreign }),
            ("another owner", SyncCode.NotOwner, Batch(foreign, Record(foreign))),
            ("the hub's records", SyncCode.NotOwner, Batch(hub.Device, Record(hub.Device))),
            ("one foreign record among its own", SyncCode.NotOwner, Batch(pc.Device, Record(pc.Device), Record(foreign))),
            ("a record without an owner", SyncCode.NotOwner, Batch(pc.Device, new { type = "task" })),
            ("a snapshot of another computer", SyncCode.NotOwner, new { type = "snapshot.begin", profileId = hub.Sync.ProfileId, owner = foreign, id = SkreetStore.NewUid(), rev = 1, changeId = SkreetStore.NewUid() }),
            ("a snapshot part of another computer", SyncCode.NotOwner, new { type = "snapshot.records", profileId = hub.Sync.ProfileId, owner = foreign, id = SkreetStore.NewUid(), records = new[] { Record(foreign) } }),
            ("the hub's own time of syncing", SyncCode.NotOwner, new { type = "synced", profileId = hub.Sync.ProfileId, owner = hub.Device }),
            ("a record that isn't whole", SyncCode.Malformed, Batch(pc.Device, new { owner = pc.Device, type = "chat", uid = "x" })),
            ("a batch from nowhere", SyncCode.Malformed, new { type = "changes", profileId = hub.Sync.ProfileId, owner = pc.Device, records = new[] { Record(pc.Device) } }),
            ("no records", SyncCode.NotOwner, new { type = "changes", profileId = hub.Sync.ProfileId, owner = pc.Device })
        })
        {
            using var ws = await Ready();
            await ws.Send(message, default);
            var no = (await Next(ws)).Value;
            Check(Util.Str(no, "type") == "refused" && Util.Str(no, "code") == code, $"{what}: {no}");
            Check(await Next(ws) == null, what + " ends the session");
        }
        Check(Copied() == had + 1 && Tasks(hub.Store) == before, "nothing of it was kept");
        Check(!(Dump(hub.Store) + Log(hub.Store)).Contains("Made up"), "or logged");
    }

    // P12, and a token that's gone.
    static async Task WrittenDownTwice()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        var good = pc.Copy;
        foreach (var bad in new[] { null, good with { Kind = "Work" }, good with { Address = "127.0.0.1:1" }, good with { ProfileId = SkreetStore.NewUid() }, good with { Confirmed = false } })
        {
            pc.Copy = bad;
            Check((await pc.Stops(SyncCode.BindingDiffers, "settings that say something else")).Contains("don't agree"), "says why");
        }
        pc.Copy = good;
        var token = pc.Vault.Token;
        pc.Vault.Token = null;
        await pc.Stops(SyncCode.Unpaired, "a token that's gone");
        pc.Vault.Token = token;
        pc.Sync.Start();
        await Until(() => pc.Sync.Status.State == SyncState.Connected, "fine again: " + pc.Sync.Status);
    }

    // P6: something else took the hub's port. It never sees the token, or even a request.
    static async Task WrongKey()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        using var fresh = new Pc(Profile.Personal);
        await pc.Join(hub);
        var file = Path.Combine(root, "impostor", "key.p12");
        HubKey.Create(file).Dispose();
        await using var impostor = await Fake(file, _ => Task.CompletedTask);
        Move(pc, impostor.Port);
        await pc.Stops(SyncCode.WrongHub, "an impostor");
        var no = await Refused(() => fresh.Sync.Pair(hub.Link().Replace(":" + hub.Sync.Port, ":" + impostor.Port)), SyncCode.WrongHub, "an impostor while pairing");
        Check(no.Message.Contains("Nothing was sent") && impostor.Requests == 0, "the impostor saw no request");
    }

    // Only network trouble is tried again by itself.
    static async Task ComesAndGoes()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        int port = hub.Sync.Port;
        await hub.Sync.StopAsync();
        await Until(() => pc.Retries > 1 && pc.Sync.Status.State is SyncState.Offline or SyncState.Connecting, "it keeps trying: " + pc.Sync.Status);
        // Nothing listens on the port now: the PC says so, and when it tries next, without any of the exception's own text.
        await Until(() => pc.Sync.Status is { State: SyncState.Offline, Retry: not null } s && s.Message.Contains("SkreetOs isn't running there"), "why it's offline: " + pc.Sync.Status);
        Check(pc.Sync.Status.Message.StartsWith("127.0.0.1 ") || pc.Sync.Status.Message.StartsWith("localhost "), "the hub's host, without its port: " + pc.Sync.Status.Message);
        await hub.Restart(port);
        await Until(() => pc.Sync.Status.State == SyncState.Connected, "back: " + pc.Sync.Status);
        Check(pc.Sync.Status.Retry == null, "no next try once it's connected");
    }

    // Windows woke up, the network changed, or the person chose Try now: the waiting try comes at once, and the waits start short again.
    static async Task Hurried()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        int port = hub.Sync.Port, held = 0;
        var holding = new SemaphoreSlim(0);
        pc.Hold = async (wait, stop) => { if (Interlocked.Increment(ref held) == 1) { holding.Release(); await Task.Delay(Timeout.Infinite, stop); } else await Task.Delay(20, stop); };
        lock (pc.Waits) pc.Waits.Clear();
        await hub.Sync.StopAsync();
        Check(await holding.WaitAsync(TimeSpan.FromSeconds(30)), "it waits for its next try");
        var waiting = pc.Sync.Status;
        Check(waiting is { State: SyncState.Offline, Retry: DateTime at } && at > DateTime.UtcNow.AddSeconds(-5) && at < DateTime.UtcNow.AddSeconds(5), "it says when that is: " + waiting);
        pc.Sync.Hurry();
        await Until(() => { lock (pc.Waits) return pc.Waits.Count >= 4; }, "it tries again at once, and then keeps trying");
        int[] waits;
        lock (pc.Waits) waits = pc.Waits.Take(4).ToArray();
        Check(waits.SequenceEqual(new[] { 1, 1, 2, 4 }), "after a hurry the waits start again from a second: " + string.Join(", ", waits));
        await hub.Restart(port);
        pc.Sync.Hurry();
        await Until(() => pc.Sync.Status.State == SyncState.Connected, "back: " + pc.Sync.Status);
    }

    // A port somebody else opened, as systemd does for the hub services.
    static async Task HandedSocket()
    {
        await using var hub = await Hub.Start(Profile.Personal);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Listen();
        int port = ((IPEndPoint)socket.LocalEndPoint).Port;
        var handle = (ulong)socket.Handle;
        socket.SafeHandle.SetHandleAsInvalid();   // the hub closes it
        await hub.Sync.StartAsync(handle, port, "local");
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        Check(hub.Sync.Port == port && pc.Copy.Address.EndsWith(":" + port), "the hub uses the port it was given");
    }

    // P10: a phone's token on the sync port, and a PC's on the phone's.
    static async Task OtherPort(Func<IRemoteHost> host)
    {
        await using var hub = await Hub.Start(Profile.Personal);
        using var pc = new Pc(Profile.Personal);
        await pc.Join(hub);
        var auth = new RemoteAuth();
        var phone = auth.Pair(auth.NewCode(), "phone");
        Check((await Post(hub, "confirm", Hello(hub, pc.Device), phone)).Code == SyncCode.Unpaired, "a phone's token on the sync port");
        var server = new RemoteServer(host(), auth, Path.Combine(root, "uploads"));
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            async Task<int> Ask(string token)
            {
                using var http = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false });
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/state");
                request.Headers.Add("Cookie", "skreetos=" + token);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await http.SendAsync(request);
                return (int)response.StatusCode;
            }
            Check(await Ask(phone) == 200 && await Ask(pc.Vault.Token) == 401, "a PC's token on the phone's port");
        }
        finally { await server.StopAsync(); }
    }
}
