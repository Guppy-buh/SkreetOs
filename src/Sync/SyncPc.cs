using System;
using System.Collections.Generic;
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
using System.Threading.Channels;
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
    // UpToDate: the hub has everything. Synced: when it last did. Retry: while Offline, when it tries again by itself (UTC).
    internal sealed record SyncStatus(SyncState State, string Message = null, string Code = null, bool UpToDate = false, DateTime? Synced = null, DateTime? Retry = null);

    // OldHubTold: false when this pairing replaces another and that hub couldn't be reached, so it still has its copies.
    internal sealed record SyncOffer(Profile Kind, string Address, long Projects, long Tasks, long Chats, bool OldHubTold = true);

    // The PC's side of sync (docs/SYNC.md 7.2 to 9): pairs with one hub of its own profile, connects to it again after every start,
    // and checks the hub as strictly as the hub checks the PC. Until a hub has passed, nothing is saved here; without a pairing,
    // nothing here runs. This PC's records go to the hub, and copies of the profile's other computers come back (SyncFlow). So does what its
    // chats are doing, and once the person said yes their messages (SyncChats). What the phone asks of this PC comes the other way, and is only
    // done after another yes (SyncCommands).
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
        public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(1);   // how often it looks for something new to send
        CancellationTokenSource pausing;

        // The chats that are open in the app. Without them neither live state nor messages go anywhere.
        public ILocalChats Local { get; init; }
        public TimeSpan EveryLive { get; init; } = TimeSpan.FromMilliseconds(250);
        SyncChats chats;
        // Messages are on their way right now.
        public bool CopyingChats => chats?.Copying == true;
        // Whether the connected hub is new enough for messages. True while that isn't known.
        public bool HubTakesChats { get; private set; } = true;

        // What carries out what the phone asks. Without it everything is refused. CommandFiles: where files from the phone go, null = the usual place.
        public ICommandHost Host { get; init; }
        public string CommandFiles { get; init; }
        SyncCommands commands;
        readonly SemaphoreSlim allowed = new(0);   // the answer on the card changed
        // The person's yes to that, for the hub this PC is paired with.
        public bool ControlAllowed => store is { ControlReady: true } && store.Control() != null;
        // Whether the connected hub is new enough for it. True while that isn't known.
        public bool HubTakesCommands { get; private set; } = true;

        // The hub and the profile's other PCs, as they're shown here. Whether the connected hub is new enough to show them. True while that isn't known.
        public SyncOthers Others { get; init; } = new();
        public bool HubShowsOthers { get; private set; } = true;

        // readCopy, writeCopy: config.json's copy of the binding.
        public SyncPc(SkreetStore store, Func<Profile?> profile, Func<string> device, ITokenVault vault, Func<SyncBinding> readCopy, Action<SyncBinding> writeCopy) =>
            (this.store, this.profile, this.device, this.vault, this.readCopy, this.writeCopy) = (store, profile, device, vault, readCopy, writeCopy);

        void Set(SyncState state, string message = null, string code = null, DateTime? retry = null)
        {
            Status = new SyncStatus(state, message, code, false, state == SyncState.Off ? null : Status.Synced, retry);
            Changed?.Invoke();
        }

        void Reached(bool all)
        {
            var at = all ? DateTime.UtcNow : Status.Synced;
            if (all) store.SetSynced(at.Value);
            Status = new SyncStatus(SyncState.Connected, null, null, all, at);
            Changed?.Invoke();
        }

        static SyncRefusedException No(string code, string message) => new(code, message);

        // ---------------- what this PC is ----------------
        // Before any connection: this PC knows its profile and id, and the database says the same.
        (Profile Kind, string Device) Self()
        {
            if (profile() is not Profile kind) throw SyncRules.Refusal(SyncCode.ProfileUnset);
            if (store is not { RecordsReady: true }) throw No(SyncCode.NotReady, "SkreetOs's database isn't ready for sync, so this PC can't connect to a hub. " + store?.HeldBack);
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

        // One of a command's files. The hub gives it only to the PC the command is for.
        static async Task<(Stream, IDisposable)> Open(string address, string hubKey, string token, SyncFile file, CancellationToken stop)
        {
            var line = new Line(hubKey);
            var http = new HttpClient(line.Handler) { Timeout = Timeout.InfiniteTimeSpan };   // reading it has its own limit
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(Answer);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{address}/sync/files/{file.Id}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new FileNotFoundException();
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadAsStreamAsync(stop), http);
            }
            catch { http.Dispose(); throw; }
        }

        // A file for a chat of the hub's own, or for a draft: its id there, or why the hub didn't take it.
        static async Task<(string Id, string Problem)> Upload(string address, string hubKey, string token, string chat, string path, CancellationToken stop)
        {
            using var line = new Line(hubKey);
            using var http = new HttpClient(line.Handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 64 * 1024 };   // the hub ends one that stands still
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length > RemoteUploads.MaxFile) return (null, $"{Path.GetFileName(path)} is over 2 GB.");
            var content = new StreamContent(file, 128 * 1024);
            content.Headers.ContentLength = file.Length;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{address}/sync/files?chat={Uri.EscapeDataString(chat ?? "")}&name={Uri.EscapeDataString(Path.GetFileName(path))}") { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, stop);
            try
            {
                var answer = await response.Content.ReadFromJsonAsync<JsonElement>(stop);
                return response.IsSuccessStatusCode && Util.Str(answer, "id") is string id && SkreetStore.IsUid(id) ? (id, null) : (null, Util.OneLine(Util.Str(answer, "problem") ?? "The hub didn't take that file.", 300));
            }
            catch (JsonException) { return (null, "The hub didn't take that file."); }
        }

        // The hub sends a code; the sentence is this PC's own. A hub that calls this PC the wrong profile is the other one.
        static SyncRefusedException Refused(string code, Profile kind, string older) =>
            SyncRules.Refusal(code, kind, code == SyncCode.ProfileMismatch ? Profiles.Other(kind) : kind, older);

        internal static bool Network(Exception ex) => ex is HttpRequestException or WebSocketException or IOException or TimeoutException;

        // ---------------- pairing ----------------
        // Trades the link for a token and saves the pairing as unconfirmed. Throws SyncRefusedException, having changed nothing, when
        // anything is wrong, or a network exception when the hub can't be reached.
        // replace: the person chose Replace hub, so another hub of the same kind is fine. The old pairing and its copies go once the new
        // hub has answered.
        public async Task<SyncOffer> Pair(string text, bool replace = false, CancellationToken stop = default)
        {
            await busy.WaitAsync(stop);
            try
            {
                var (kind, id) = Self();
                var link = SyncLink.Parse(text) ?? throw No(SyncCode.BadLink, "That isn't a whole pairing link. Copy all of it from the hub's terminal.");
                // All of this before anything is sent (docs/SYNC.md 8.1, step 4).
                if (link.Kind != kind) throw SyncRules.Refusal(SyncCode.ProfileMismatch, kind, link.Kind);
                var row = store.Binding();
                bool other = row is { Bound: true } && row.BoundTo != link.ProfileId;
                if (row is { Bound: true } && row.Binding.Kind != Profiles.Name(kind) || other && !replace) throw SyncRules.Refusal(SyncCode.ProfileReplaced, kind, kind);
                if (row is { Paired: true } && !(other && row.Binding.Confirmed)) throw No(SyncCode.AlreadyPaired, "This PC is already paired with a hub. Unpair it first if you want to pair it again.");

                if (row != null) Remember(kind);
                JsonElement answer;
                try
                {
                    answer = await Post(link.Address, link.HubKey, "pair", new
                    {
                        protocol = Protocol, kind = Profiles.Name(kind), profileId = link.ProfileId, deviceId = id,
                        name = Environment.MachineName, code = link.Code, highest = store.HighestToReport(), blocks = store.BlocksInUse()
                    }, null, kind, stop);
                }
                catch (SyncRefusedException ex) when (ex.Code == SyncCode.WrongHub) { throw No(SyncCode.WrongHub, "The computer at that address isn't the hub that made this link. Nothing was sent to it."); }

                var token = Util.Str(answer, "token");
                var hub = Util.Str(answer, "hubDeviceId");
                long from = Util.Num(answer, "blockStart"), to = Util.Num(answer, "blockEnd");
                var binding = new SyncBinding(link.ProfileId, Profiles.Name(kind), hub, link.HubKey, link.Address, false);
                bool saving = false, told = true;
                try
                {
                    CheckHub(answer, kind, link.ProfileId, null);
                    if (token?.Length != 64 || !token.All(char.IsAsciiHexDigit) || !Profiles.IsDeviceId(hub) || hub == id || from < 1 || to <= from || to > int.MaxValue) throw SyncRules.Refusal(SyncCode.Malformed);
                    if (row is { Paired: true })
                    {
                        await Stop();
                        var old = vault.Read();
                        Forget();
                        told = await Leave(row.Binding, old, kind, id);
                    }
                    if (row != null) DeleteCopies(row);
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
                return new SyncOffer(kind, link.Address, projects, tasks, chats, told);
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
                var answer = await Post(b.Address, b.HubKey, "confirm", Claims(kind, id, b.ProfileId), token, kind, stop);
                store.NoteHighestKeys(SyncFlow.KeysOf(answer));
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
                if (store is not { PairingReady: true } || store.Binding() is not { Paired: true, Binding: var b } row) { Set(SyncState.Off); return true; }
                string token = null;
                try { token = vault.Read(); } catch (System.ComponentModel.Win32Exception) { }
                Forget();
                Set(SyncState.Off);
                bool told = profile() is Profile kind && device() is string id && await Leave(b, token, kind, id);
                DeleteCopies(row);
                return told;
            }
            finally { busy.Release(); }
        }

        // The person's answer on the card. It counts for this hub only: Forget drops it with the pairing (ClearBinding). No: whatever the hub has
        // is deleted now, or when it's next connected.
        // others: whether the profile's other PCs may show them too, which is a question of its own for whoever said yes before there was one.
        public async Task CopyChatText(bool on, bool others = false)
        {
            await busy.WaitAsync();
            try
            {
                Self();
                if (store.Binding() is not { Paired: true, Binding.Confirmed: true }) throw SyncRules.Refusal(SyncCode.Unpaired);
                if (!store.SetChatText(on ? ChatTextAnswer.Yes : ChatTextAnswer.Deleting, on && others)) throw No(SyncCode.NotReady, "SkreetOs's database isn't ready for that yet. SkreetOs tries to bring it up to date each time it starts.");
            }
            finally { busy.Release(); }
            Changed?.Invoke();
        }

        // The person's answer to "Allow control from my phone", for this hub only. No: what the phone still had waiting for this PC is cancelled, here
        // at once and on the hub now or when it's next connected.
        public async Task AllowControl(bool on)
        {
            await busy.WaitAsync();
            try
            {
                Self();
                if (store.Binding() is not { Paired: true, Binding.Confirmed: true }) throw SyncRules.Refusal(SyncCode.Unpaired);
                if (!store.SetControl(on)) throw No(SyncCode.NotReady, "SkreetOs's database isn't ready for that yet. SkreetOs tries to bring it up to date each time it starts.");
                if (!on) commands?.Withdraw();
            }
            finally { busy.Release(); }
            allowed.Release();
            Changed?.Invoke();
        }

        // SkreetOs is closing: what's queued for a chat here isn't over, and comes again after the next start.
        public void Closing() => commands?.Close();

        void Forget()
        {
            vault.Delete();
            writeCopy(store.ClearBinding());
            store.StopTracking();
            commands?.Withdraw();
            Others.Clear();
        }

        // The copies of other computers' records. Throws when they're still there.
        void DeleteCopies(SyncBindingRow row)
        {
            var file = SyncReplica.FileFor(store);
            if (SyncRules.Kind(row.Binding.Kind) is not Profile kind || !File.Exists(file)) return;
            Remember(kind);
            SyncReplica.Delete(file, kind, row.Binding.ProfileId);
        }

        // The copies show which task numbers the other computers have. A new hub hears it from the first PC that comes, before it gives out any.
        void Remember(Profile kind)
        {
            var file = SyncReplica.FileFor(store);
            if (File.Exists(file)) store.NoteKnown(SyncReplica.HighestNumber(file, kind));
        }

        // For when SkreetOs was closed in the middle of unpairing.
        async Task CleanUp()
        {
            await busy.WaitAsync();
            try
            {
                if (store.Binding() is not { Paired: false } row) return;
                if (store.Tracking) store.StopTracking();
                DeleteCopies(row);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or SyncRefusedException) { }   // tried again at the next start
            finally { busy.Release(); }
        }

        // Tells the hub. When it can't be reached, the token hash it still has opens nothing: the token is gone.
        async Task<bool> Leave(SyncBinding b, string token, Profile kind, string id)
        {
            if (token == null) return false;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await Post(b.Address, b.HubKey, "unpair", Claims(kind, id, b.ProfileId), token, kind, limit.Token); return true; }
            catch (SyncRefusedException ex) when (ex.Code == SyncCode.Unpaired) { return true; }   // removed there already, with its copies
            catch (Exception ex) when (Network(ex) || ex is SyncRefusedException or OperationCanceledException or FormatException) { return false; }
        }

        // ---------------- connecting ----------------
        // At the app's start, after pairing, and for "Try again". Does nothing without a pairing. One that was never confirmed ends here.
        public void Start()
        {
            if (store is not { PairingReady: true } || store.Binding() is not SyncBindingRow row) return;
            if (!row.Paired) { _ = Task.Run(CleanUp); return; }
            if (!row.Binding.Confirmed) { _ = Task.Run(Unpair); return; }
            Others.Open(row.Binding.HubDeviceId, row.Binding.ProfileId, row.Synced);
            Status = new SyncStatus(SyncState.Connecting, null, null, false, row.Synced);   // an earlier refusal is no answer to this try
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

        // The network changed, Windows woke up, or the person chose Try now: no need to wait for the next try, and the waits start
        // short again, since what kept the hub away (sleep, no network) is likely over.
        public void Hurry()
        {
            try { pausing?.Cancel(); } catch (ObjectDisposedException) { }
        }

        // What this PC measures about usage (UsageReport.ForPhone, the same as its own GET /api/usage), for the hub's Usage tab. It goes as the usage
        // record (docs/SYNC.md 4.1), and only when its numbers changed or its time is SyncUsage.Refresh newer, so a scan with nothing new adds no change.
        // Does nothing without a confirmed pairing. On any thread; a busy database just waits for the next scan.
        public bool SharesUsage
        {
            get
            {
                try { return store is { RecordsReady: true } && store.Binding() is { Binding.Confirmed: true }; }
                catch (Exception ex) when (ex is InvalidOperationException or IOException) { return false; }
            }
        }

        public void ShareUsage(RemoteUsage usage)
        {
            if (usage == null || !SharesUsage || device() is not string id || !SkreetStore.IsUid(id)) return;
            try
            {
                var now = SyncUsage.From(usage);
                if (now.SameAs(store.Usage())) return;
                store.SaveUsage(id, JsonSerializer.Serialize(now, JsonSerializerOptions.Web));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
        }

        SyncOwner own;

        SyncOwner Prepare(string id)
        {
            own ??= new SyncOwner(store, Guid.ParseExact(id, "N"));
            own.Prepare(SyncOwner.Describe(Version, store.Binding()?.Block));
            return own;
        }

        async Task Run(CancellationToken stop)
        {
            int wait = 1;
            bool listing = false;
            DateTime? Next() => DateTime.UtcNow.AddSeconds(wait);
            if (store.Binding() is { Binding: { Confirmed: true } b } && profile() is Profile p && SyncRules.Kind(b.Kind) == p) Others.Load(SyncReplica.FileFor(store), p, b.ProfileId);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    Set(SyncState.Connecting);
                    // Changes are listed from here on, also while the hub can't be reached. A pairing from before records gets this too.
                    if (!listing) { Prepare(Pairing().Device); listing = true; }
                    await Session(() => wait = 1, stop);
                    Set(SyncState.Offline, "The connection to the hub ended.", retry: Next());
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                // Only network trouble is tried again by itself. A refusal stays until the person does something about it.
                catch (SyncRefusedException ex) { Log(ex.Code); Set(SyncState.Stopped, ex.Message, ex.Code); return; }
                catch (ObjectDisposedException) { return; }   // SkreetOs is closing
                catch (SyncTroubleException ex) { Set(SyncState.Offline, ex.Message, retry: Next()); }
                catch (InvalidOperationException) { Set(SyncState.Offline, "SkreetOs's own database was busy.", retry: Next()); }
                // Why, from the kind of failure only: an exception's own text isn't shown (SyncReach).
                catch (Exception ex) when (Network(ex)) { Set(SyncState.Offline, SyncReach.Why(ex, Address(), Status.State == SyncState.Connected), retry: Next()); }
                catch (Exception ex) { Set(SyncState.Stopped, "Sync turned itself off after a problem: " + Shown(ex), SyncCode.NotReady); return; }
                bool hurried = false;
                using (pausing = CancellationTokenSource.CreateLinkedTokenSource(stop))
                    try { await Pause(wait, pausing.Token); }
                    catch (OperationCanceledException) { if (stop.IsCancellationRequested) return; hurried = true; }
                wait = hurried ? 1 : Math.Min(wait * 2, 60);
            }
        }

        // An unexpected exception's text, masked as anything that leaves the app would be (docs/SYNC.md 4.5): it's shown on screen.
        static string Shown(Exception ex)
        {
            try { return SecretFilter.MaskAll(Util.OneLine(ex.Message, 300)); }
            catch (Exception) { return ex.GetType().Name; }
        }

        string Address()
        {
            try { return store.Binding()?.Binding?.Address; }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { return null; }
        }

        async Task Session(Action connected, CancellationToken stop)
        {
            var (kind, id, hub, token) = Pairing();
            using var copies = SyncReplica.Open(SyncReplica.FileFor(store), kind, hub.ProfileId);   // refuses another profile's before anything is sent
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
                bool records = SyncRules.HasRecords(Util.Str(welcome, "protocol"));
                HubTakesChats = SyncRules.HasChats(Util.Str(welcome, "protocol"));
                HubTakesCommands = SyncRules.HasCommands(Util.Str(welcome, "protocol"));
                HubShowsOthers = SyncRules.HasPeers(Util.Str(welcome, "protocol")) && SyncRules.HasPeers(Protocol);
                Set(SyncState.Connected, records ? null : "The hub has an older version that doesn't take copies yet, so nothing is copied until it's updated.");
                own.LookUpRepos(stop);
                if (!records) connected();   // otherwise only once everything is there: trouble with the records mustn't be tried again every second

                Guid me = Guid.ParseExact(id, "N");
                // Whose records the hub may send: its own, and those of the PCs it lists. Never this PC's.
                var from = new HashSet<Guid> { Guid.ParseExact(hub.HubDeviceId, "N") };
                SyncKeyBlock asked = null;
                async Task Numbers(bool always)
                {
                    var block = store.Binding()?.Block;
                    bool low = block != null && store.NeedsBlock();
                    if (block == null || !always && (!low || block == asked)) return;
                    if (low) asked = block;
                    await ws.Send(new { type = "block", profileId = hub.ProfileId, start = block.Start, end = block.End, low, blocks = store.BlocksInUse() }, stop);
                }
                var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);   // a first round of records
                SyncChats.Session talk = null;
                var flow = new SyncFlow(hub.ProfileId, copies, (m, order) => ws.Send(m, stop, order))
                {
                    Own = records ? Prepare(id) : null, Every = Every, KeysSeen = store.NoteHighestKeys, AfterOwn = () => Numbers(false),
                    UpToDate = all => { if (all) { copied.TrySetResult(); if (talk == null) connected(); } Reached(all); },
                    Listed = list => { from = list.Where(o => o != me).ToHashSet(); Remember(kind); copies.KeepOnly(from); Others.Copied(from); },
                    Writing = (owners, write) => { if (owners.Any(o => !from.Contains(o))) throw SyncRules.Refusal(SyncCode.NotOwner); write(); }
                };
                if (records && HubTakesChats && Local != null && store.ChatTextReady)
                {
                    if (chats == null) (chats = new SyncChats(store, Local) { EveryLive = EveryLive, EveryText = Every / 2 }).Changed += () => Changed?.Invoke();
                    talk = chats.Begin(hub.ProfileId, me, (m, order, still) => ws.Send(m, stop, order, still),
                        () => { if (copied.Task.IsCompleted) connected(); });   // the same for trouble with chat messages
                }
                // Made once: what waits here outlives the connection.
                if (HubTakesCommands && commands == null && store.ControlReady) commands = new SyncCommands(store, Host, id, store.Control, CommandFiles);
                var results = Channel.CreateUnbounded<object>();
                void Ended(string command, CommandEnd how) => results.Writer.TryWrite(new { type = "result", profileId = hub.ProfileId, id = command, state = how.State.ToString(), message = how.Message });
                bool TakeCommand(JsonElement m, CancellationToken end)
                {
                    switch (Util.Str(m, "type"))
                    {
                        case "command":
                            if (commands != null) commands.Take(m, new CommandLine((f, s) => Open(hub.Address, hub.HubKey, token, f, s), end));
                            else Ended(Util.Str(m, "id"), CommandEnd.Refused(SyncCommands.NotAllowed));
                            return true;
                        case "view":
                            if (commands == null) results.Writer.TryWrite(new { type = "view.result", profileId = hub.ProfileId, id = Util.Str(m, "id"), problem = SyncCommands.NotAllowed });
                            else _ = Task.Run(() => results.Writer.TryWrite(commands.View(hub.ProfileId, m)), end);
                            return true;
                        default: return false;
                    }
                }
                // Whether this PC does what the phone asks: said first, and again when the person changes it.
                async Task Control(CancellationToken end)
                {
                    for (string told = "-"; ;)
                    {
                        var yes = Host == null ? null : store.Control();
                        if (yes != told) await ws.Send(new { type = "control", profileId = hub.ProfileId, on = yes != null, grant = yes }, stop, SyncOrder.Command);
                        told = yes;
                        await allowed.WaitAsync(end);
                    }
                }
                async Task Results(CancellationToken end) { await foreach (var r in results.Reader.ReadAllAsync(end)) await ws.Send(r, stop, SyncOrder.Command); }
                async Task Receive(CancellationToken end)
                {
                    while (Heard(await ws.Receive(end), kind) is JsonElement message)
                    {
                        if (Util.Str(message, "profileId") != hub.ProfileId) throw SyncRules.OtherProfileInside();
                        if (flow.Take(message)) { if (Util.Str(message, "type") is "changes" or "snapshot.end" or "synced") Others.Copied(); continue; }
                        if (talk?.Take(message) == true || HubShowsOthers && Others.Take(message, id) || TakeCommand(message, end)) continue;
                        if (Util.Str(message, "type") == "problem") throw new SyncTroubleException("The hub couldn't save or read its copy. Its disk may be full.");
                        if (Util.Str(message, "type") == "block") { TakeBlock(message); Prepare(id); }   // the others see the new one in this PC's record
                    }
                }
                async Task Records(CancellationToken end) { await Numbers(true); await flow.Run(end); }
                var parts = new List<Func<CancellationToken, Task>> { Receive };
                if (records) parts.Add(Records);
                if (talk != null) parts.AddRange(new Func<CancellationToken, Task>[] { talk.Live, end => talk.Text(copied.Task, end) });
                if (HubTakesCommands) parts.AddRange(new Func<CancellationToken, Task>[] { Control, Results });
                if (commands != null) commands.Ended += Ended;   // before the first one can arrive
                using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var others = new SyncOthers.Line((m, order) => ws.Send(m, over.Token, order), (chat, path, s) => Upload(hub.Address, hub.HubKey, token, chat, path, s), HubShowsOthers, over.Token);
                Others.Begin(copies, others);
                try { await SyncFlow.Session(stop, parts.ToArray()); }
                finally
                {
                    over.Cancel();
                    Others.Ended(others);
                    if (commands != null) commands.Ended -= Ended;
                }
            }
            finally { await ws.Close(); }
        }

        void TakeBlock(JsonElement m)
        {
            long start = Util.Num(m, "start"), end = Util.Num(m, "end");
            if (start < 1 || end <= start || end > int.MaxValue) throw SyncRules.Refusal(SyncCode.Malformed);
            store.SaveBlock(new SyncKeyBlock((int)start, (int)end));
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
