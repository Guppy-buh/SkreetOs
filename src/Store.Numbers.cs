using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // Task numbers (docs/SYNC.md 6.3). A paired computer only gives out numbers from its own block, so two computers never make the same
    // key. Blocks are for every prefix. The hub hands them out (NextBlock in Store.Pairing.cs).
    public sealed partial class SkreetStore
    {
        const int BlockSize = 5000, AskWithLeft = 100;
        const long HighestNumber = 1_000_000_000;   // what another computer may report at most

        static SyncKeyBlock BlockAt(long index) => checked(new((int)(index * BlockSize) + 1, (int)(index * BlockSize) + BlockSize - 1));

        // The first block that is wholly above a number. Below 5000 there's nothing to be above: that is the first PC's own block.
        static long Above(long number) => number < BlockSize ? 0 : number / BlockSize + 1;

        // This computer's numbers: a PC's once its pairing is confirmed, or the hub's. Null: any number.
        (SyncKeyBlock Block, bool Hub) OwnBlock()
        {
            if (!PairingReady) return default;
            if (Db.Query("SELECT block_start, block_end FROM sync_binding WHERE confirmed=1").Select(BlockOf).FirstOrDefault() is SyncKeyBlock pc) return (pc, false);
            return (Db.Query("SELECT block_start, block_end FROM sync_hub").Select(BlockOf).FirstOrDefault(), true);
        }

        // The number for the prefix's next task. Only inside CreateTask's transaction.
        long NextNumber(string prefix)
        {
            var counter = (long)Db.Scalar("SELECT MAX(next_number) FROM projects WHERE prefix=?", prefix);
            var (block, hub) = OwnBlock();
            while (true)
            {
                var number = block == null ? counter : FirstIn(block, prefix, counter);
                while ((block == null || number <= block.End) && Db.Scalar("SELECT 1 FROM tasks WHERE key=?", KeyOf(prefix, number)) != null) number++;
                if (block == null || number <= block.End) return number;
                if (!hub) throw new InvalidOperationException($"This PC has no task numbers left for {prefix}. New tasks in this project have to wait until the hub has given this PC more. That happens when they're connected.");
                block = TakeBlock();
                Db.Exec("UPDATE sync_hub SET block_start=?, block_end=?", (long)block.Start, (long)block.End);
            }
        }

        // Where counting goes on inside the block. One past its end stays there: that counter has used the block up, and going round again
        // could find a number whose task is gone. The hub's highest is above the counter after a restored backup.
        long FirstIn(SyncKeyBlock block, string prefix, long counter)
        {
            var number = counter >= block.Start && counter <= block.End + 1L ? counter : block.Start;
            if (RecordsReady && Db.Scalar("SELECT highest FROM sync_keys WHERE prefix=?", prefix) is long seen && seen >= block.Start && seen <= block.End) number = Math.Max(number, seen + 1);
            return number;
        }

        static string KeyOf(string prefix, long number) => $"{prefix}-{number:000}";

        const string NumberOfKey = "CAST(substr(key, instr(key, '-') + 1) AS INTEGER)";

        // On a PC: time to ask the hub for another block.
        internal bool NeedsBlock()
        {
            if (OwnBlock() is not { Block: SyncKeyBlock block, Hub: false }) return false;
            foreach (var r in Db.Query("SELECT prefix, MAX(next_number) AS counter FROM projects GROUP BY prefix"))
            {
                var prefix = (string)r["prefix"];
                var from = FirstIn(block, prefix, (long)r["counter"]);
                var used = (long)Db.Scalar($"SELECT COUNT(*) FROM tasks WHERE key >= ? AND key < ? AND {NumberOfKey} BETWEEN ? AND ?", prefix + "-", prefix + ".", from, (long)block.End);   // '.' follows '-'
                if (block.End - from + 1 - used < AskWithLeft) return true;
            }
            return false;
        }

        // The block the hub gave this PC in place of the one it had. Counters move there by themselves.
        internal void SaveBlock(SyncKeyBlock b)
        {
            if (b == null || b.Start < 1 || b.End <= b.Start) throw new ArgumentException("Not a block of task numbers.");
            Db.Exec("UPDATE sync_binding SET block_start=?, block_end=?, used_to=MAX(COALESCE(used_to, 0), ?) WHERE confirmed=1", (long)b.Start, (long)b.End, (long)b.End);
        }

        // The highest number in this PC's block that the hub knows, for each prefix. It comes from another computer, so what can't be
        // right is ignored.
        static bool IsPrefix(string p) => p is { Length: >= 2 and <= 5 } && p.All(char.IsAsciiLetterUpper);
        const int MostPrefixes = 2000;   // in one message

        internal void NoteHighestKeys(IReadOnlyDictionary<string, long> highest)
        {
            var good = (highest ?? new Dictionary<string, long>()).Where(h => IsPrefix(h.Key) && h.Value is > 0 and <= HighestNumber).ToList();
            if (good.Count == 0) return;
            Db.InTransaction(() =>
            {
                foreach (var (prefix, number) in good)
                    Db.Exec("INSERT INTO sync_keys(prefix, highest) VALUES(?,?) ON CONFLICT(prefix) DO UPDATE SET highest=MAX(highest, excluded.highest)", prefix, number);
                return 0;
            });
        }

        // ---------------- what a PC reports when it pairs ----------------
        // The highest number it may have used, also in a block that a hub before this one gave it.
        // And the highest it knows of another computer: a new hub may meet this PC first.
        internal long HighestToReport() => Math.Max(HighestTaskNumber(), PairingReady && Binding() is SyncBindingRow b ? Math.Max(b.UsedTo, b.KnownTo) : 0);

        internal void NoteKnown(long number) => Db.Exec("UPDATE sync_binding SET known_to=MAX(COALESCE(known_to, 0), ?)", Math.Clamp(number, 0, HighestNumber));

        // On the hub: the highest number it knows in a PC's block, for each prefix, so the PC goes on above it. seen: from the copies. The hub's
        // own tasks count too: they can be from before it had a block.
        internal IReadOnlyDictionary<string, long> HighestIn(SyncKeyBlock block, IEnumerable<KeyValuePair<string, long>> seen)
        {
            var highest = new Dictionary<string, long>();
            if (block == null) return highest;
            var own = Db.Query($"SELECT substr(key, 1, instr(key, '-') - 1) AS prefix, MAX({NumberOfKey}) AS highest FROM tasks WHERE {NumberOfKey} BETWEEN ? AND ? GROUP BY 1", (long)block.Start, (long)block.End)
                .Select(r => new KeyValuePair<string, long>((string)r["prefix"], (long)r["highest"]));
            foreach (var (prefix, number) in own.Concat(seen).Where(k => IsPrefix(k.Key) && k.Value >= block.Start && k.Value <= block.End))
                if (highest.Count < MostPrefixes || highest.ContainsKey(prefix)) highest[prefix] = Math.Max(number, highest.GetValueOrDefault(prefix));
            return highest;
        }

        // The blocks (number / 5000) that hold any of its numbers.
        internal IReadOnlyList<long> BlocksInUse()
        {
            var used = Db.Query($"SELECT DISTINCT {NumberOfKey} / {BlockSize} AS block FROM tasks WHERE {NumberOfKey} > 0").Select(r => (long)r["block"]).ToHashSet();
            if (PairingReady && Binding()?.UsedTo is long to and > 0) used.Add(to / BlockSize);
            return used.Order().ToList();
        }
    }
}
