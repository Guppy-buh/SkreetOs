using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // Where the PC keeps its token for the hub: Windows Credential Manager (CredentialVault.cs), memory in tests.
    internal interface ITokenVault
    {
        string Read();   // null when there is none
        void Save(string token);
        void Delete();   // also fine when there is none
    }

    internal enum SyncState { Off, Unconfirmed, Connecting, Connected, Offline, Stopped }

    // Code: why it stopped (SyncCode), else null.
    internal sealed record SyncStatus(SyncState State, string Message = null, string Code = null);

    internal sealed record SyncOffer(Profile Kind, string Address, long Projects, long Tasks, long Chats);

    // The PC's side of sync (docs/SYNC.md 7.2 to 9): pairs with one hub of its own profile, connects to it again after every start,
    // and checks the hub as strictly as the hub checks the PC. Until a hub has passed, nothing is saved here; without a pairing,
    // nothing here runs. No records are sent yet.
    internal sealed class SyncPc
    {
        static readonly TimeSpan Answer = TimeSpan.FromSeconds(15);

        readonly SkreetStore store;
        readonly Func<Profile?> profile;
        readonly Func<string> device;
        readonly ITokenVault vault;
        readonly Func<SyncBinding> readCopy;
        readonly Action<SyncBinding> writeCopy;
        readonly SemaphoreSlim busy = new(1, 1);
        CancellationTokenSource running;
        Task loop = Task.CompletedTask;

        public string Protocol { get; init; } = SyncRules.Protocol;   // tests try others
        public string Version { get; init; } = "";
        public Func<int, CancellationToken, Task> Pause { get; init; } =   // seconds before the next try, plus a random part
            (seconds, stop) => Task.Delay(TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble()), stop);
        public SyncStatus Status { get; private set; } = new(SyncState.Off);
        public event Action Changed;   // on any thread
        // A "changes" message that passed every check. Nobody listens in this version.
        public event Action<JsonElement> Received;

        // readCopy, writeCopy: config.json's copy of the binding.
        public SyncPc(SkreetStore store, Func<Profile?> profile, Func<string> device, ITokenVault vault, Func<SyncBinding> readCopy, Action<SyncBinding> writeCopy) =>
            (this.store, this.profile, this.device, this.vault, this.readCopy, this.writeCopy) = (store, profile, device, vault, readCopy, writeCopy);

        void Set(SyncState state, string message = null, string code = null)
        {
            Status = new SyncStatus(state, message, code);
            Changed?.Invoke();
        }

        static SyncRefusedException No(string code, string message) => new(code, message);

        // ---------------- what this PC is ----------------
        // Before any connection: this PC knows its profile and id, and the database says the same.
        (Profile Kind, string Device) Self()
        {
            if (profile() is not Profile kind) throw SyncRules.Refusal(SyncCode.ProfileUnset);
            if (store is not { PairingReady: true }) throw No(SyncCode.NotReady, "SkreetOs's database isn't ready for sync, so this PC can't connect to a hub. " + store?.HeldBack);
            if (store.StampedFor != kind) throw No(SyncCode.Database, $"SkreetOs's database doesn't belong to {Profiles.Name(kind)}, which is what this PC is set to. Nothing was sent.");
            if (device() is not string id) throw No(SyncCode.NotReady, "SkreetOs couldn't read or write this PC's own id (install-profile.json), so it can't connect to a hub.");
            return (kind, id);
        }

        // The confirmed pairing, once everything written down about it agrees.
        (Profile Kind, string Device, SyncBinding Hub, string Token) Pairing()
        {
            var (kind, id) = Self();
            if (store.Binding() is not { Binding: { Confirmed: true } b }) throw SyncRules.Refusal(SyncCode.Unpaired);
            if (b != readCopy()) throw No(SyncCode.BindingDiffers, "SkreetOs's settings and its database don't agree about which hub this PC is paired with, so it didn't connect. Unpair this PC and pair it again.");
            if (SyncRules.Kind(b.Kind) != kind) throw SyncRules.Refusal(SyncCode.ProfileMismatch, kind, SyncRules.Kind(b.Kind));
            return (kind, id, b, vault.Read() ?? throw No(SyncCode.Unpaired, "This PC's key for the hub isn't in Windows Credential Manager any more. Unpair this PC and pair it again."));
        }

        // ---------------- the wire ----------------
        // Talks only to the holder of that key: anything else is hung up on during TLS, before it has seen a request.
        sealed class Line : IDisposable
        {
            public readonly SocketsHttpHandler Handler;
            public bool WrongKey;

            public Line(string hubKey) => Handler = new SocketsHttpHandler
            {
                UseProxy = false, AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10),
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        bool right = certificate is X509Certificate2 c && HubKey.FingerprintOf(c) == hubKey;
                        WrongKey |= !right;
                        return right;
                    }
                }
            };

            public void Dispose() => Handler.Dispose();
        }

        object Claims(Profile kind, string id, string profileId) => new { protocol = Protocol, kind = Profiles.Name(kind), profileId, deviceId = id };

        // An answer, or the hub's refusal as an exception. Network trouble stays an HttpRequestException or TimeoutException.
        static async Task<JsonElement> Post(string address, string hubKey, string path, object body, string token, Profile kind, CancellationToken stop)
        {
            using var line = new Line(hubKey);
            using var http = new HttpClient(line.Handler) { Timeout = Answer, MaxResponseContentBufferSize = 64 * 1024 };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{address}/sync/{path}") { Content = JsonContent.Create(body, options: JsonSerializerOptions.Web) };
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            try
            {
                using var response = await http.SendAsync(request, stop);
                string Header(string name) => response.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault() : null;
                if (Header(SyncRules.RefusedHeader) is string no) throw Refused(no, kind, Header(SyncRules.OlderHeader));
                if (!response.IsSuccessStatusCode) throw new HttpRequestException("The hub had a problem of its own.");
                var answer = await response.Content.ReadFromJsonAsync<JsonElement>(stop);
                return answer.ValueKind == JsonValueKind.Object ? answer : throw SyncRules.Refusal(SyncCode.Malformed);
            }
            catch (HttpRequestException) when (line.WrongKey) { throw SyncRules.Refusal(SyncCode.WrongHub); }
            catch (JsonException) { throw SyncRules.Refusal(SyncCode.Malformed); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException("The hub didn't answer in time."); }
        }

        // The hub sends a code; the sentence is this PC's own. A hub that calls this PC the wrong profile is the other one.
        static SyncRefusedException Refused(string code, Profile kind, string older) =>
            SyncRules.Refusal(code, kind, code == SyncCode.ProfileMismatch ? Profiles.Other(kind) : kind, older);

        internal static bool Network(Exception ex) => ex is HttpRequestException or WebSocketException or IOException or TimeoutException;

        // ---------------- pairing ----------------
        // Trades the link for a token and saves the pairing as unconfirmed. Throws SyncRefusedException, having changed nothing, when
        // anything is wrong, or a network exception when the hub can't be reached.
        public async Task<SyncOffer> Pair(string text, CancellationToken stop = default)
        {
            await busy.WaitAsync(stop);
            try
            {
                var (kind, id) = Self();
                var link = SyncLink.Parse(text) ?? throw No(SyncCode.BadLink, "That isn't a whole pairing link. Copy all of it from the hub's terminal.");
                // All of this before anything is sent (docs/SYNC.md 8.1, step 4).
                if (link.Kind != kind) throw SyncRules.Refusal(SyncCode.ProfileMismatch, kind, link.Kind);
                var row = store.Binding();
                if (row is { Bound: true } && (row.Binding.Kind != Profiles.Name(kind) || row.Binding.ProfileId != link.ProfileId)) throw SyncRules.Refusal(SyncCode.ProfileReplaced, kind, kind);
                if (row is { Paired: true }) throw No(SyncCode.AlreadyPaired, "This PC is already paired with a hub. Unpair it first if you want to pair it again.");

                JsonElement answer;
                try
                {
                    answer = await Post(link.Address, link.HubKey, "pair", new
                    {
                        protocol = Protocol, kind = Profiles.Name(kind), profileId = link.ProfileId, deviceId = id,
                        name = Environment.MachineName, code = link.Code, highest = store.HighestTaskNumber()
                    }, null, kind, stop);
                }
                catch (SyncRefusedException ex) when (ex.Code == SyncCode.WrongHub) { throw No(SyncCode.WrongHub, "The computer at that address isn't the hub that made this link. Nothing was sent to it."); }

                var token = Util.Str(answer, "token");
                var hub = Util.Str(answer, "hubDeviceId");
                long from = Util.Num(answer, "blockStart"), to = Util.Num(answer, "blockEnd");
                var binding = new SyncBinding(link.ProfileId, Profiles.Name(kind), hub, link.HubKey, link.Address, false);
                bool saving = false;
                try
                {
                    CheckHub(answer, kind, link.ProfileId, null);
                    if (token?.Length != 64 || !token.All(char.IsAsciiHexDigit) || !Profiles.IsDeviceId(hub) || hub == id || from < 1 || to <= from || to > int.MaxValue) throw SyncRules.Refusal(SyncCode.Malformed);
                    saving = true;
                    vault.Save(token);
                    store.SaveBinding(binding, new SyncKeyBlock((int)from, (int)to));
                    writeCopy(binding);
                }
                catch
                {
                    try { if (saving) Forget(); }
                    finally { await Leave(binding, token, kind, id); }
                    throw;
                }
                Set(SyncState.Unconfirmed);
                var (projects, tasks, chats) = store.SyncCounts();
                return new SyncOffer(kind, link.Address, projects, tasks, chats);
            }
            catch (SyncRefusedException ex) { Log(ex.Code); throw; }
            finally { busy.Release(); }
        }

        // The person said yes: the hub first, so this PC never counts on a pairing the hub doesn't have. Then it connects.
        public async Task Confirm(CancellationToken stop = default)
        {
            await busy.WaitAsync(stop);
            try
            {
                var (kind, id) = Self();
                if (store.Binding() is not { Paired: true, Binding: { Confirmed: false } b } row || vault.Read() is not string token) throw SyncRules.Refusal(SyncCode.Unpaired);
                await Post(b.Address, b.HubKey, "confirm", Claims(kind, id, b.ProfileId), token, kind, stop);
                b = b with { Confirmed = true };
                store.SaveBinding(b, row.Block);
                writeCopy(b);
            }
            catch (SyncRefusedException ex) { Log(ex.Code); throw; }
            finally { busy.Release(); }
            Start();
        }

        // Cancels an unconfirmed pairing, or ends a confirmed one; works without the hub. This PC's tasks and chats aren't touched, and
        // once bound it stays bound to its profile's hub. True when the hub knows too.
        public async Task<bool> Unpair()
        {
            await Stop();
            await busy.WaitAsync();
            try
            {
                if (store is not { PairingReady: true } || store.Binding() is not { Paired: true, Binding: var b }) { Set(SyncState.Off); return true; }
                string token = null;
                try { token = vault.Read(); } catch (System.ComponentModel.Win32Exception) { }
                Forget();
                Set(SyncState.Off);
                return profile() is Profile kind && device() is string id && await Leave(b, token, kind, id);
            }
            finally { busy.Release(); }
        }

        void Forget()
        {
            vault.Delete();
            writeCopy(store.ClearBinding());
        }

        // Tells the hub. When it can't be reached, the token hash it still has opens nothing: the token is gone.
        async Task<bool> Leave(SyncBinding b, string token, Profile kind, string id)
        {
            if (token == null) return false;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await Post(b.Address, b.HubKey, "unpair", Claims(kind, id, b.ProfileId), token, kind, limit.Token); return true; }
            catch (Exception ex) when (Network(ex) || ex is SyncRefusedException or OperationCanceledException or FormatException) { return false; }
        }

        // ---------------- connecting ----------------
        // At the app's start, after pairing, and for "Try again". Does nothing without a pairing. One that was never confirmed ends here.
        public void Start()
        {
            if (store is not { PairingReady: true } || store.Binding() is not { Paired: true } row) return;
            if (!row.Binding.Confirmed) { _ = Task.Run(Unpair); return; }
            running?.Cancel();
            var stop = running = new CancellationTokenSource();
            var before = loop;
            loop = Task.Run(async () => { await before; await Run(stop.Token); });
        }

        public async Task Stop()
        {
            running?.Cancel();
            await loop;
        }

        async Task Run(CancellationToken stop)
        {
            int wait = 1;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    Set(SyncState.Connecting);
                    await Session(() => wait = 1, stop);
                    Set(SyncState.Offline, "The connection to the hub ended.");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                // Only network trouble is tried again by itself. A refusal stays until the person does something about it.
                catch (SyncRefusedException ex) { Log(ex.Code); Set(SyncState.Stopped, ex.Message, ex.Code); return; }
                catch (Exception ex) when (Network(ex)) { Set(SyncState.Offline, "The hub can't be reached right now."); }
                catch (Exception ex) { Set(SyncState.Stopped, "Sync turned itself off after a problem: " + ex.Message, SyncCode.NotReady); return; }
                try { await Pause(wait, stop); } catch (OperationCanceledException) { return; }
                wait = Math.Min(wait * 2, 60);
            }
        }

        async Task Session(Action connected, CancellationToken stop)
        {
            var (kind, id, hub, token) = Pairing();
            using var line = new Line(hub.HubKey);
            var web = new ClientWebSocket();
            using var ws = new SyncSocket(web);
            web.Options.CollectHttpResponseDetails = true;
            web.Options.KeepAliveInterval = SyncRules.Ping;
            web.Options.KeepAliveTimeout = SyncRules.Silence;
            web.Options.SetRequestHeader("Authorization", "Bearer " + token);
            using var invoker = new HttpMessageInvoker(line.Handler, disposeHandler: false);
            string Header(string name) => web.HttpResponseHeaders?.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                limit.CancelAfter(Answer);
                try { await web.ConnectAsync(new Uri($"wss://{hub.Address}/sync/session"), invoker, limit.Token); }
                catch (WebSocketException) when (line.WrongKey) { throw SyncRules.Refusal(SyncCode.WrongHub); }
                catch (WebSocketException) when (Header(SyncRules.RefusedHeader) is string) { throw Refused(Header(SyncRules.RefusedHeader), kind, Header(SyncRules.OlderHeader)); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException("The hub didn't answer in time."); }
            }
            try
            {
                await ws.Send(new { type = "hello", protocol = Protocol, kind = Profiles.Name(kind), profileId = hub.ProfileId, deviceId = id, app = Version }, stop);
                if (Heard(await ws.Receive(Answer, stop), kind) is not JsonElement welcome) return;
                if (Util.Str(welcome, "type") != "welcome") throw SyncRules.Refusal(SyncCode.Malformed);
                CheckHub(welcome, kind, hub.ProfileId, hub.HubDeviceId);
                await ws.Send(new { type = "ready", profileId = hub.ProfileId }, stop);
                if (Heard(await ws.Receive(Answer, stop), kind) is not JsonElement ready) return;
                if (Util.Str(ready, "profileId") != hub.ProfileId) throw SyncRules.OtherProfileInside();
                if (Util.Str(ready, "type") != "ready") throw SyncRules.Refusal(SyncCode.Malformed);
                connected();
                Set(SyncState.Connected);
                var owner = Guid.ParseExact(hub.HubDeviceId, "N");
                while (Heard(await ws.Receive(stop), kind) is JsonElement message)
                {
                    if (Util.Str(message, "profileId") != hub.ProfileId) throw SyncRules.OtherProfileInside();
                    if (Util.Str(message, "type") != "changes") continue;
                    // The hub's own records only, for now: it doesn't list the profile's other PCs yet. Never this PC's own.
                    if (SyncRules.Owners(message).Any(o => o != owner)) throw SyncRules.Refusal(SyncCode.NotOwner);
                    Received?.Invoke(message);
                }
            }
            finally { await ws.Close(); }
        }

        static JsonElement? Heard(JsonElement? message, Profile kind) =>
            message is JsonElement m && Util.Str(m, "type") == "refused" ? throw Refused(Util.Str(m, "code"), kind, Util.Str(m, "older")) : message;

        // The PC's checks of the hub are the hub's checks of the PC. hubDevice: null while pairing, when it isn't known yet.
        void CheckHub(JsonElement answer, Profile kind, string profileId, string hubDevice)
        {
            var older = SyncRules.Older(Util.Str(answer, "protocol"), Protocol);
            if (older != null) throw SyncRules.Refusal(SyncCode.Version, kind, kind, older);
            if (SyncRules.Kind(Util.Str(answer, "kind")) is not Profile hub) throw SyncRules.Refusal(SyncCode.HubProfileUnset);
            if (hub != kind) throw SyncRules.Refusal(SyncCode.ProfileMismatch, kind, hub);
            if (Util.Str(answer, "profileId") != profileId || hubDevice != null && Util.Str(answer, "hubDeviceId") != hubDevice) throw SyncRules.Refusal(SyncCode.ProfileReplaced, kind, hub);
        }

        // Time and code only. The hub logs the id.
        void Log(string code)
        {
            if (store == null) return;
            try { store.Event("sync.refused", data: code); }
            catch (InvalidOperationException) { }
        }
    }
}
