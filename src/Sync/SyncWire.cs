using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SkreetOs
{
    // Something that passes by itself or that the next connection sorts out: a full disk, a busy database, a copy that isn't where
    // the sender thought. It's tried again; a SyncRefusedException isn't. The message is meant for the person and holds no private data.
    internal sealed class SyncTroubleException(string message, Exception why = null) : IOException(message, why);

    // Records on their way from one place in an owner's list of changes to the next. From = To and no records: nothing is new.
    // Seen: the owner's newest change once these records had been read. They go out as they are now, so they can be newer than To. A copy
    // keeps it: when the owner no longer has that change, its database came from a backup, even if it still has To. Null: the same as To.
    internal sealed record SyncBatch(SyncPosition From, SyncPosition To, IReadOnlyList<ISyncRecord> Records, SyncPosition Seen = null);

    // All of an owner's records. At is the owner's position from before the first one was read: whatever changes while the parts are
    // read comes afterwards, as changes after At (docs/SYNC.md 7.3). Parts are read as they're asked for.
    // Seen: as in SyncBatch; asked once the last part has been read.
    internal sealed record SyncSnapshot(SyncPosition At, IEnumerable<IReadOnlyList<ISyncRecord>> Parts, Func<SyncPosition> Seen = null);

    // One owner's records, for whoever sends them on: this computer's own (SyncOwner) or a copy that the hub passes on (SyncReplica).
    // Every call is safe on any thread, and none holds a database's lock for longer than one small read.
    internal interface ISyncSource
    {
        Guid Owner { get; }

        // The next records after p: at most SyncWire.MaxRecords, and SyncWire.MaxBytes unless one record alone is larger. Null when a
        // copy that ends at p, with records as new as seen, can't go on from there and needs a snapshot; also for p = null.
        SyncBatch After(SyncPosition p, SyncPosition seen = null);

        // Null when there is nothing whole to send yet.
        SyncSnapshot Snapshot();
    }

    // Records as JSON, by the name of their type.
    internal static class SyncWire
    {
        public const int MaxRecords = 200, MaxBytes = 256 * 1024;
        // One record, as this program writes it. What arrives larger couldn't be passed on, so it isn't taken either.
        public const int MaxRecord = SyncRules.MaxMessage - 64 * 1024;

        static readonly Dictionary<string, Type> ByName = SyncData.Types.ToDictionary(t => t.Value, t => typeof(SyncRecord<>).MakeGenericType(t.Key));
        static readonly Dictionary<string, Type> DataByName = SyncData.Types.ToDictionary(t => t.Value, t => t.Key);

        public static bool Known(string type) => type != null && ByName.ContainsKey(type);

        // A record that arrived. Null for a type this version doesn't know (7.7). JsonException when it isn't a whole record. Its text goes
        // through the filter again, and fields it shouldn't have are gone.
        public static ISyncRecord Read(JsonElement e)
        {
            if (Util.Str(e, "type") is not string type) throw new JsonException("A record without a type.");
            if (!ByName.TryGetValue(type, out var form)) return null;
            try
            {
                var r = (ISyncRecord)e.Deserialize(form, JsonSerializerOptions.Web);
                return r.Uid != Guid.Empty && r.Owner != Guid.Empty && r.ChangeId != Guid.Empty && r.Rev > 0 && Size(r) <= MaxRecord ? r : throw new JsonException("A record without its ids, or too large.");
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException or InvalidOperationException) { throw new JsonException("Not a whole record.", ex); }
        }

        // The fields alone, as a copy keeps them. Null for a deleted record.
        public static string Data(ISyncRecord r) => r.Deleted ? null : JsonSerializer.Serialize(r.Body, r.Body.GetType(), JsonSerializerOptions.Web);

        // A record from what a copy kept. data: from Data above, null when deleted.
        public static ISyncRecord Make(string type, Guid uid, Guid owner, long rev, Guid changeId, bool deleted, string data) =>
            (ISyncRecord)Activator.CreateInstance(ByName[type], uid, owner, rev, changeId, deleted, deleted ? null : JsonSerializer.Deserialize(data, DataByName[type], JsonSerializerOptions.Web));

        // How much it adds to a message.
        public static int Size(ISyncRecord r) => JsonSerializer.SerializeToUtf8Bytes(r, r.GetType(), JsonSerializerOptions.Web).Length;

        public static SyncPosition Position(JsonElement e) =>
            Util.Num(e, "rev") is var rev && rev > 0 && Util.Str(e, "changeId") is string id && SkreetStore.IsUid(id) ? new SyncPosition(rev, id) : null;
    }
}
