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
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
    // Each PC's records are kept as a copy (SyncReplica) and passed on to the profile's other PCs; the hub's own go to all of them
    // (SyncFlow). Codes, tokens and content are never logged.
    internal sealed class SyncHub : IDisposable
    {
        static readonly TimeSpan Unconfirmed = TimeSpan.FromHours(1), FirstWords = TimeSpan.FromSeconds(10);
        const string FunnelHeader = "Tailscale-Funnel-Request";

        sealed class Session
        {
            public readonly string Id = SkreetStore.NewUid();
            public CancellationTokenSource End;
        }

        readonly SkreetStore store;
        readonly Profile kind;
        readonly string deviceId, version;
        readonly Func<DateTime> now;
        readonly OneTimeCode code;
        readonly HubKey key;
        readonly SyncReplica copies;
        readonly SyncOwner own;
        readonly object keeping = new();    // held while a copy is written, or a PC and its copy are removed: a removed PC can't write
        readonly object tracking = new();   // the hub's own list of changes
        readonly ConcurrentDictionary<string, Session> sessions = new();
        readonly Queue<DateTime> logged = new();
        CancellationTokenSource stopping;
        WebApplication app;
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
            if (!store.PairingReady) throw new IOException("The hub's database isn't ready for sync. " + store.HeldBack);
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
            Port = port != 0 ? port : new Uri(next.Urls.First().Replace("[::]", "localhost")).Port;
        }

        public async Task StopAsync()
        {
            code.Cancel();
            if (app == null) return;
            var old = app;
            app = null;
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
            lock (keeping) copies.Remove(IdOf(device));
            Track(false);
            return known;
        }

        // The same while PCs can't connect.
        public static bool Remove(SkreetStore store, string device)
        {
            bool known = store.RemoveComputer(device);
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
                    case "GET /sync/session": await Connect(c); break;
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

        // ---------------- a session ----------------
        async Task Connect(HttpContext c)
        {
            if (Caller(c) is not { Confirmed: true } pc) { await Refuse(c, 401, SyncCode.Unpaired); return; }
            if (!c.WebSockets.IsWebSocketRequest) { c.Response.StatusCode = 400; return; }
            using var end = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, c.RequestAborted);
            using var ws = new SyncSocket(await c.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = SyncRules.Ping, KeepAliveTimeout = SyncRules.Silence }));
            var claims = new SyncClaims(null, null, null, null);
            var session = new Session { End = end };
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
                store.SawComputer(pc.DeviceId, now());
                await ws.Send(new { type = "ready", profileId = ProfileId }, end.Token);
                await Task.Run(() => Track(true));
                own.LookUpRepos(stopping.Token);
                var flow = Flow(pc.DeviceId, session, m => ws.Send(m, end.Token));
                await SyncFlow.Session(async stop =>
                {
                    while (await ws.Receive(stop) is JsonElement message) await Take(ws, flow, pc.DeviceId, session, message, end.Token);
                }, async stop =>
                {
                    try { await flow.Run(stop); }
                    catch (SyncTroubleException) { await Trouble(ws, end.Token); throw; }   // before the other half stops, which hangs up
                }, end.Token);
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
                sessions.TryRemove(new KeyValuePair<string, Session>(pc.DeviceId, session));
                await ws.Close();
            }
        }

        // The hub couldn't save or read something. The PC says so and tries again.
        Task Trouble(SyncSocket ws, CancellationToken stop) => ws.Send(new { type = "problem", profileId = ProfileId }, stop);

        SyncFlow Flow(string device, Session session, Func<object, Task> send) => new(ProfileId, copies, send)
        {
            Own = own, Now = now, Every = Every,
            Keys = () => TakenNumbers(device),
            AfterOwn = () => { if (store.Hub().Block != told) Track(true); return Task.CompletedTask; },   // it went on in another block
            Relayed = () => store.Computers().Where(c => c.Confirmed && c.DeviceId != device).Select(c => copies.Source(IdOf(c.DeviceId))).ToList(),
            // Only its own records, and only while it's paired.
            Writing = (owners, write) =>
            {
                if (owners.Any(o => o != IdOf(device))) throw SyncRules.Refusal(SyncCode.NotOwner);
                lock (keeping)
                {
                    if (!Current(device, session)) throw new OperationCanceledException();
                    if (!Paired(device)) throw SyncRules.Refusal(SyncCode.Unpaired);
                    write();
                }
            }
        };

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

        // Every message is checked, whatever it is; the first wrong one ends the session. A type this version doesn't know is ignored.
        async Task Take(SyncSocket ws, SyncFlow flow, string device, Session session, JsonElement message, CancellationToken stop)
        {
            CheckProfile(message);
            if (flow.Take(message)) return;
            switch (Util.Str(message, "type"))
            {
                case "block":
                    if (Block(device, session, message) is SyncKeyBlock b) await ws.Send(new { type = "block", profileId = ProfileId, start = b.Start, end = b.End }, stop);
                    break;
                case "command":   // none can be carried out yet
                    var target = Util.Str(message, "target");
                    bool here = target != null && (target == deviceId || store.Computers().Any(x => x.Confirmed && x.DeviceId == target));
                    await ws.Send(new
                    {
                        type = "result", profileId = ProfileId, id = Util.Str(message, "id"), state = "Refused", code = here ? "UNKNOWN_COMMAND" : SyncCode.NoTarget,
                        message = here ? "This version of SkreetOs can't do that through the hub yet." : SyncRules.Say(SyncCode.NoTarget)
                    }, stop);
                    break;
            }
        }
    }
}
