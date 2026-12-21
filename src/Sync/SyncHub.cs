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
    // No records are stored yet: a session only proves who is there. Codes, tokens and content are never logged.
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

        // A "changes" message that passed every check, with the sender's id. Nobody listens in this version.
        public event Action<string, JsonElement> Received;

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
            store.DropUnconfirmed(now() - Unconfirmed);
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

        public void Dispose() => key.Dispose();

        // ---------------- for the person at the hub ----------------
        // Works once, for 10 minutes; an earlier link stops working.
        public string NewLink(string host) => SyncLink.Make(host, Port, kind, ProfileId, key.Fingerprint, code.New());

        // Ends its session at once and forgets its token. The PC's own data isn't touched.
        public bool Remove(string device)
        {
            bool known = store.RemoveComputer(device);
            End(device);
            return known;
        }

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

            store.DropUnconfirmed(now() - Unconfirmed);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var name = Util.OneLine(Util.Str(body, "name"), 40);
            var block = store.AddComputer(pc.DeviceId, string.IsNullOrEmpty(name) ? "PC" : name, Hash(token), Util.Num(body, "highest"), now());
            End(pc.DeviceId);   // its earlier token is gone
            await c.Response.WriteAsJsonAsync(new
            {
                protocol = Protocol, kind = Profiles.Name(kind), profileId = ProfileId, hubDeviceId = deviceId, token, blockStart = block.Start, blockEnd = block.End
            }, JsonSerializerOptions.Web, c.RequestAborted);
        }

        // Confirming or leaving: the token first, then the same checks as everywhere.
        async Task Known(HttpContext c, bool confirm)
        {
            if (Caller(c) is not SyncComputerRow pc) { await Refuse(c, 401, SyncCode.Unpaired); return; }
            var claims = SyncClaims.From(await Body(c));
            if (Wrong(claims, pc.DeviceId) is string no) { await Refuse(c, 403, no, claims); return; }
            if (confirm) store.ConfirmComputer(pc.DeviceId);
            else Remove(pc.DeviceId);
            await c.Response.WriteAsJsonAsync(new { ok = true }, JsonSerializerOptions.Web, c.RequestAborted);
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

                End(pc.DeviceId);   // a new session of the same PC replaces the old one
                sessions[pc.DeviceId] = session;
                if (Caller(c) == null) throw SyncRules.Refusal(SyncCode.Unpaired);   // removed while it was saying hello
                store.SawComputer(pc.DeviceId, now());
                await ws.Send(new { type = "ready", profileId = ProfileId }, end.Token);
                while (await ws.Receive(end.Token) is JsonElement message) await Take(ws, pc.DeviceId, message, end.Token);
            }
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

        void CheckProfile(JsonElement message)
        {
            if (Util.Str(message, "profileId") != ProfileId) throw SyncRules.OtherProfileInside();
        }

        // Every message is checked, whatever it is; the first wrong one ends the session. A type this version doesn't know is ignored.
        async Task Take(SyncSocket ws, string device, JsonElement message, CancellationToken stop)
        {
            CheckProfile(message);
            switch (Util.Str(message, "type"))
            {
                case "changes":
                    var sender = Guid.ParseExact(device, "N");
                    if (SyncRules.Owners(message).Any(o => o != sender)) throw SyncRules.Refusal(SyncCode.NotOwner);
                    Received?.Invoke(device, message);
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
