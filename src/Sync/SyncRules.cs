using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // Why the hub or the PC refused (docs/SYNC.md 9). The codes travel; each side makes the sentence itself.
    internal static class SyncCode
    {
        public const string HubProfileUnset = "HUB_PROFILE_UNSET", NotAllowed = "NOT_ALLOWED", Unpaired = "UNPAIRED", Version = "VERSION",
            ProfileUnset = "PROFILE_UNSET", ProfileMismatch = "PROFILE_MISMATCH", ProfileReplaced = "PROFILE_REPLACED", DeviceMismatch = "DEVICE_MISMATCH",
            NotOwner = "NOT_OWNER", NoTarget = "NO_TARGET", PairingCode = "PAIRING_CODE", Malformed = "MALFORMED",
            // Only ever on the PC, before anything is sent:
            BadLink = "BAD_LINK", WrongHub = "WRONG_HUB", NotReady = "NOT_READY", AlreadyPaired = "ALREADY_PAIRED", BindingDiffers = "BINDING_DIFFERS",
            Database = "DATABASE";
    }

    // A refusal is final until the person acts: nothing retries it. The message is meant for them and holds no private data.
    internal sealed class SyncRefusedException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    // What the PC says about itself in every request, as it arrived: anything missing or of another type is null.
    internal sealed record SyncClaims(string Protocol, string Kind, string ProfileId, string DeviceId)
    {
        public static SyncClaims From(JsonElement e) => new(Util.Str(e, "protocol"), Util.Str(e, "kind"), Util.Str(e, "profileId"), Util.Str(e, "deviceId"));
    }

    internal static class SyncRules
    {
        public const string Protocol = "1.4";   // 1.1: records. 1.2: live state and chat text. 1.3: commands. 1.4: the hub and other PCs on a PC
        public const int MaxMessage = 1024 * 1024;
        public const string RefusedHeader = "X-SkreetOs-Refused", OlderHeader = "X-SkreetOs-Older";
        public static readonly TimeSpan Ping = TimeSpan.FromSeconds(15), Silence = TimeSpan.FromSeconds(30);   // 45 seconds in all

        // Exactly "Personal" or "Work". Anything else, also in other letter case, is no profile; it never becomes a default.
        public static Profile? Kind(string text) => text switch { "Personal" => Profile.Personal, "Work" => Profile.Work, _ => null };

        static int Major(string protocol) => protocol != null && Regex.Match(protocol, @"\A([1-9]\d{0,3})\.\d{1,4}\z") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;

        // The hub speaks its own major version and the one before. Null = they understand each other, else which side is older.
        public static string Older(string hub, string pc)
        {
            int h = Major(hub), p = Major(pc);
            return p > 0 && (p == h || p == h - 1) ? null : h > p ? "pc" : "hub";
        }

        // Whether that side takes and sends records. 1.0 only knew pairing.
        public static bool HasRecords(string protocol) => Major(protocol) > 1 || Major(protocol) == 1 && protocol != "1.0";

        // Whether that side takes live state and chat text.
        public static bool HasChats(string protocol) => HasRecords(protocol) && protocol != "1.1";

        // Whether that side knows commands: a PC that says whether it allows them, and a hub that passes them on.
        public static bool HasCommands(string protocol) => HasChats(protocol) && protocol != "1.2";

        // Whether that side knows peers: a hub that passes on what the profile's other computers are doing and takes orders for its own things,
        // and a PC that shows them.
        public static bool HasPeers(string protocol) => HasCommands(protocol) && protocol != "1.3";

        // Checks 4 to 7 of section 9, in that order. Null when all are fine.
        public static string Check(SyncClaims pc, string protocol, Profile hub, string profileId)
        {
            if (Older(protocol, pc.Protocol) != null) return SyncCode.Version;
            if (string.IsNullOrWhiteSpace(pc.Kind)) return SyncCode.ProfileUnset;
            if (Kind(pc.Kind) != hub) return SyncCode.ProfileMismatch;
            return pc.ProfileId == profileId ? null : SyncCode.ProfileReplaced;
        }

        static string Name(Profile? p) => p is Profile known ? Profiles.Name(known) : "another profile";

        public static string Say(string code, Profile? pc = null, Profile? hub = null, string older = null) => code switch
        {
            SyncCode.HubProfileUnset => "The hub doesn't know which profile it is, so it isn't accepting computers. Set it up on the Steam Machine.",
            SyncCode.NotAllowed => "The hub doesn't accept connections from here.",
            SyncCode.Unpaired => "This PC isn't paired with the hub any more. Pair it again.",
            SyncCode.Version => older == "hub" ? "Update SkreetOs on the hub to sync again." : "Update SkreetOs on this PC to sync again.",
            SyncCode.ProfileUnset => "This PC has no profile yet. Choose Personal or Work first.",
            SyncCode.ProfileMismatch => $"This PC is set to {Name(pc)}, and this is the {Name(hub)} hub. Nothing was synced.",
            SyncCode.ProfileReplaced => $"This is a different {(hub is Profile h ? Profiles.Name(h) + " " : "")}hub from the one this PC was paired with. Nothing was synced.",
            SyncCode.DeviceMismatch => "This PC's identity doesn't match its pairing. Pair it again.",
            SyncCode.NotOwner => "A message held another computer's records, so sync stopped and nothing from it was kept.",
            SyncCode.NoTarget => "That computer isn't part of this hub.",
            SyncCode.PairingCode => "That pairing link is wrong, was already used or has expired. Make a new one on the Steam Machine.",
            SyncCode.WrongHub => "This isn't the hub this PC is paired with. Nothing was sent to it.",
            _ => "The hub and this PC didn't understand each other, so sync stopped."
        };

        public static SyncRefusedException Refusal(string code, Profile? pc = null, Profile? hub = null, string older = null) => new(code, Say(code, pc, hub, older));

        public static SyncRefusedException OtherProfileInside() => new(SyncCode.ProfileMismatch, "A message belonged to another profile, so sync stopped and nothing from it was kept.");

        // "changes": who owns the batch, and each record in it. A missing owner is Guid.Empty, which is nobody's id.
        public static IEnumerable<Guid> Owners(JsonElement changes)
        {
            static Guid Id(JsonElement e) => Guid.TryParse(Util.Str(e, "owner"), out var id) ? id : Guid.Empty;
            yield return Id(changes);
            if (!Util.Has(changes, "records", out var records) || records.ValueKind != JsonValueKind.Array) { yield return Guid.Empty; yield break; }
            foreach (var r in records.EnumerateArray()) yield return r.ValueKind == JsonValueKind.Object ? Id(r) : Guid.Empty;
        }
    }

    // The link `skreetos --pair-pc` prints: the hub's address, its profile, its key's fingerprint and a code that works once.
    // A temporary secret: it's never saved or logged, and ToString leaves it out.
    internal sealed class SyncLink
    {
        const string Scheme = "skreetos-pair";
        public string Address { get; private init; }   // host:port
        public Profile Kind { get; private init; }
        public string ProfileId { get; private init; }
        public string HubKey { get; private init; }
        public string Code { get; private init; }

        public static string Make(string host, int port, Profile kind, string profileId, string hubKey, string code) =>
            $"{Scheme}://{host}:{port}/#kind={Profiles.Name(kind)}&profile={profileId}&key={hubKey}&code={code}";

        // Null unless every part is there exactly once and in its exact form.
        public static SyncLink Parse(string text)
        {
            text = text?.Trim();
            if (text == null || text.Length > 500 || !Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Scheme || uri.Host == "" || uri.Port is < 1 or > 65535 || uri.UserInfo != "" || uri.Query != "" || uri.AbsolutePath is not ("/" or "")) return null;
            var parts = uri.Fragment.TrimStart('#').Split('&').Select(p => p.Split('=', 2)).ToList();
            if (parts.Count != 4 || parts.Any(p => p.Length != 2)) return null;
            string Part(string name) => parts.Where(p => p[0] == name).Select(p => p[1]).FirstOrDefault();
            if (SyncRules.Kind(Part("kind")) is not Profile kind || !SkreetStore.IsUid(Part("profile")) || !IsKey(Part("key")) ||
                Part("code") is not { Length: 9 } code || !code.All(c => c == '-' || char.IsAsciiLetterOrDigit(c))) return null;
            return new SyncLink { Address = uri.Authority, Kind = kind, ProfileId = Part("profile"), HubKey = Part("key"), Code = code };
        }

        public static bool IsKey(string s) => s?.Length == 64 && s.All(char.IsAsciiHexDigitUpper);
        public override string ToString() => $"pairing link for {Address}";
    }

    // What goes first when several messages wait for a busy connection (docs/SYNC.md 7.5).
    internal enum SyncOrder { Command, Live, Records, Text, Snapshot }

    // Lets one through at a time: whoever has the lowest order, and among those whoever came first.
    internal sealed class SyncTurns
    {
        readonly object gate = new();
        readonly LinkedList<TaskCompletionSource>[] waiting = Enum.GetValues<SyncOrder>().Select(_ => new LinkedList<TaskCompletionSource>()).ToArray();
        bool taken;

        public async Task Enter(SyncOrder order, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            var line = waiting[(int)order];
            LinkedListNode<TaskCompletionSource> me;
            lock (gate)
            {
                if (!taken) { taken = true; return; }
                me = line.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            using var _ = stop.Register(() =>
            {
                lock (gate)
                {
                    if (me.List == null) return;   // it's their turn already
                    line.Remove(me);
                }
                me.Value.TrySetCanceled(stop);
            });
            await me.Value.Task;
        }

        public void Leave()
        {
            TaskCompletionSource next = null;
            lock (gate)
            {
                if (waiting.FirstOrDefault(w => w.Count > 0) is { } line) { next = line.First.Value; line.RemoveFirst(); }
                else taken = false;
            }
            next?.TrySetResult();
        }
    }

    // One JSON message at a time over a WebSocket, for both sides.
    internal sealed class SyncSocket(WebSocket socket) : IDisposable
    {
        readonly SyncTurns turns = new();

        // still: asked when it's the message's turn. False when it said no, and then nothing was sent.
        public async Task<bool> Send(object message, CancellationToken stop, SyncOrder order = SyncOrder.Live, Func<bool> still = null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web);
            if (bytes.Length > SyncRules.MaxMessage) throw new InvalidOperationException("That sync message is too large.");
            await turns.Enter(order, stop);
            try
            {
                if (still?.Invoke() == false) return false;
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, stop);
                return true;
            }
            finally { turns.Leave(); }
        }

        // The next message, always an object; null when the other side has closed. Refuses anything malformed or too large.
        public async Task<JsonElement?> Receive(CancellationToken stop)
        {
            var buffer = new byte[16 * 1024];
            using var all = new System.IO.MemoryStream();
            while (true)
            {
                var got = await socket.ReceiveAsync(buffer.AsMemory(), stop);
                if (got.MessageType == WebSocketMessageType.Close) return null;
                if (got.MessageType != WebSocketMessageType.Text || all.Length + got.Count > SyncRules.MaxMessage) throw SyncRules.Refusal(SyncCode.Malformed);
                all.Write(buffer, 0, got.Count);
                if (got.EndOfMessage) break;
            }
            try
            {
                using var doc = JsonDocument.Parse(all.GetBuffer().AsMemory(0, (int)all.Length));
                return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : throw SyncRules.Refusal(SyncCode.Malformed);
            }
            catch (JsonException) { throw SyncRules.Refusal(SyncCode.Malformed); }
        }

        // The same, but only for a while: neither side waits forever for the other's first words.
        public async Task<JsonElement?> Receive(TimeSpan most, CancellationToken stop)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(most);
            try { return await Receive(limit.Token); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException("The other side said nothing."); }
        }

        public async Task Close()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or System.IO.IOException or ObjectDisposedException) { }
        }

        public void Dispose() => socket.Dispose();
    }
}
