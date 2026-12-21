using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace SkreetOs
{
    // The copies of other computers' records (docs/SYNC.md 6.2 and 7.3), in a file of their own. In skreetos.db they would start another
    // computer's schedules and take prompts meant for its tasks; here nothing but this class reads them. Only their owners change
    // them, and they send everything again, so a damaged file is thrown away. One lock around every call: any thread may use it.
    internal sealed class SyncReplica : IDisposable
    {
        // Another number: the file is made again. The name and the profile_id of the stamp table stay the same in every version, and so does
        // application_id, or a later version couldn't tell whose file it is.
        const int Schema = 1;
        const string Tables = """
            CREATE TABLE stamp(
              id INTEGER PRIMARY KEY CHECK(id = 1),
              profile_id TEXT NOT NULL,
              unclean INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE owners(
              owner TEXT PRIMARY KEY,
              rev INTEGER NOT NULL,
              change_id TEXT NOT NULL,
              seen_rev INTEGER NOT NULL,
              seen_change TEXT NOT NULL,
              copy TEXT NOT NULL,
              synced_at TEXT NOT NULL);
            CREATE TABLE records(
              owner TEXT NOT NULL,
              type TEXT NOT NULL,
              uid TEXT NOT NULL,
              rev INTEGER NOT NULL,
              change_id TEXT NOT NULL,
              data TEXT NOT NULL,
              PRIMARY KEY(owner, type, uid));
            CREATE TABLE lines(
              owner TEXT NOT NULL,
              rev INTEGER NOT NULL,
              change_id TEXT NOT NULL,
              type TEXT,
              uid TEXT,
              deleted INTEGER NOT NULL DEFAULT 0,
              at TEXT NOT NULL,
              PRIMARY KEY(owner, rev));
            CREATE INDEX lines_record ON lines(owner, type, uid, rev);
            CREATE INDEX lines_at ON lines(owner, at, rev);
            CREATE TABLE highest_keys(
              owner TEXT NOT NULL,
              prefix TEXT NOT NULL,
              highest INTEGER NOT NULL,
              PRIMARY KEY(owner, prefix));
            CREATE TABLE staging(
              owner TEXT PRIMARY KEY,
              id TEXT NOT NULL,
              rev INTEGER NOT NULL,
              change_id TEXT NOT NULL,
              received INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE staged(
              owner TEXT NOT NULL,
              type TEXT NOT NULL,
              uid TEXT NOT NULL,
              rev INTEGER NOT NULL,
              change_id TEXT NOT NULL,
              data TEXT NOT NULL,
              PRIMARY KEY(owner, type, uid))
            """;
        static readonly string[] OwnerTables = { "owners", "records", "lines", "highest_keys", "staging", "staged" };

        static readonly TimeSpan KeepLines = TimeSpan.FromDays(30);
        const string CouldNotSave = "SkreetOs couldn't save the copy; the disk may be full.";
        const string CouldNotRead = "SkreetOs couldn't read its copy of another computer's records.";
        const string NotThere = "The copy isn't where the sender thought, so it has to go on from another place.";

        // Another number after the file had to be made again: whoever counted on what was in it has to ask anew.
        public int Generation => Volatile.Read(ref generation);
        int generation;

        readonly object gate = new();
        readonly string file, profileId;
        readonly Profile kind;
        SqliteDb db;   // null after damage, until the next call makes the file again
        bool disposed;

        SyncReplica(string file, Profile kind, string profileId) { this.file = file; this.kind = kind; this.profileId = profileId; }

        public static string FileFor(SkreetStore store) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.FilePath)), "sync", "replica.db");

        // Refuses a file of another profile or hub, and leaves it as it is.
        public static SyncReplica Open(string file, Profile kind, string profileId)
        {
            ArgumentException.ThrowIfNullOrEmpty(profileId);
            var replica = new SyncReplica(Path.GetFullPath(file), kind, profileId);
            replica.Do(CouldNotRead, () => 0);
            return replica;
        }

        // For unpairing and Replace hub. The copies of an earlier hub of the same kind may go too, so profileId isn't compared.
        public static void Delete(string file, Profile kind, string profileId)
        {
            file = Path.GetFullPath(file);
            try { if (IsKind(file, kind)) StampOf(file); }   // also refuses another program's file, or a skreetos.db
            catch (DamagedException) { }
            Erase(file);
        }

        public void Dispose()
        {
            lock (gate) { disposed = true; db?.Dispose(); db = null; }
        }

        // ---------------- the file ----------------
        sealed class DamagedException(string message, Exception why = null) : Exception(message, why);

        // The marks that Profiles.cs puts on skreetos.db (private there; a test compares them).
        static int Mark(Profile p) => p == Profile.Work ? 0x536B5731 : 0x536B5031;

        static SyncRefusedException Refuse(string sentence) => new(SyncCode.Database, sentence + " Nothing was synced, and the file was left as it was.");
        static SyncRefusedException Unclear(string file) => Refuse($"SkreetOs can't tell which profile {file} belongs to.");

        // SqliteDb gives SQLite's words, not its number. A busy database, a full disk and a failing one say something else.
        static bool SaysDamaged(string message) =>
            message.StartsWith("database disk image is malformed") || message.StartsWith("malformed database schema") ||
            message.StartsWith("file is not a database") || message.StartsWith("file is encrypted");
        static bool IsDamage(Exception ex) => ex is DamagedException || ex is InvalidOperationException && SaysDamaged(ex.Message);

        // Reads without ever writing to the file: a normal connection would move what's in the -wal file into it when it closes.
        static List<Dictionary<string, string>> Look(string file, string sql)
        {
            for (int tries = 0; ; tries++)
            {
                try { return WinSqlite.Query(file, sql); }
                catch (Exception ex) when (SaysDamaged(ex.Message)) { throw new DamagedException(ex.Message, ex); }
                catch (Exception ex) when (ex.Message.StartsWith("no such ")) { return new(); }   // no such table or column
                catch (Exception ex) when (ex.Message.Contains("locked") && tries < 30) { Thread.Sleep(100); }
                catch (Exception ex) { throw new SyncTroubleException(CouldNotRead, ex); }
            }
        }

        static bool Healthy(string file) =>
            // Always a row, unless the check itself couldn't run.
            (Look(file, "PRAGMA quick_check(1)").FirstOrDefault() ?? throw new SyncTroubleException(CouldNotRead)).Values.First() == "ok";

        // Whether there's a file of this kind. False: nothing with content is there. The kind comes straight from the file's first bytes,
        // where Make puts it before the file gets its name, so also a damaged file of the other profile is recognised.
        static bool IsKind(string file, Profile kind)
        {
            var head = new byte[100];
            try
            {
                using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                int read = f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (read == 0) return false;
                if (read < head.Length || !head.AsSpan().StartsWith("SQLite format 3\0"u8)) throw new DamagedException("Not a database.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new SyncTroubleException(CouldNotRead, ex); }
            int mark = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(68));
            if (mark == Mark(kind)) return true;
            if (mark == Mark(Profiles.Other(kind))) throw Refuse($"{file} belongs to {Profiles.Name(Profiles.Other(kind))}, and this SkreetOs is {Profiles.Name(kind)}.");
            if (!Healthy(file)) throw new DamagedException("Damaged, without a mark.");
            if (mark == 0 && Look(file, "SELECT name FROM sqlite_master LIMIT 1").Count == 0) return false;
            throw Unclear(file);
        }

        // The profileId in a file of this kind.
        static string StampOf(string file) =>
            Look(file, "SELECT profile_id FROM stamp").FirstOrDefault()?["profile_id"] ?? throw (Healthy(file) ? Unclear(file) : new DamagedException("Damaged, without a stamp."));

        // Whether the file can be used as it is. False: it has to be made (again).
        static bool Usable(string file, Profile kind, string profileId)
        {
            try
            {
                if (!IsKind(file, kind)) return false;
                if (StampOf(file) != profileId) throw Refuse($"{file} holds copies from another {Profiles.Name(kind)} hub.");
                return Look(file, "PRAGMA user_version").FirstOrDefault()?.Values.First() == Schema.ToString();
            }
            catch (DamagedException) { return false; }
        }

        // The file itself goes first: if it's in use, it keeps what belongs to it.
        static void Erase(string file)
        {
            try
            {
                if (!Directory.Exists(Path.GetDirectoryName(file))) return;
                foreach (var end in new[] { "", "-wal", "-shm", "-journal", ".new", ".new-wal", ".new-shm", ".new-journal" }) File.Delete(file + end);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new SyncTroubleException("SkreetOs couldn't delete its copy of other computers' records; another program may be using it.", ex); }
        }

        // Under another name first, so a file with the real name always has its stamp and its tables.
        static void Make(string file, Profile kind, string profileId)
        {
            var made = file + ".new";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnly;   // SQLite gives its -wal and -shm the same
            new FileStream(made, options).Dispose();
            using (var db = new SqliteDb(made))
            {
                db.InTransaction(() =>
                {
                    db.Exec("PRAGMA application_id=" + Mark(kind));
                    foreach (var sql in Tables.Split(';')) db.Exec(sql);
                    db.Exec("INSERT INTO stamp(id, profile_id) VALUES(1, ?)", profileId);
                    db.Exec("PRAGMA user_version=" + Schema);
                    return 0;
                });
                db.Exec("PRAGMA journal_mode=WAL");
            }
            File.Move(made, file, overwrite: false);
        }

        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        void Start()
        {
            bool usable = Usable(file, kind, profileId);
            var folder = Path.GetDirectoryName(file);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else
            {
                Directory.CreateDirectory(folder, OwnerOnly | UnixFileMode.UserExecute);
                File.SetUnixFileMode(folder, OwnerOnly | UnixFileMode.UserExecute);   // it may have been there already
                foreach (var end in new[] { "", "-wal", "-shm" }) if (usable && File.Exists(file + end)) File.SetUnixFileMode(file + end, OwnerOnly);
            }
            if (!usable) { Erase(file); Make(file, kind, profileId); }
            var opened = new SqliteDb(file);
            try
            {
                opened.Exec("PRAGMA journal_mode=WAL");
                opened.Exec("PRAGMA secure_delete=ON");    // what's deleted is overwritten too
                opened.Exec("PRAGMA temp_store=MEMORY");   // VACUUM would put everything in a temporary file elsewhere
                if (opened.Scalar("PRAGMA quick_check(1)") as string != "ok") throw new DamagedException("Damaged.");
                // Snapshots that were broken off.
                if (opened.Scalar("SELECT 1 FROM staging LIMIT 1") != null)
                    opened.InTransaction(() => { opened.Exec("DELETE FROM staged"); return opened.Exec("DELETE FROM staging"); });
                db = opened;
            }
            finally { if (db == null) opened.Dispose(); }
            if ((long)db.Scalar("SELECT unclean FROM stamp") != 0) Clean();
        }

        // Every call goes through here: one at a time, and SQLite's failures become sentences. The inner exception has SQLite's words
        // and the statement, never the values.
        T Do<T>(string failed, Func<T> body)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                try
                {
                    if (db == null)
                        try { Start(); }
                        catch (Exception ex) when (IsDamage(ex)) { Again(); }
                    return body();
                }
                catch (Exception ex) when (IsDamage(ex))
                {
                    Try(Again);   // or else the next call tries
                    throw new SyncTroubleException("SkreetOs's copy of other computers' records was damaged. It's fetched again.", ex);
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException || ex is IOException and not SyncTroubleException)
                {
                    throw new SyncTroubleException(ex.Message.Contains("locked") ? "SkreetOs's copy of other computers' records is busy." : failed, ex);
                }
            }
        }

        // Only for a file that passed the checks for whose it is.
        void Again()
        {
            Interlocked.Increment(ref generation);
            db?.Dispose();
            db = null;
            Erase(file);
            Start();
        }

        static void Try(Action action)
        {
            try { action(); } catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or DamagedException or SyncRefusedException) { }
        }

        T Save<T>(Func<T> body) => Do(CouldNotSave, () => db.InTransaction(body));

        // ---------------- what's there ----------------
        static string Id(Guid id) => SyncId.ToDatabase(id);

        // Null when there's no complete copy. copy: another one after each snapshot. Only inside Do.
        (SyncPosition At, string Copy)? CopyOf(string owner) =>
            db.Query("SELECT rev, change_id, copy FROM owners WHERE owner=?", owner)
              .Select(r => ((SyncPosition, string)?)(new SyncPosition((long)r["rev"], (string)r["change_id"]), (string)r["copy"])).FirstOrDefault();

        public SyncPosition Position(Guid owner) => Do(CouldNotRead, () => CopyOf(Id(owner))?.At);

        // The owner's newest change when the last of these records was read (SyncBatch.Seen).
        public SyncPosition Seen(Guid owner) => Do(CouldNotRead, () => SeenOf(Id(owner)));

        SyncPosition SeenOf(string owner) =>
            db.Query("SELECT seen_rev, seen_change FROM owners WHERE owner=?", owner).Select(r => new SyncPosition((long)r["seen_rev"], (string)r["seen_change"])).FirstOrDefault();

        // The highest task number that any copy in this file shows to be taken, or 0. Only looks, so also while it's in use.
        public static long HighestNumber(string file, Profile kind)
        {
            try
            {
                file = Path.GetFullPath(file);
                if (!IsKind(file, kind)) return 0;
                var blocks = Look(file, "SELECT data FROM records WHERE type='computer'").Select(r => JsonSerializer.Deserialize<SyncComputer>(r["data"], JsonSerializerOptions.Web)?.KeyBlock?.End ?? 0L);
                var keys = Look(file, "SELECT highest FROM highest_keys").Select(r => long.Parse(r["highest"], CultureInfo.InvariantCulture));
                return blocks.Concat(keys).DefaultIfEmpty().Max();
            }
            catch (Exception) { return 0; }   // damaged, busy or someone else's: then it says nothing
        }

        // Those with a complete copy.
        public IReadOnlyList<Guid> Owners() =>
            Do(CouldNotRead, () => db.Query("SELECT owner FROM owners ORDER BY owner").Select(r => SyncId.FromDatabase((string)r["owner"])).ToList());

        // Of every owner, also ones whose first copy was broken off.
        public IReadOnlyList<KeyValuePair<string, long>> HighestKeys() =>
            Do(CouldNotRead, () => db.Query("SELECT prefix, highest FROM highest_keys").Select(r => new KeyValuePair<string, long>((string)r["prefix"], (long)r["highest"])).ToList());

        public IReadOnlyDictionary<string, long> HighestKeys(Guid owner) =>
            Do(CouldNotRead, () => db.Query("SELECT prefix, highest FROM highest_keys WHERE owner=?", Id(owner)).ToDictionary(r => (string)r["prefix"], r => (long)r["highest"], StringComparer.Ordinal));

        // Synced: when something last came from the owner, or was found to be up to date.
        public (DateTime? Synced, IReadOnlyDictionary<string, long> Counts) Summary(Guid owner) => Do(CouldNotRead, () =>
        {
            var at = db.Scalar("SELECT synced_at FROM owners WHERE owner=?", Id(owner)) as string;
            var counts = db.Query("SELECT type, COUNT(*) AS n FROM records WHERE owner=? GROUP BY type", Id(owner)).ToDictionary(r => (string)r["type"], r => (long)r["n"]);
            return (at == null ? (DateTime?)null : DateTime.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                    (IReadOnlyDictionary<string, long>)counts);
        });

        public IReadOnlyList<ISyncRecord> Records(Guid owner) => Do(CouldNotRead, () =>
            db.Query("SELECT * FROM records WHERE owner=? ORDER BY type, uid", Id(owner))
              .Select(r => RecordOf((string)r["type"], (string)r["uid"], owner, (long)r["rev"], (string)r["change_id"], (string)r["data"])).ToList());

        // data: null = deleted.
        static ISyncRecord RecordOf(string type, string uid, Guid owner, long rev, string changeId, string data)
        {
            try { return SyncWire.Make(type, SyncId.FromDatabase(uid), owner, rev, SyncId.FromDatabase(changeId), data == null, data); }
            catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or TargetInvocationException) { throw new DamagedException("A stored record can't be read.", ex); }
        }

        // ---------------- changes ----------------
        static bool IsPosition(SyncPosition p) => p != null && p.Rev > 0 && SkreetStore.IsUid(p.ChangeId);

        // The same change as the position, or a later one.
        static bool IsSeen(SyncPosition seen, SyncPosition to) => IsPosition(seen) && to != null && (seen.Rev > to.Rev || seen == to);

        // One record of someone else's, and nothing of the message is kept.
        static void CheckOwner(Guid owner, IReadOnlyList<ISyncRecord> records)
        {
            if (records == null || records.Any(r => r == null)) throw SyncRules.Refusal(SyncCode.Malformed);
            if (owner == Guid.Empty || records.Any(r => r.Owner != owner)) throw SyncRules.Refusal(SyncCode.NotOwner);
        }

        public void Apply(Guid owner, SyncBatch batch, DateTime now)
        {
            CheckOwner(owner, batch.Records);
            var (from, to, seen) = (batch.From, batch.To, batch.Seen ?? batch.To);
            var records = batch.Records.OrderBy(r => r.Rev).ToList();
            bool nothing = from == to && records.Count == 0;
            if (!IsPosition(from) || !IsPosition(to) || !IsSeen(seen, to) || !nothing && to.Rev <= from.Rev ||
                records.Any(r => r.Rev <= from.Rev || r.Rev > to.Rev || r.Rev == to.Rev && Id(r.ChangeId) != to.ChangeId) ||
                records.Zip(records.Skip(1)).Any(p => p.First.Rev == p.Second.Rev)) throw SyncRules.Refusal(SyncCode.Malformed);
            var id = Id(owner);
            Save(() =>
            {
                var at = CopyOf(id)?.At;
                if (at == to) return 0;   // sent again, because our answer got lost
                if (at != from) throw new SyncTroubleException(NotThere);
                ClearStaging(id);   // a snapshot that began before this is older now
                foreach (var r in records)
                {
                    if (r.Deleted) db.Exec("DELETE FROM records WHERE owner=? AND type=? AND uid=?", id, r.Type, Id(r.Uid));
                    else Put("records", id, r);
                    Line(id, r.Rev, Id(r.ChangeId), r.Type, Id(r.Uid), r.Deleted, now);
                }
                // The sender's position can be on a line that isn't a record's latest. It has to be found here as well.
                if (records.Count == 0 || records[^1].Rev != to.Rev) Line(id, to.Rev, to.ChangeId, null, null, false, now);
                LineSeen(id, seen, to, now);
                db.Exec("UPDATE owners SET rev=?, change_id=?, seen_rev=?, seen_change=?, synced_at=? WHERE owner=?", to.Rev, to.ChangeId, seen.Rev, seen.ChangeId, now, id);
                Prune(id, now);
                return 0;
            });
        }

        public void Synced(Guid owner, DateTime now) => Save(() =>
        {
            if (db.Exec("UPDATE owners SET synced_at=? WHERE owner=?", now, Id(owner)) > 0) Prune(Id(owner), now);
            return 0;
        });

        void Put(string table, string owner, ISyncRecord r)
        {
            db.Exec($"INSERT OR REPLACE INTO {table}(owner, type, uid, rev, change_id, data) VALUES(?,?,?,?,?,?)", owner, r.Type, Id(r.Uid), r.Rev, Id(r.ChangeId), SyncWire.Data(r));
            // Seen once is enough: the number was used, also if the task is deleted later or the snapshot is broken off.
            if (r.Body is SyncTask { Key: string key } && Regex.Match(key, @"\A(.+)-([0-9]{1,18})\z") is { Success: true } m)
                db.Exec("INSERT OR REPLACE INTO highest_keys(owner, prefix, highest) SELECT ?1, ?2, ?3 WHERE NOT EXISTS (SELECT 1 FROM highest_keys WHERE owner=?1 AND prefix=?2 AND highest>=?3)",
                        owner, m.Groups[1].Value, long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        }

        // The owner's change lines, kept for passing the records on. Without a type it's only a position.
        void Line(string owner, long rev, string changeId, string type, string uid, bool deleted, DateTime now) =>
            db.Exec("INSERT OR REPLACE INTO lines(owner, rev, change_id, type, uid, deleted, at) VALUES(?,?,?,?,?,?,?)", owner, rev, changeId, type, uid, deleted, now);

        // What was seen gets its place in the list too, so whoever got these records from here is recognised by it. The change's own line comes later.
        void LineSeen(string owner, SyncPosition seen, SyncPosition to, DateTime now) { if (seen.Rev > to.Rev) Line(owner, seen.Rev, seen.ChangeId, null, null, false, now); }

        // Always from the oldest on, without gaps: whoever still finds its position also finds everything after it.
        void Prune(string owner, DateTime now) =>
            // Up to where the copy ends: a line of LineSeen can be further on.
            db.Exec("DELETE FROM lines WHERE owner=? AND rev < (SELECT MAX(rev) FROM lines WHERE owner=? AND at < ? AND rev <= (SELECT rev FROM owners WHERE owner=?))", owner, owner, now - KeepLines, owner);

        // ---------------- a whole new copy ----------------
        public void BeginSnapshot(Guid owner, string id, SyncPosition at)
        {
            if (owner == Guid.Empty) throw SyncRules.Refusal(SyncCode.NotOwner);
            if (string.IsNullOrEmpty(id) || !IsPosition(at)) throw SyncRules.Refusal(SyncCode.Malformed);
            Save(() =>
            {
                ClearStaging(Id(owner));
                return db.Exec("INSERT INTO staging(owner, id, rev, change_id) VALUES(?,?,?,?)", Id(owner), id, at.Rev, at.ChangeId);
            });
        }

        void ClearStaging(string owner)
        {
            db.Exec("DELETE FROM staged WHERE owner=?", owner);
            db.Exec("DELETE FROM staging WHERE owner=?", owner);
        }

        // The snapshot being received. Only inside Save.
        (SyncPosition At, long Received) Staging(string owner, string id)
        {
            var row = db.Query("SELECT * FROM staging WHERE owner=? AND id=?", owner, id ?? "").FirstOrDefault() ??
                throw new SyncTroubleException("A part of a copy arrived without its beginning, so the copy has to be sent again.");
            return (new SyncPosition((long)row["rev"], (string)row["change_id"]), (long)row["received"]);
        }

        public void AddToSnapshot(Guid owner, string id, IReadOnlyList<ISyncRecord> records)
        {
            CheckOwner(owner, records);
            var name = Id(owner);
            Save(() =>
            {
                var at = Staging(name, id).At;
                if (records.Any(r => r.Rev <= 0 || r.Rev > at.Rev)) throw SyncRules.Refusal(SyncCode.Malformed);
                foreach (var r in records)
                    // Deleted while the owner was reading: counted, but there's nothing to keep.
                    if (r.Deleted) db.Exec("DELETE FROM staged WHERE owner=? AND type=? AND uid=?", name, r.Type, Id(r.Uid));
                    else Put("staged", name, r);
                return db.Exec("UPDATE staging SET received = received + ? WHERE owner=?", records.Count, name);
            });
        }

        public void EndSnapshot(Guid owner, string id, long count, DateTime now, SyncPosition seen = null)
        {
            var name = Id(owner);
            Save(() =>
            {
                var (at, received) = Staging(name, id);
                var last = seen ?? at;
                if (!IsSeen(last, at)) throw SyncRules.Refusal(SyncCode.Malformed);
                if (received != count) throw new SyncTroubleException("Parts of a copy are missing, so it has to be sent again.");
                db.Exec("DELETE FROM records WHERE owner=?", name);
                db.Exec("DELETE FROM lines WHERE owner=?", name);   // from another history, so nobody can go on from them
                db.Exec("INSERT INTO records(owner, type, uid, rev, change_id, data) SELECT owner, type, uid, rev, change_id, data FROM staged WHERE owner=?", name);
                db.Exec("INSERT OR REPLACE INTO owners(owner, rev, change_id, seen_rev, seen_change, copy, synced_at) VALUES(?,?,?,?,?,?,?)", name, at.Rev, at.ChangeId, last.Rev, last.ChangeId, SkreetStore.NewUid(), now);
                Line(name, at.Rev, at.ChangeId, null, null, false, now);
                LineSeen(name, last, at, now);
                ClearStaging(name);
                return 0;
            });
        }

        // ---------------- removing ----------------
        public void Remove(Guid owner) => RemoveAll(o => o == Id(owner));

        public void KeepOnly(IReadOnlyCollection<Guid> owners)
        {
            var keep = owners.Select(Id).ToHashSet();
            RemoveAll(o => !keep.Contains(o));
        }

        void RemoveAll(Func<string, bool> which) => Do(CouldNotSave, () =>
        {
            db.InTransaction(() =>
            {
                var gone = db.Query(string.Join(" UNION ", OwnerTables.Select(t => "SELECT owner FROM " + t))).Select(r => (string)r["owner"]).Where(which).ToList();
                foreach (var owner in gone) foreach (var table in OwnerTables) db.Exec($"DELETE FROM {table} WHERE owner=?", owner);
                if (gone.Count > 0) db.Exec("UPDATE stamp SET unclean=1");
                return 0;
            });
            if ((long)db.Scalar("SELECT unclean FROM stamp") != 0) Clean();
            return 0;
        });

        // secure_delete overwrites what's deleted, but not what SQLite left behind when it moved rows between pages, or what's in the -wal
        // file. So the file is written anew. The records are gone already: if this fails, the next Remove or Open does it.
        void Clean() => Try(() =>
        {
            db.Exec("VACUUM");
            if (db.Query("PRAGMA wal_checkpoint(TRUNCATE)")[0]["busy"] is 0L) db.Exec("UPDATE stamp SET unclean=0");
        });

        // ---------------- passing it on ----------------
        // Also for an owner without a copy: then After and Snapshot give null.
        public ISyncSource Source(Guid owner) => new Relay(this, owner);

        sealed class Relay(SyncReplica replica, Guid owner) : ISyncSource
        {
            public Guid Owner => owner;
            public SyncBatch After(SyncPosition p, SyncPosition seen = null) => p == null ? null : replica.Do(CouldNotRead, () => replica.After(owner, p, seen));
            public SyncSnapshot Snapshot() =>
                replica.Do(CouldNotRead, () => replica.CopyOf(Id(owner))) is { } c ? new SyncSnapshot(c.At, replica.Parts(owner, c.At, c.Copy), () => replica.Do(CouldNotRead, () => { replica.StillThere(Id(owner), c.Copy); return replica.SeenOf(Id(owner)); })) : null;
        }

        void StillThere(string owner, string copy)
        {
            if (CopyOf(owner)?.Copy != copy) throw new SyncTroubleException("The copy was replaced while it was being sent, so it has to be sent again.");
        }

        SyncBatch After(Guid owner, SyncPosition p, SyncPosition seen)
        {
            var id = Id(owner);
            bool Has(SyncPosition x) => db.Scalar("SELECT 1 FROM lines WHERE owner=? AND rev=? AND change_id=?", id, x.Rev, x.ChangeId) != null;
            if (CopyOf(id)?.At is not SyncPosition end || !Has(p) || seen != null && !Has(seen)) return null;
            if (p.Rev > end.Rev) return new SyncBatch(p, p, Array.Empty<ISyncRecord>(), seen);   // further than this copy, which was restored from a backup: it catches up first
            // Each record once, at its latest line. One more than fits, to see whether this is the end.
            var lines = db.Query("SELECT * FROM lines l WHERE owner=? AND rev > ? AND type IS NOT NULL AND NOT EXISTS (SELECT 1 FROM lines n WHERE n.owner = l.owner AND n.type = l.type AND n.uid = l.uid AND n.rev > l.rev) ORDER BY rev LIMIT ?",
                id, p.Rev, SyncWire.MaxRecords + 1);
            var records = Fill(lines, l =>
            {
                string type = (string)l["type"], uid = (string)l["uid"], data = null;
                if ((long)l["deleted"] == 0) data = DataOf(id, type, uid) ?? throw new DamagedException("A record is missing.");
                return RecordOf(type, uid, owner, (long)l["rev"], (string)l["change_id"], data);
            });
            // At the end, up to the position itself: that can be a line without a record.
            return new SyncBatch(p, records.Count == lines.Count ? end : new SyncPosition(records[^1].Rev, Id(records[^1].ChangeId)), records, SeenOf(id));
        }

        string DataOf(string owner, string type, string uid) => db.Scalar("SELECT data FROM records WHERE owner=? AND type=? AND uid=?", owner, type, uid) as string;

        // As many as fit in one message, and at least one.
        static List<ISyncRecord> Fill(List<Dictionary<string, object>> rows, Func<Dictionary<string, object>, ISyncRecord> read)
        {
            var records = new List<ISyncRecord>();
            int bytes = 0;
            foreach (var row in rows.Take(SyncWire.MaxRecords))
            {
                var r = read(row);
                if ((bytes += SyncWire.Size(r)) > SyncWire.MaxBytes && records.Count > 0) break;
                records.Add(r);
            }
            return records;
        }

        // The lock is free between two parts, so changes can come in. A record that changed after the position goes out as it is now, under the
        // position's own number, and comes again afterwards with its real one. A new copy in the meantime ends it.
        IEnumerable<IReadOnlyList<ISyncRecord>> Parts(Guid owner, SyncPosition at, string copy)
        {
            string id = Id(owner), type = "", uid = "";
            while (true)
            {
                var part = Do(CouldNotRead, () =>
                {
                    StillThere(id, copy);
                    var rows = db.Query("SELECT type, uid, rev, change_id FROM records WHERE owner=? AND (type, uid) > (?, ?) ORDER BY type, uid LIMIT ?", id, type, uid, SyncWire.MaxRecords);
                    return Fill(rows, r =>
                    {
                        bool later = (long)r["rev"] > at.Rev;
                        return RecordOf((string)r["type"], (string)r["uid"], owner, later ? at.Rev : (long)r["rev"], later ? at.ChangeId : (string)r["change_id"], DataOf(id, (string)r["type"], (string)r["uid"]));
                    });
                });
                if (part.Count == 0) yield break;
                yield return part;
                (type, uid) = (part[^1].Type, Id(part[^1].Uid));
            }
        }
    }
}
