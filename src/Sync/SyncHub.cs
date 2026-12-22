using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace SkreetOs
{
    // The hub's sync port (docs/SYNC.md 7.1 to 9): pairs PCs of its own profile and refuses everything else. TLS 1.3 with the hub's own
    // key, apart from the phone's port and its list of devices. Only the Linux app starts it; Windows never opens a port for sync.
    //   POST /sync/pair      the code from the link → a token. Unconfirmed until
    //   POST /sync/confirm   the person says yes on the PC
    //   POST /sync/unpair    the PC leaves
    //   GET  /sync/session   a WebSocket: hello → welcome → ready, then messages
    //   GET  /sync/files/id  a file that goes with a command this PC was given
    //   POST /sync/files     a file for a chat of the hub's own, from a PC that may control the hub
    // Each PC's records are kept as a copy (SyncReplica) and passed on to the profile's other PCs; the hub's own go to all of them
    // (SyncFlow). What a PC's chats are doing is only known while it's connected, and never written down; their messages are kept like records
    // once the person said yes on the PC (SyncChats). The profile's other PCs see it too, a chat's messages only when someone opens it there and that PC said they may
    // (SyncPeers). What the phone asks of a PC, or of the hub itself, goes through SyncHubCommands, and so does what a PC asks of the hub after the person
    // allowed that here. No PC can ask anything of another. Codes, tokens and content are never logged.
    internal sealed class SyncHub : IDisposable
    {
        static readonly TimeSpan Unconfirmed = TimeSpan.FromHours(1), FirstWords = TimeSpan.FromSeconds(10);
        const string FunnelHeader = "Tailscale-Funnel-Request";

        sealed class Session
        {
            public readonly string Id = SkreetStore.NewUid();
            public CancellationTokenSource End;
            public DateTime Since;
            public volatile SyncLive Live;
            public volatile bool Text;   // the PC said that messages may be kept
            public SyncHubCommands.Link Link;
            public bool Peers;           // its version knows the profile's other computers
            // Answers to what it asked, made beside the receiving. Each keeps its place in Room until it went out, so a PC that doesn't read
            // its answers isn't listened to either, and never more than MostAsked of them wait here. Still: asked when its turn comes; No goes out instead.
            public readonly Channel<(object Say, Func<bool> Still, object No)> Answers = Channel.CreateUnbounded<(object, Func<bool>, object)>();
            public readonly SemaphoreSlim Room = new(MostAsked, MostAsked);
            // Orders that arrived and aren't written down or refused yet: nobody may be told that these never got here.
            public readonly ConcurrentDictionary<string, bool> Doing = new();
        }
        const int MostAsked = 16, MostUploads = 4;
        int uploading;

        // A PC as it is now. Live: null while it isn't connected, or didn't say yet. Worked: chats that were working when it went away.
        internal sealed record Seen(SyncComputerRow Row, bool Online, DateTime? Since, SyncLive Live, bool Text, IReadOnlySet<Guid> Worked, bool Old = false);   // Old: connected, with a version that doesn't know the others
        static readonly IReadOnlySet<Guid> Nobody = new HashSet<Guid>();
        readonly ConcurrentDictionary<string, IReadOnlySet<Guid>> worked = new();
        long liveChanges;

        // Goes up with what Now would answer. Changed: that, or a copy, is another one. On any thread, and never while a lock is held.
        internal long LiveChanges => Interlocked.Read(ref liveChanges);
        internal event Action Changed;
        void SayChanged(bool live = false)
        {
            if (live) Interlocked.Increment(ref liveChanges);
            Changed?.Invoke();
        }

        internal string DeviceId => deviceId;
        internal DateTime Clock => now();
        internal IReadOnlyList<Seen> Now() => store.Computers().Where(c => c.Confirmed).Select(c => sessions.TryGetValue(c.DeviceId, out var s)
            ? new Seen(c, true, s.Since, s.Live, s.Text, Nobody, !s.Peers) : new Seen(c, false, null, null, false, worked.GetValueOrDefault(c.DeviceId, Nobody))).ToList();

        readonly SkreetStore store;
        readonly Profile kind;
        readonly string deviceId, version;
        readonly Func<DateTime> now;
        readonly OneTimeCode code;
        readonly HubKey key;
        readonly SyncReplica copies;
        readonly SyncOwner own;
        internal SyncHubCommands Commands { get; }
        internal SyncPeers Peers { get; }
        readonly object keeping = new();    // held while a copy is written, or a PC and its copy are removed: a removed PC can't write
        readonly object tracking = new();   // the hub's own list of changes
        readonly ConcurrentDictionary<string, Session> sessions = new();
        readonly Queue<DateTime> logged = new();
        CancellationTokenSource stopping;
        WebApplication app;
        Timer pruning, minding;
        string mode = "local";

        public string Protocol { get; init; } = SyncRules.Protocol;   // tests try others
        public TailscaleInfo Tailscale { get; set; } = TailscaleInfo.None;
        public string ProfileId { get; }
        public string Fingerprint => key.Fingerprint;
        public int Port { get; private set; }
        public bool Running => app != null;
        public bool IsConnected(string device) => sessions.ContainsKey(device);

        public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(1);   // how often it looks for something new to send
        internal SyncReplica Copies => copies;
        // When a PC's records last were all here, and how many there are of each type.
        public (DateTime? Synced, IReadOnlyDictionary<string, long> Counts) Summary(string device) => copies.Summary(IdOf(device));

        // Makes the hub's identity the first time. Throws IOException or ProfileException when it can't be sure who it is.
        public SyncHub(SkreetStore store, Profile kind, string deviceId, string keyFile, string version, Func<DateTime> now = null)
        {
            if (!store.PairingReady || !store.ControlReady) throw new IOException("The hub's database isn't ready for sync. " + store.HeldBack);
            if (deviceId == null) throw new IOException("This hub has no identity of its own (install-profile.json), so PCs can't be paired with it.");
            (this.store, this.kind, this.deviceId, this.version, this.now) = (store, kind, deviceId, version, now ?? (() => DateTime.UtcNow));
            if (store.StampedFor != kind) throw new ProfileException($"The hub's database doesn't belong to {Profiles.Name(kind)}, so it accepts no PCs.");
            code = new OneTimeCode(this.now);
            var hub = store.Hub();
            if (hub != null && hub.Kind != Profiles.Name(kind)) throw new ProfileException($"The hub's pairing data doesn't belong to {Profiles.Name(kind)}, so it accepts no PCs.");
            bool exists = File.Exists(keyFile), known = store.Computers().Count > 0;
            // With another key every paired PC would refuse this hub, as it should.
            if (known && !exists) throw new IOException($"The hub's key ({keyFile}) is gone. Put it back from a backup, or remove the paired PCs (--remove-pc) and pair them again.");
            key = exists ? HubKey.Load(keyFile) : HubKey.Create(keyFile);
            if (hub == null) store.CreateHub(SkreetStore.NewUid(), Profiles.Name(kind), key.Fingerprint);
            else if (hub.HubKey != key.Fingerprint)
            {
                if (known)
                {
                    key.Dispose();
                    throw new IOException($"The hub's key ({keyFile}) isn't the one its PCs know. Put the right one back, or remove the paired PCs (--remove-pc) and pair them again.");
                }
                store.SetHubKey(key.Fingerprint);
            }
            ProfileId = store.Hub().ProfileId;
            try { copies = SyncReplica.Open(SyncReplica.FileFor(store), kind, ProfileId); }
            catch (SyncRefusedException ex) { key.Dispose(); throw new IOException(ex.Message, ex); }
            catch { key.Dispose(); throw; }
            own = new SyncOwner(store, IdOf(deviceId));
            Commands = new SyncHubCommands(store, ProfileId, deviceId, Path.Combine(Path.GetDirectoryName(SyncReplica.FileFor(store)), "files"), this.now, () => SayChanged(live: true));
            Peers = new SyncPeers(this, store);
        }

        // on: the addresses to listen on, null = every interface. port 0 = any free one. Throws IOException when it's taken.
        public Task StartAsync(IReadOnlyList<IPAddress> on, int port, string mode) => Start(mode, port, (k, tls) =>
        {
            if (on == null) k.ListenAnyIP(port, tls);
            else foreach (var a in on) k.Listen(a, port, tls);
        });

        // A port systemd opened and handed over (linux/app/SystemdSocket.cs).
        public Task StartAsync(ulong socket, int port, string mode) => Start(mode, port, (k, tls) => k.ListenHandle(socket, tls));

        async Task Start(string mode, int port, Action<KestrelServerOptions, Action<ListenOptions>> listen)
        {
            await StopAsync();
            this.mode = mode;
            Tidy();
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = 16 * 1024;
                k.Limits.MaxConcurrentConnections = 100;
                listen(k, o =>
                {
                    o.Protocols = HttpProtocols.Http1;
                    o.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = key.Certificate, SslProtocols = SslProtocols.Tls13, HandshakeTimeout = TimeSpan.FromSeconds(10) });
                });
            });
            var next = builder.Build();
            next.UseWebSockets();
            ((IApplicationBuilder)next).Run(Handle);
            stopping = new CancellationTokenSource();
            try { await next.StartAsync(); }
            catch { await next.DisposeAsync(); throw; }
            app = next;
            pruning = new Timer(_ => Prune(), null, TimeSpan.Zero, TimeSpan.FromHours(1));
            Commands.Start(stopping.Token);
            minding = new Timer(_ => Commands.Tick(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
            Port = port != 0 ? port : new Uri(next.Urls.First().Replace("[::]", "localhost")).Port;
        }

        public async Task StopAsync()
        {
            code.Cancel();
            if (app == null) return;
            var old = app;
            app = null;
            pruning.Dispose();
            minding.Dispose();
            stopping.Cancel();   // ends the open sessions
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await old.StopAsync(limit.Token); } catch (OperationCanceledException) { }
            await old.DisposeAsync();
        }

        public void Dispose() { key.Dispose(); copies.Dispose(); }

        static Guid IdOf(string device) => Guid.ParseExact(device, "N");
        bool Paired(string device) => store.Computers().Any(c => c.Confirmed && c.DeviceId == device);

        // Pairings nobody confirmed go, and so do copies of PCs that aren't paired any more.
        void Tidy()
        {
            lock (keeping)
            {
                store.DropUnconfirmed(now() - Unconfirmed);
                copies.KeepOnly(store.Computers().Select(c => IdOf(c.DeviceId)).ToList());
            }
            Track(false);
        }

        // Messages of chats nobody used for 30 days, also of a PC that never comes back, and those that were only half here when it left.
        internal void Prune()
        {
            try
            {
                lock (keeping)
                {
                    copies.PruneText(now() - SyncReplica.KeepText);
                    foreach (var c in store.Computers().Where(c => !sessions.ContainsKey(c.DeviceId))) copies.DropUnfinishedText(IdOf(c.DeviceId));
                }
                SayChanged();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { }   // in an hour again; also when the hub just closed
        }

        // The hub's own changes are listed only while it has a PC to send them to.
        void Track(bool prepare)
        {
            var me = prepare ? SyncOwner.Describe(version, null) : null;   // looks for programs, so not under the lock
            lock (tracking)
            {
                if (!store.Computers().Any(c => c.Confirmed)) store.StopTracking();
                else if (prepare) { told = store.Hub().Block; own.Prepare(me with { KeyBlock = told }); }
            }
        }

        // Blocks of task numbers may change hands here. A PC that has to go on in another one connects again and hears it; the others hear of it
        // from this hub's own record.
        T Blocks<T>(string device, Func<T> change)
        {
            var before = store.Computers();
            var result = change();
            foreach (var c in store.Computers().Where(c => c.DeviceId != device && before.Any(b => b.DeviceId == c.DeviceId && b.Block != c.Block))) End(c.DeviceId);
            if (told != null && store.Hub().Block != told) Track(true);
            return result;
        }
        SyncKeyBlock told;   // the hub's block, as in its record

        // ---------------- for the person at the hub ----------------
        // Works once, for 10 minutes; an earlier link stops working.
        public string NewLink(string host) => SyncLink.Make(host, Port, kind, ProfileId, key.Fingerprint, code.New());

        // Ends its session at once, forgets its token and deletes its copies here. The PC's own data isn't touched. Throws
        // SyncTroubleException when the copies couldn't be deleted now; then they go at the next start.
        public bool Remove(string device)
        {
            bool known = store.RemoveComputer(device);
            End(device);
            worked.TryRemove(device, out _);
            Commands.Withdraw(device);
            Commands.Forget(device);
            lock (keeping) copies.Remove(IdOf(device));
            Track(false);
            SayChanged(live: true);
            return known;
        }

        // Whether that PC may control this hub. The person's word, from the hub's phone page or its terminal; nothing a PC sends ever gets here.
        // Off works at once and stops what hasn't started. Null: done. Else why it can't be.
        public string Allow(string device, bool on)
        {
            if (!store.SetAllowed(device, on)) return SyncRules.Say(SyncCode.NoTarget);
            if (!on) Commands.Withdraw(device);
            SayChanged(live: true);
            return null;
        }

        // The same while PCs can't connect.
        public static bool Remove(SkreetStore store, string device)
        {
            bool known = store.RemoveComputer(device);
            store.ForgetCommands(device);   // their files go at the next start
            if (File.Exists(SyncReplica.FileFor(store)) && store.Hub() is SyncHubRow hub && SyncRules.Kind(hub.Kind) is Profile kind)
                using (var copies = SyncReplica.Open(SyncReplica.FileFor(store), kind, hub.ProfileId)) copies.Remove(IdOf(device));
            return known;
        }

        bool Current(string device, Session session) => sessions.TryGetValue(device, out var s) && s == session;

        void End(string device)
        {
            if (!sessions.TryRemove(device, out var s)) return;
            try { s.End.Cancel(); } catch (ObjectDisposedException) { }
        }

        // ---------------- one request ----------------
        async Task Handle(HttpContext c)
        {
            c.Response.Headers.CacheControl = "no-store";
            try
            {
                // Section 9's checks, in its order: the hub itself, the caller, then (below) the token and what the PC says it is.
                if (!KnowsItself()) { await Refuse(c, 503, SyncCode.HubProfileUnset); return; }
                if (!RemoteNetwork.CallerAllowed(c.Connection.RemoteIpAddress, mode) || c.Request.Headers.ContainsKey(FunnelHeader) || c.Request.Headers.ContainsKey("Origin") ||
                    !RemoteNetwork.HostAllowed(c.Request.Host.Host, Tailscale, Environment.MachineName)) { await Refuse(c, 403, SyncCode.NotAllowed); return; }
                switch (c.Request.Method + " " + c.Request.Path.Value)
                {
                    case "POST /sync/pair": await Pair(c); break;
                    case "POST /sync/confirm": await Known(c, confirm: true); break;
                    case "POST /sync/unpair": await Known(c, confirm: false); break;
                    case "POST /sync/files": await TakeFile(c); break;
                    case "GET /sync/session": await Connect(c); break;
                    case var file when file.StartsWith("GET /sync/files/", StringComparison.Ordinal): await SendFile(c, file.Substring("GET /sync/files/".Length)); break;
                    default: c.Response.StatusCode = 404; break;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is Microsoft.AspNetCore.Http.BadHttpRequestException or JsonException && !c.Response.HasStarted) { await Refuse(c, 400, SyncCode.Malformed); }
            catch (Exception ex) when (ex is IOException or WebSocketException) { }   // the PC went away
            catch (Exception) when (!c.Response.HasStarted) { c.Response.StatusCode = 500; }
        }

        // Asked every time: the database could have been replaced since the start.
        bool KnowsItself() => store.StampedFor == kind && store.Hub() is SyncHubRow h && h.Kind == Profiles.Name(kind) && h.ProfileId == ProfileId;

        // Checks 4 to 8.
        string Wrong(SyncClaims pc, string tokensDevice) =>
            SyncRules.Check(pc, Protocol, kind, ProfileId) ?? (pc.DeviceId == tokensDevice ? null : SyncCode.DeviceMismatch);

        // The code and the sentence, and nothing else.
        async Task Refuse(HttpContext c, int status, string refusal, SyncClaims pc = null)
        {
            Log(refusal, pc?.DeviceId);
            var (older, text) = Describe(refusal, pc);
            c.Response.StatusCode = status;
            c.Response.Headers[SyncRules.RefusedHeader] = refusal;
            if (older != null) c.Response.Headers[SyncRules.OlderHeader] = older;
            await c.Response.WriteAsJsonAsync(new { code = refusal, message = text }, JsonSerializerOptions.Web, c.RequestAborted);
        }

        (string Older, string Text) Describe(string refusal, SyncClaims pc)
        {
            var older = refusal == SyncCode.Version ? SyncRules.Older(Protocol, pc?.Protocol) : null;
            return (older, SyncRules.Say(refusal, SyncRules.Kind(pc?.Kind), kind, older));
        }

        // Time, code and the PC's id, for finding out what happened. Capped, so strangers can't fill the database.
        void Log(string what, string device)
        {
            lock (logged)
            {
                while (logged.Count > 0 && now() - logged.Peek() > TimeSpan.FromHours(1)) logged.Dequeue();
                if (logged.Count >= 60) return;
                logged.Enqueue(now());
            }
            try { store.Event("sync.refused", data: what + (Profiles.IsDeviceId(device) ? " " + device : "")); }
            catch (Exception ex) when (ex is InvalidOperationException) { }
        }

        static async Task<JsonElement> Body(HttpContext c)
        {
            using var doc = await JsonDocument.ParseAsync(c.Request.Body, default, c.RequestAborted);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : throw new JsonException();
        }

        static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        // The PC a request's token belongs to, or null. A pairing nobody confirmed stops counting after an hour.
        SyncComputerRow Caller(HttpContext c)
        {
            var header = c.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length > 200) return null;
            var pc = store.ComputerByToken(Hash(header.Substring(7)));
            return pc != null && (pc.Confirmed || now() - pc.PairedUtc < Unconfirmed) ? pc : null;
        }

        async Task Pair(HttpContext c)
        {
            var body = await Body(c);
            var pc = SyncClaims.From(body);
            // The profile before the code: the answer to the wrong profile doesn't say whether the code was right, and the link stays good.
            var no = SyncRules.Check(pc, Protocol, kind, ProfileId);
            if (no == null && !(SkreetStore.IsUid(pc.DeviceId) && Profiles.IsDeviceId(pc.DeviceId) && pc.DeviceId != deviceId)) no = SyncCode.DeviceMismatch;
            if (no == null && !code.Use(Util.Str(body, "code"))) no = SyncCode.PairingCode;
            if (no != null) { await Refuse(c, 403, no, pc); return; }

            Tidy();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var name = Util.OneLine(Util.Str(body, "name"), 40);
            var block = Blocks(pc.DeviceId, () => store.AddComputer(pc.DeviceId, string.IsNullOrEmpty(name) ? "PC" : name, Hash(token), Util.Num(body, "highest"), now(), Numbers(body, "blocks")));
            End(pc.DeviceId);   // its earlier token is gone
            Commands.Withdraw(pc.DeviceId);   // a yes from before doesn't count for this pairing, neither the one for the PC nor the PC's
            Commands.Forget(pc.DeviceId);
            await c.Response.WriteAsJsonAsync(new
            {
                protocol = Protocol, kind = Profiles.Name(kind), profileId = ProfileId, hubDeviceId = deviceId, token, blockStart = block.Start, blockEnd = block.End
            }, JsonSerializerOptions.Web, c.RequestAborted);
        }

        static List<long> Numbers(JsonElement e, string name) => Util.Has(e, name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out _)).Select(n => n.GetInt64()).Take(1000).ToList() : null;

        // Confirming or leaving: the token first, then the same checks as everywhere.
        async Task Known(HttpContext c, bool confirm)
        {
            if (Caller(c) is not SyncComputerRow pc) { await Refuse(c, 401, SyncCode.Unpaired); return; }
            var claims = SyncClaims.From(await Body(c));
            if (Wrong(claims, pc.DeviceId) is string no) { await Refuse(c, 403, no, claims); return; }
            if (confirm)
            {
                store.ConfirmComputer(pc.DeviceId);
                await Task.Run(() => Track(true));
            }
            else Remove(pc.DeviceId);
            // Before the PC gives out its first number in its block.
            await c.Response.WriteAsJsonAsync(new { ok = true, keys = confirm ? TakenNumbers(pc.DeviceId) : null }, JsonSerializerOptions.Web, c.RequestAborted);
        }

        // Only to the PC whose command it goes with, and only while that hasn't ended.
        async Task SendFile(HttpContext c, string id)
        {
            if (Caller(c) is not { Confirmed: true } pc) { await Refuse(c, 401, SyncCode.Unpaired); return; }
            if (Commands.File(pc.DeviceId, id) is not CommandFile file || !File.Exists(file.Path)) { c.Response.StatusCode = 404; return; }
            c.Response.ContentType = "application/octet-stream";
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, c.RequestAborted);
            await using var bytes = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            c.Response.ContentLength = bytes.Length;
            await bytes.CopyToAsync(c.Response.Body, 128 * 1024, stop.Token);
        }

        // POST /sync/files?chat=<the chat, or a draft's id>&name=…, the file as the body → its id, for the order that follows. Not a byte is read
        // unless this PC may control the hub.
        async Task TakeFile(HttpContext c)
        {
            if (Caller(c) is not { Confirmed: true } pc) { await Refuse(c, 401, SyncCode.Unpaired); return; }
            Task No(int status, string why) { c.Response.StatusCode = status; return c.Response.WriteAsJsonAsync(new { problem = why }, JsonSerializerOptions.Web, c.RequestAborted); }
            string chat = c.Request.Query["chat"].ToString(), yes = store.AllowedOf(pc.DeviceId);
            if (yes == null) { await No(403, SyncHubCommands.NotFromPc); return; }
            if (c.Request.ContentLength is not long size) { await No(411, "The file's size is missing."); return; }
            if (size > RemoteUploads.MaxFile) { await No(413, "That file is over 2 GB."); return; }
            if (!RemoteUploads.IsDraft(chat) && !store.HasChat(chat)) { await No(404, "That chat isn't on the hub any more."); return; }
            if (!Commands.Files.HasRoom(size)) { await No(507, "The hub is too low on disk space for that file."); return; }
            if (Interlocked.Increment(ref uploading) > MostUploads) { Interlocked.Decrement(ref uploading); await No(503, "Other files are still on their way to the hub. Try again in a moment."); return; }
            try
            {
                c.Features.Get<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = RemoteUploads.MaxFile;
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, c.RequestAborted);
                var who = SyncHubCommands.Sender(pc.DeviceId);
                var saved = await Commands.Files.Save(who, chat, c.Request.Query["name"].ToString(), c.Request.Body, size, TimeSpan.FromSeconds(60), stop.Token);
                if (saved == null) { await No(400, "The file didn't arrive complete. Try again."); return; }
                if (store.AllowedOf(pc.DeviceId) != yes) { Commands.Files.Discard(who, chat, saved.Id); await No(403, SyncHubCommands.NotFromPc); return; }
                await c.Response.WriteAsJsonAsync(new { id = saved.Id, sha256 = saved.Sha256 }, JsonSerializerOptions.Web, c.RequestAborted);
            }
            catch (TimeoutException) when (!c.Response.HasStarted) { await No(408, "The file stopped partway. Try again."); }
            catch (Exception ex) when (ex is IOException and not Microsoft.AspNetCore.Http.BadHttpRequestException or UnauthorizedAccessException && !c.RequestAborted.IsCancellationRequested && !c.Response.HasStarted) { await No(507, "The hub couldn't save that file."); }
            finally { Interlocked.Decrement(ref uploading); }
        }

        // ---------------- a session ----------------
        async Task Connect(HttpContext c)
        {
            if (Caller(c) is not { Confirmed: true } pc) { await Refuse(c, 401, SyncCode.Unpaired); return; }
            if (!c.WebSockets.IsWebSocketRequest) { c.Response.StatusCode = 400; return; }
            using var end = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, c.RequestAborted);
            using var ws = new SyncSocket(await c.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = SyncRules.Ping, KeepAliveTimeout = SyncRules.Silence }));
            var claims = new SyncClaims(null, null, null, null);
            var session = new Session { End = end, Since = now() };
            bool began = false;
            try
            {
                if (await ws.Receive(FirstWords, end.Token) is not JsonElement hello) return;
                if (Util.Str(hello, "type") != "hello") throw SyncRules.Refusal(SyncCode.Malformed);
                claims = SyncClaims.From(hello);
                if (Wrong(claims, pc.DeviceId) is string no) throw SyncRules.Refusal(no);
                await ws.Send(new { type = "welcome", protocol = Protocol, kind = Profiles.Name(kind), profileId = ProfileId, hubDeviceId = deviceId, sessionId = session.Id, app = version }, end.Token);
                if (await ws.Receive(FirstWords, end.Token) is not JsonElement ready) return;   // the PC doesn't accept this hub
                CheckProfile(ready);
                if (Util.Str(ready, "type") != "ready") throw SyncRules.Refusal(SyncCode.Malformed);

                // A new session of the same PC replaces the old one, which can't write any more from here on (Flow).
                Session old;
                lock (keeping) { sessions.TryGetValue(pc.DeviceId, out old); sessions[pc.DeviceId] = session; }
                try { old?.End.Cancel(); } catch (ObjectDisposedException) { }
                if (Caller(c) == null) throw SyncRules.Refusal(SyncCode.Unpaired);   // removed while it was saying hello
                began = true;
                session.Peers = SyncRules.HasPeers(claims.Protocol) && SyncRules.HasPeers(Protocol);
                store.SawComputer(pc.DeviceId, now());
                worked.TryRemove(pc.DeviceId, out _);
                SayChanged(live: true);
                await ws.Send(new { type = "ready", profileId = ProfileId }, end.Token);
                session.Link = new(SyncRules.HasCommands(claims.Protocol)) { Send = (m, order, still) => ws.Send(m, end.Token, order, still) };
                Commands.Connected(pc.DeviceId, session.Link);
                if (!Current(pc.DeviceId, session)) { Commands.Gone(pc.DeviceId, session.Link); return; }   // replaced or removed just now
                await Task.Run(() => Track(true));
                own.LookUpRepos(stopping.Token);
                var flow = Flow(pc.DeviceId, session, (m, order) => ws.Send(m, end.Token, order));
                var parts = new List<Func<CancellationToken, Task>> { async stop =>
                {
                    while (await ws.Receive(stop) is JsonElement message) await Take(ws, flow, pc.DeviceId, session, message, end.Token, stop);
                }, async stop =>
                {
                    try { await flow.Run(stop); }
                    catch (SyncTroubleException) { await Trouble(ws, end.Token); throw; }   // before the other half stops, which hangs up
                }, stop => Commands.Deliver(pc.DeviceId, session.Link, stop) };
                if (session.Peers) parts.AddRange(new Func<CancellationToken, Task>[]
                {
                    stop => Peers.Tell(pc.DeviceId, (m, order, still) => ws.Send(m, end.Token, order, still), stop),
                    async stop =>
                    {
                        await foreach (var (say, still, no) in session.Answers.Reader.ReadAllAsync(stop))
                        {
                            if (!await ws.Send(say, end.Token, SyncOrder.Command, still)) await ws.Send(no, end.Token, SyncOrder.Command);
                            session.Room.Release();
                        }
                    }
                });
                await SyncFlow.Session(end.Token, parts.ToArray());
            }
            catch (SyncTroubleException) { await Trouble(ws, end.Token); }
            catch (SyncRefusedException ex)
            {
                Log(ex.Code, pc.DeviceId);
                var (older, text) = Describe(ex.Code, claims);
                await ws.Send(new { type = "refused", code = ex.Code, message = text, older }, end.Token);
            }
            catch (TimeoutException) { }
            finally
            {
                if (session.Link != null) Commands.Gone(pc.DeviceId, session.Link);
                if (sessions.TryRemove(new KeyValuePair<string, Session>(pc.DeviceId, session)) && began)
                {
                    if (session.Live is SyncLive last) worked[pc.DeviceId] = last.Chats.Where(c => c.Working).Select(c => c.ChatUid).ToHashSet();
                    try { store.SawComputer(pc.DeviceId, now()); }
                    catch (InvalidOperationException) { }   // busy, or closed with the hub
                    SayChanged(live: true);
                }
                await ws.Close();
            }
        }

        // The hub couldn't save or read something. The PC says so and tries again.
        Task Trouble(SyncSocket ws, CancellationToken stop) => ws.Send(new { type = "problem", profileId = ProfileId }, stop);

        SyncFlow Flow(string device, Session session, Func<object, SyncOrder, Task> send) => new(ProfileId, copies, send)
        {
            Own = own, Now = now, Every = Every,
            Keys = () => TakenNumbers(device),
            AfterOwn = () => { if (store.Hub().Block != told) Track(true); return Task.CompletedTask; },   // it went on in another block
            Relayed = () => store.Computers().Where(c => c.Confirmed && c.DeviceId != device).Select(c => copies.Source(IdOf(c.DeviceId))).ToList(),
            Writing = (owners, write) => Write(device, session, owners, write)
        };

        // Only its own copies, and only while it's paired and this is its connection.
        void Write(string device, Session session, IReadOnlyCollection<Guid> owners, Action write)
        {
            if (owners.Any(o => o != IdOf(device))) throw SyncRules.Refusal(SyncCode.NotOwner);
            lock (keeping)
            {
                if (!Current(device, session)) throw new OperationCanceledException();
                if (!Paired(device)) throw SyncRules.Refusal(SyncCode.Unpaired);
                write();
            }
        }

        // What its chats are doing, and their messages (SyncChats). True when the message was about that.
        bool TakeChats(SyncFlow flow, string device, Session session, JsonElement m)
        {
            var type = Util.Str(m, "type");
            if (type is not ("live" or "chat.copy" or "chat.text")) return false;
            var me = IdOf(device);
            var owner = Guid.TryParse(Util.Str(m, "owner"), out var id) ? id : Guid.Empty;
            try
            {
                switch (type)
                {
                    case "live":
                        if (owner != me) throw SyncRules.Refusal(SyncCode.NotOwner);
                        var live = SyncLive.Read(m);
                        Write(device, session, new[] { owner }, () => session.Live = live);
                        SayChanged(live: true);
                        return true;
                    case "chat.copy":
                        bool on = Util.Bool(m, "on");
                        object answer = null;
                        Write(device, session, new[] { owner }, () =>
                        {
                            session.Text = on;
                            store.SetSharesText(device, on && Util.Bool(m, "share"));   // an older PC doesn't say, and that's no
                            if (on) copies.DropUnfinishedText(me); else copies.RemoveText(me);
                            answer = on ? new { type = "chat.have", profileId = ProfileId, chats = copies.Texts(me).Select(t => new { chat = SyncId.ToDatabase(t.Chat), load = SyncId.ToDatabase(t.Load), next = t.Next }).ToArray() }
                                : new { type = "chat.copied", profileId = ProfileId, on = false };
                        });
                        flow.Reply(answer);
                        SayChanged(live: true);
                        return true;
                    default:
                        if (!Util.Has(m, "messages", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > SyncReplica.MostInOne) throw new JsonException();
                        Guid chat = SyncChats.IdOf(m, "chat"), load = SyncChats.IdOf(m, "load");
                        long first = Util.Num(m, "first");
                        var messages = list.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Object ? x.Deserialize<SyncMessage>(JsonSerializerOptions.Web) : throw new JsonException()).ToList();
                        var active = Util.Date(Util.Str(m, "active")) ?? throw new JsonException();
                        Write(device, session, new[] { owner }, () =>
                        {
                            if (!session.Text) throw SyncRules.Refusal(SyncCode.Malformed);   // it never said that messages may be kept
                            copies.SaveText(me, chat, load, first, messages, Util.Bool(m, "start"), Util.Bool(m, "more"), active < now() ? active : now());
                        });
                        flow.Reply(new { type = "chat.ack", profileId = ProfileId, chat = SyncId.ToDatabase(chat), load = SyncId.ToDatabase(load), next = first + messages.Count });
                        SayChanged();
                        return true;
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or NotSupportedException or ArgumentException) { throw SyncRules.Refusal(SyncCode.Malformed); }
        }

        IReadOnlyDictionary<string, long> TakenNumbers(string device) => store.HighestIn(store.Computers().FirstOrDefault(c => c.DeviceId == device)?.Block, copies.HighestKeys());

        // Null when the PC has the right block of task numbers and enough of it left. Asking again after an answer got lost doesn't use up another.
        SyncKeyBlock Block(string device, Session session, JsonElement m)
        {
            lock (keeping)
            {
                if (!Current(device, session)) throw new OperationCanceledException();   // replaced: the answer would go nowhere
                if (!Paired(device)) return null;
                if (Blocks(device, () => store.CheckBlock(device, Util.Num(m, "start"), Util.Num(m, "end"), Numbers(m, "blocks"))) is SyncKeyBlock given) return given;
                return Util.Has(m, "low", out var low) && low.ValueKind == JsonValueKind.True ? store.AnotherBlock(device) : null;
            }
        }

        void CheckProfile(JsonElement message)
        {
            if (Util.Str(message, "profileId") != ProfileId) throw SyncRules.OtherProfileInside();
        }

        // What a PC asks of the hub or wants to see (SyncPeers, SyncHubCommands). Answered beside the receiving: some of it takes seconds. True when it
        // was one of these. Whose question it is comes from the session, never from the message.
        // receiving: ends with any part of the session. Whoever makes room may be gone by then.
        async Task<bool> Asked(string device, Session session, JsonElement m, CancellationToken stop, CancellationToken receiving)
        {
            string type = Util.Str(m, "type"), id = Util.Str(m, "id");
            if (type is not ("order" or "order.ask" or "chat.open" or "view")) return false;
            if (!SkreetStore.IsUid(id)) throw SyncRules.Refusal(SyncCode.Malformed);
            object Ordered(RemoteOrdered r, bool unsure = false) => new
            {
                type = "ordered", profileId = ProfileId, id, unsure, command = r.Command, problem = r.Problem, status = r.Status, secret = r.Secret is SecretHit hit ? new { why = hit.Why, masked = hit.Masked } : null
            };
            object No(string why) => type switch
            {
                "chat.open" => new { type = "chat.page", profileId = ProfileId, id, problem = why }, "view" => new { type = "view.result", profileId = ProfileId, id, problem = why },
                _ => Ordered(new RemoteOrdered(null, why, 503), unsure: true)   // it may have been done
            };
            // What's in it may only go out while that's still allowed.
            Func<bool> still = type switch { "chat.open" => () => Peers.MayShow(m), "view" => () => Commands.MayView(device, m), _ => null };
            object no = type switch { "chat.open" => No("That PC doesn't show its chat messages on your other PCs any more."), "view" => No(SyncHubCommands.NotFromPc), _ => null };
            await session.Room.WaitAsync(receiving);
            bool order = type == "order", doing = session.Doing.ContainsKey(id);   // looked up in the order they came in
            if (order) session.Doing[id] = true;
            _ = Task.Run(async () =>
            {
                object say = null;
                try
                {
                    say = type switch
                    {
                        "chat.open" => await Peers.Open(device, m, stop),
                        "view" => Commands.ViewFrom(device, m),
                        "order.ask" => Commands.Asked(device, id) is RemoteCommand had ? Ordered(new(had)) : doing ? No("The hub is still on it.") : new { type = "ordered", profileId = ProfileId, id, unknown = true },
                        _ => Ordered(await Commands.OrderFrom(device, m, SavedPrompt, () => Current(device, session) && Paired(device)))
                    };
                }
                catch (OperationCanceledException) { }
                catch (Exception) { say = No("The hub had a problem just then. Look at what it says about this before you try again."); }
                if (order && !doing) session.Doing.TryRemove(id, out _);
                if (say == null) session.Room.Release(); else session.Answers.Writer.TryWrite((say, still, no));
            });
            return true;
        }

        // The hub's own task: an agent that starts on it gets this prompt.
        string SavedPrompt(string task) => store.IdOfUid("tasks", task) is long id ? store.GetTask(id)?.Prompt : null;

        // Every message is checked, whatever it is; the first wrong one ends the session. A type this version doesn't know is ignored.
        async Task Take(SyncSocket ws, SyncFlow flow, string device, Session session, JsonElement message, CancellationToken stop, CancellationToken receiving)
        {
            CheckProfile(message);
            if (flow.Take(message))
            {
                if (Util.Str(message, "type") is "changes" or "snapshot.end" or "synced") SayChanged();
                return;
            }
            if (TakeChats(flow, device, session, message)) return;
            if (session.Peers && await Asked(device, session, message, stop, receiving)) return;
            if (Commands.Take(device, session.Link, message, run => Write(device, session, new[] { IdOf(device) }, run))) return;
            switch (Util.Str(message, "type"))
            {
                case "block":
                    if (Block(device, session, message) is SyncKeyBlock b) await ws.Send(new { type = "block", profileId = ProfileId, start = b.Start, end = b.End }, stop);
                    break;
                case "command":   // how the hub passes on what the phone asked. No PC may send one
                    var target = Util.Str(message, "target");
                    bool here = target != null && (target == deviceId || store.Computers().Any(x => x.Confirmed && x.DeviceId == target));
                    await ws.Send(new
                    {
                        type = "result", profileId = ProfileId, id = Util.Str(message, "id"), state = "Refused", code = here ? "UNKNOWN_COMMAND" : SyncCode.NoTarget,
                        message = here ? "PCs can't send commands through the hub." : SyncRules.Say(SyncCode.NoTarget)
                    }, stop);
                    break;
            }
        }
    }
}
