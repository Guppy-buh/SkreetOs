using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // Which hub this PC is paired with. The database's row counts. config.json holds a copy for reading, and sync doesn't start
    // when the two differ (docs/SYNC.md 8.2). No secret in it: the token is in Windows Credential Manager.
    public sealed record SyncBinding(string ProfileId, string Kind, string HubDeviceId, string HubKey, string Address, bool Confirmed);

    // Bound: a pairing with that profile was confirmed once. Unpairing keeps this, so the PC can only be paired with it again.
    // BoundTo: that profile's id, also while the hub that replaces it isn't confirmed yet. UsedTo: the last number of the highest block this
    // PC ever had. KnownTo: the highest number that a copy here showed to be another computer's. Synced: when the hub last had everything.
    internal sealed record SyncBindingRow(SyncBinding Binding, bool Bound, SyncKeyBlock Block, string BoundTo = null, long UsedTo = 0, DateTime? Synced = null, long KnownTo = 0)
    {
        public bool Paired => Binding.HubDeviceId != null;
    }

    // The person's answer to "Also copy chat messages", for the hub in the binding only. Deleting: no longer, but the hub hasn't said yet
    // that what it had is gone.
    internal enum ChatTextAnswer { No, Yes, Deleting }

    // The hub's own side: who it is. NextBlock: the first block of task numbers it hasn't handed out.
    internal sealed record SyncHubRow(string ProfileId, string Kind, string HubKey, SyncKeyBlock Block, long NextBlock);

    // A PC paired with this hub. Allowed: the person's yes that it may control this hub, null = no (Store.Commands.cs). SharesText: its chat
    // messages may go to the profile's other PCs.
    internal sealed record SyncComputerRow(string DeviceId, string Name, SyncKeyBlock Block, bool Confirmed, DateTime? PairedUtc, DateTime? LastSeenUtc, string Allowed = null, bool SharesText = false);

    // The database side of pairing (docs/SYNC.md 8; migration 6 in Store.cs). Nothing here touches tasks, chats or their history.
    public sealed partial class SkreetStore
    {
        public const int PairingSchema = 6;
        public bool PairingReady => Version >= PairingSchema;

        // Whose database this is, from its own stamp (Profiles.cs). Null = unmarked or unknown.
        internal Profile? StampedFor => Profiles.StampOf(Db);

        static SyncKeyBlock BlockOf(Dictionary<string, object> r) => r["block_start"] is long from && r["block_end"] is long to ? new SyncKeyBlock((int)from, (int)to) : null;

        // ---------------- on a PC ----------------
        internal SyncBindingRow Binding() => Db.Query("SELECT * FROM sync_binding").Select(r => new SyncBindingRow(
            new SyncBinding((string)r["profile_id"], (string)r["kind"], (string)r["hub_device_id"], (string)r["hub_key"], (string)r["address"], (long)r["confirmed"] != 0),
            (long)r["bound"] != 0, BlockOf(r), (long)r["bound"] == 0 ? null : r.GetValueOrDefault("bound_profile_id") as string ?? (string)r["profile_id"],
            r.GetValueOrDefault("used_to") as long? ?? 0, Util.Date(r.GetValueOrDefault("synced_at") as string), r.GetValueOrDefault("known_to") as long? ?? 0)).FirstOrDefault();

        // Bound stays once it's set.
        internal void SaveBinding(SyncBinding b, SyncKeyBlock block) => Db.Exec(
            """
            INSERT INTO sync_binding(id, profile_id, kind, hub_device_id, hub_key, address, confirmed, bound, block_start, block_end, bound_profile_id, used_to) VALUES(1,?,?,?,?,?,?,?,?,?,?,?)
            ON CONFLICT(id) DO UPDATE SET profile_id=excluded.profile_id, kind=excluded.kind, hub_device_id=excluded.hub_device_id, hub_key=excluded.hub_key,
              chat_text=CASE WHEN profile_id=excluded.profile_id AND hub_device_id=excluded.hub_device_id AND hub_key=excluded.hub_key THEN chat_text END,
              control=CASE WHEN profile_id=excluded.profile_id AND hub_device_id=excluded.hub_device_id AND hub_key=excluded.hub_key THEN control END,
              chat_others=CASE WHEN profile_id=excluded.profile_id AND hub_device_id=excluded.hub_device_id AND hub_key=excluded.hub_key THEN chat_others END,
              address=excluded.address, confirmed=excluded.confirmed, bound=MAX(bound, excluded.bound), block_start=excluded.block_start, block_end=excluded.block_end,
              bound_profile_id=COALESCE(excluded.bound_profile_id, bound_profile_id), used_to=MAX(COALESCE(used_to, 0), COALESCE(excluded.used_to, 0))
            """, b.ProfileId, b.Kind, b.HubDeviceId, b.HubKey, b.Address, b.Confirmed, b.Confirmed, (long?)block?.Start, (long?)block?.End,
            b.Confirmed ? b.ProfileId : null, b.Confirmed ? (long?)block?.End : null);

        // Anything but a clear yes is no, also before the question was answered.
        internal ChatTextAnswer ChatText() => !ChatTextReady ? ChatTextAnswer.No : Db.Scalar("SELECT chat_text FROM sync_binding WHERE confirmed=1 AND hub_device_id IS NOT NULL") switch
        {
            "yes" => ChatTextAnswer.Yes, "deleting" => ChatTextAnswer.Deleting, _ => ChatTextAnswer.No
        };

        internal const int ChatTextSchema = 8;
        internal bool ChatTextReady => Version >= ChatTextSchema;

        // Only for a hub this PC is paired with. False: there's none. others: whether the profile's other PCs may show them too,
        // null = that wasn't part of the question.
        internal bool SetChatText(ChatTextAnswer answer, bool? others = null) => ChatTextReady && Db.InTransaction(() =>
        {
            if (answer != ChatTextAnswer.Yes) ForgetSentText();
            if (PeersReady) Db.Exec("UPDATE sync_binding SET chat_others=? WHERE confirmed=1 AND hub_device_id IS NOT NULL", answer != ChatTextAnswer.Yes || others == null ? null : others == true ? "yes" : "no");
            return Db.Exec("UPDATE sync_binding SET chat_text=? WHERE confirmed=1 AND hub_device_id IS NOT NULL", answer.ToString().ToLowerInvariant()) > 0;
        });

        internal const int PeersSchema = 10;
        internal bool PeersReady => Version >= PeersSchema;

        // Whether this PC's chat messages may go to the profile's other PCs. Null: messages are copied, but that wasn't asked yet, so it's no.
        internal bool? ChatTextForOthers() => !PeersReady || ChatText() != ChatTextAnswer.Yes ? false
            : (Db.Scalar("SELECT chat_others FROM sync_binding WHERE confirmed=1 AND hub_device_id IS NOT NULL") as string) switch { "yes" => true, null => null, _ => false };

        // The hub said its copy is gone. A yes given meanwhile stays.
        internal void ChatTextDeleted() { if (ChatTextReady) Db.Exec("UPDATE sync_binding SET chat_text='no' WHERE chat_text='deleting'"); }

        void ForgetSentText() => Db.Exec("UPDATE chats SET sent_load=NULL, sent_next=NULL, sent_at=NULL WHERE sent_load IS NOT NULL OR sent_at IS NOT NULL");

        internal void SetSynced(DateTime now) => Db.Exec("UPDATE sync_binding SET synced_at=? WHERE hub_device_id IS NOT NULL", now);

        // Forgets the hub. Returns what's left: only the profile of a PC that is bound to one, else null.
        internal SyncBinding ClearBinding() => Db.InTransaction(() =>
        {
            if (ChatTextReady)
            {
                Db.Exec("UPDATE sync_binding SET chat_text=NULL");
                ForgetSentText();
            }
            if (ControlReady) Db.Exec("UPDATE sync_binding SET control=NULL");
            if (PeersReady) Db.Exec("UPDATE sync_binding SET chat_others=NULL");
            Db.Exec("DELETE FROM sync_binding WHERE bound=0");
            Db.Exec("UPDATE sync_binding SET profile_id=COALESCE(bound_profile_id, profile_id), synced_at=NULL, hub_device_id=NULL, hub_key=NULL, address=NULL, confirmed=0, block_start=NULL, block_end=NULL");
            return Binding()?.Binding;
        });

        // The highest number in any task's key, whatever its prefix, or 0.
        internal long HighestTaskNumber() => Db.Scalar("SELECT MAX(CAST(substr(key, instr(key, '-') + 1) AS INTEGER)) FROM tasks") as long? ?? 0;

        internal (long Projects, long Tasks, long Chats) SyncCounts() =>
            ((long)Db.Scalar("SELECT COUNT(*) FROM projects"), (long)Db.Scalar("SELECT COUNT(*) FROM tasks"), (long)Db.Scalar("SELECT COUNT(*) FROM chats"));

        // ---------------- on the hub ----------------
        internal SyncHubRow Hub() => Db.Query("SELECT * FROM sync_hub").Select(r =>
            new SyncHubRow((string)r["profile_id"], (string)r["kind"], (string)r["hub_key"], BlockOf(r), (long)r["next_block"])).FirstOrDefault();

        internal void CreateHub(string profileId, string kind, string hubKey) =>
            Db.Exec("INSERT INTO sync_hub(id, profile_id, kind, hub_key) VALUES(1,?,?,?)", profileId, kind, hubKey);

        internal void SetHubKey(string hubKey) => Db.Exec("UPDATE sync_hub SET hub_key=?", hubKey);

        const string ComputerColumns = "SELECT device_id, name, block_start, block_end, confirmed, paired_at, last_seen_at, allowed, shares_text FROM sync_computers";

        static SyncComputerRow ComputerOf(Dictionary<string, object> r) => new((string)r["device_id"], (string)r["name"], BlockOf(r), (long)r["confirmed"] != 0,
            Util.Date((string)r["paired_at"]), Util.Date((string)r["last_seen_at"]), r["allowed"] as string, (long)r["shares_text"] != 0);

        internal List<SyncComputerRow> Computers() => Db.Query(ComputerColumns + " ORDER BY paired_at").Select(ComputerOf).ToList();

        // Looked up by the hash of a random 256-bit token, so how long it takes says nothing useful.
        internal SyncComputerRow ComputerByToken(string tokenHash) => Db.Query(ComputerColumns + " WHERE token_hash=?", tokenHash).Select(ComputerOf).FirstOrDefault();

        // A new PC, or one that pairs again: that one keeps its block and gets a new token. It isn't confirmed yet. highest and inUse: what
        // the PC reports (HighestToReport, BlocksInUse); another computer's word, so only believed within limits.
        internal SyncKeyBlock AddComputer(string deviceId, string name, string tokenHash, long highest, DateTime now, IReadOnlyList<long> inUse = null) => Db.InTransaction(() =>
        {
            highest = Math.Clamp(highest, 0, HighestNumber);
            var used = Blocks(inUse);
            // The first block that is above everything it reports. 0: nothing above the first PC's own block.
            var above = Math.Max(Above(highest), used.Any(i => i > 0) ? used.Max() + 1 : 0);
            var block = Db.Query("SELECT block_start, block_end FROM sync_computers WHERE device_id=?", deviceId).Select(BlockOf).FirstOrDefault();
            if (block == null) block = NextBlock(above, used);
            else Db.Exec("UPDATE sync_hub SET next_block=MAX(next_block, ?)", above);   // a hub restored from a backup has forgotten blocks it gave out
            MakeWay(deviceId, used);
            Db.Exec("DELETE FROM sync_computers WHERE device_id=?", deviceId);
            Db.Exec("INSERT INTO sync_computers(device_id, name, token_hash, block_start, block_end, paired_at) VALUES(?,?,?,?,?,?)", deviceId, name, tokenHash, (long)block.Start, (long)block.End, now);
            return block;
        });

        // Blocks of task numbers (6.3): the first PC gets 1 to 4999, the hub 5001 to 9999, the next PC 10001 to 14999 and so on,
        // always above every number a new computer reports. None is ever handed out twice.
        SyncKeyBlock NextBlock(long above, HashSet<long> used)
        {
            var hub = Hub();
            bool first = hub.Block == null;
            // The hub's own: at the first pairing, and again when the new PC has numbers in it (it had that block from the hub before this one).
            if (first || used.Contains(hub.Block.Start / BlockSize))
            {
                Db.Exec("UPDATE sync_hub SET next_block=MAX(next_block, 1, ?, ?)", above, Above(HighestTaskNumber()));
                TakeHubsBlock();
                if (first && above == 0) return BlockAt(0);
            }
            Db.Exec("UPDATE sync_hub SET next_block=MAX(next_block, ?)", above);
            return TakeBlock();
        }

        // A computer had numbers in these blocks before this hub knew, so whoever was given one of them since goes on in a new one. Not for
        // the first block: every computer's numbers from before pairing are in it.
        void MakeWay(string deviceId, IReadOnlySet<long> used)
        {
            bool Taken(SyncKeyBlock b) => b != null && b.Start > BlockSize && used.Contains(b.Start / BlockSize);
            if (Taken(Hub().Block)) TakeHubsBlock();
            foreach (var other in Computers().Where(c => c.DeviceId != deviceId && Taken(c.Block))) GiveBlock(other.DeviceId);
        }

        void TakeHubsBlock()
        {
            var own = TakeBlock();
            Db.Exec("UPDATE sync_hub SET block_start=?, block_end=?", (long)own.Start, (long)own.End);
        }

        // A PC says which block it's numbering in. Null: that's right. Otherwise the one it should have: the hub gave it a newer one, and it
        // hasn't heard yet. Blocks only go up, so if the PC's is the newer one, this hub was restored from a backup and has forgotten it.
        // Then it stays the PC's, also when someone else was given it since.
        // inUse: every block it has numbers in; the hub may have forgotten more than one.
        internal SyncKeyBlock CheckBlock(string deviceId, long start, long end, IReadOnlyList<long> inUse = null) => Db.InTransaction(() =>
        {
            if (Computers().FirstOrDefault(c => c.Confirmed && c.DeviceId == deviceId)?.Block is not SyncKeyBlock given || start == given.Start && end == given.End) return null;
            long index = start / BlockSize;
            if (start < given.Start || index > HighestNumber / BlockSize || BlockAt(index) != new SyncKeyBlock((int)start, (int)Math.Min(end, int.MaxValue))) return given;
            var used = Blocks(inUse).Append(index).ToHashSet();
            Db.Exec("UPDATE sync_hub SET next_block=MAX(next_block, ?)", used.Max() + 1);
            Db.Exec("UPDATE sync_computers SET block_start=?, block_end=? WHERE device_id=?", start, end, deviceId);
            MakeWay(deviceId, used);
            return null;
        });

        // What another computer reports, within limits.
        static HashSet<long> Blocks(IReadOnlyList<long> reported) => (reported ?? Array.Empty<long>()).Take(1000).Where(i => i >= 0 && i <= HighestNumber / BlockSize).ToHashSet();

        // The next block nobody has had. Only inside a transaction.
        SyncKeyBlock TakeBlock()
        {
            var block = BlockAt((long)Db.Scalar("SELECT next_block FROM sync_hub"));
            Db.Exec("UPDATE sync_hub SET next_block=next_block+1");
            return block;
        }

        // For a PC that has nearly used up its block.
        internal SyncKeyBlock AnotherBlock(string deviceId) => Db.InTransaction(() => GiveBlock(deviceId));

        SyncKeyBlock GiveBlock(string deviceId)
        {
            var block = TakeBlock();
            if (Db.Exec("UPDATE sync_computers SET block_start=?, block_end=? WHERE device_id=?", (long)block.Start, (long)block.End, deviceId) == 0) throw new InvalidOperationException("That PC isn't paired with this hub.");
            return block;
        }

        internal void ConfirmComputer(string deviceId) => Db.Exec("UPDATE sync_computers SET confirmed=1 WHERE device_id=?", deviceId);
        internal void SawComputer(string deviceId, DateTime now) => Db.Exec("UPDATE sync_computers SET last_seen_at=? WHERE device_id=?", now, deviceId);
        internal bool RemoveComputer(string deviceId) => Db.Exec("DELETE FROM sync_computers WHERE device_id=?", deviceId) > 0;

        // Pairings nobody confirmed.
        internal void DropUnconfirmed(DateTime before) => Db.Exec("DELETE FROM sync_computers WHERE confirmed=0 AND paired_at < ?", before);
    }
}
