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
        // Another number: the file is made again, except that 1 only lacks the chat text, and that 1 and 2 were written by a version that dropped
        // what a task waits for: their records stay to look at, and are asked for again (AskAgain). The name and the profile_id of the stamp table stay
        // the same in every version, and so does application_id, or a later version couldn't tell whose file it is.
        const int Schema = 3;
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
        // The messages of its chats (7.4). texts says which load of a chat is the one to show, and the number after its last message. Messages of
        // another load are still coming in; they take over in one step.
        const string TextTables = """
            CREATE TABLE texts(
              owner TEXT NOT NULL,
              chat TEXT NOT NULL,
              load TEXT NOT NULL,
              next INTEGER NOT NULL,
              edits INTEGER NOT NULL DEFAULT 0,
              active_at TEXT NOT NULL,
              PRIMARY KEY(owner, chat));
            CREATE TABLE messages(
              owner TEXT NOT NULL,
              chat TEXT NOT NULL,
              load TEXT NOT NULL,
              n INTEGER NOT NULL,
              data TEXT NOT NULL,
              PRIMARY KEY(owner, chat, load, n))
            """;
        static readonly string[] OwnerTables = { "owners", "records", "lines", "highest_keys", "staging", "staged", "texts", "messages" };

        static readonly TimeSpan KeepLines = TimeSpan.FromDays(30);
        const string CouldNotSave = "SkreetOs couldn't save the copy; the disk may be full.";
        const string CouldNotRead = "SkreetOs couldn't read its copy of another computer's records.";
        const string NotThere = "The copy isn't where the sender thought, so it has to go on from another place.";

        // Another number after the file had to be made again: whoever counted on what was in it has to ask anew.
        public int Generation => Volatile.Read(ref generation);
        int generation;

        // Goes up with everything that's saved or deleted, so whoever shows the copies knows when to read them again.
        public long Changes => Interlocked.Read(ref changes);
        long changes;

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
                return Look(file, "PRAGMA user_version").FirstOrDefault()?.Values.First() is "1" or "2" or "3";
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
                    foreach (var sql in Tables.Split(';').Concat(TextTables.Split(';'))) db.Exec(sql);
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
                if (opened.Scalar("PRAGMA user_version") is long version && version < Schema)
                    opened.InTransaction(() =>
                    {
                        if (version == 1) foreach (var sql in TextTables.Split(';')) opened.Exec(sql);
                        AskAgain(opened);
                        return opened.Exec("PRAGMA user_version=" + Schema);
                    });
                if (opened.Exec(DropUnfinished) > 0) opened.Exec("UPDATE stamp SET unclean=1");
                // Snapshots that were broken off.
                if (opened.Scalar("SELECT 1 FROM staging LIMIT 1") != null)
                    opened.InTransaction(() => { opened.Exec("DELETE FROM staged"); return opened.Exec("DELETE FROM staging"); });
                db = opened;
            }
            finally { if (db == null) opened.Dispose(); }
            if ((long)db.Scalar("SELECT unclean FROM stamp") != 0) Clean();
        }

        // Each copy then ends at a change its owner doesn't know, so the owner sends everything again, also to whoever gets it from here. Until
        // that's here, the records and the chat text stay as they are. The old change lines can't stay: they'd lead past this end.
        static void AskAgain(SqliteDb db)
        {
            foreach (var row in db.Query("SELECT owner, rev FROM owners"))
            {
                var (owner, rev, change) = (row["owner"], row["rev"], SkreetStore.NewUid());
                db.Exec("DELETE FROM lines WHERE owner=?", owner);
                db.Exec("INSERT INTO lines(owner, rev, change_id, deleted, at) VALUES(?,?,?,0,?)", owner, rev, change, DateTime.UtcNow);
                db.Exec("UPDATE owners SET change_id=?, seen_rev=rev, seen_change=?, copy=? WHERE owner=?", change, change, SkreetStore.NewUid(), owner);
            }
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
            Interlocked.Increment(ref changes);
            Erase(file);
            Start();
        }

        static void Try(Action action)
        {
            try { action(); } catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or DamagedException or SyncRefusedException) { }
        }

        T Save<T>(Func<T> body)
        {
            try { return Do(CouldNotSave, () => db.InTransaction(body)); }
            finally { Interlocked.Increment(ref changes); }
        }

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

        public DateTime? SyncedAt(Guid owner) => Do(CouldNotRead, () => Util.Date(db.Scalar("SELECT synced_at FROM owners WHERE owner=?", Id(owner)) as string));

        // had: what this gave before. Only what's new since then is read and filtered again, which is nearly all of the work.
        public IReadOnlyList<ISyncRecord> Records(Guid owner, IReadOnlyList<ISyncRecord> had = null) => Do(CouldNotRead, () =>
        {
            var id = Id(owner);
            var before = (had ?? Array.Empty<ISyncRecord>()).ToDictionary(r => (r.Type, Id(r.Uid), r.Rev, Id(r.ChangeId)));
            return db.Query("SELECT type, uid, rev, change_id FROM records WHERE owner=? ORDER BY type, uid", id).Select(r =>
            {
                var (type, uid, rev, change) = ((string)r["type"], (string)r["uid"], (long)r["rev"], (string)r["change_id"]);
                return before.GetValueOrDefault((type, uid, rev, change)) ?? RecordOf(type, uid, owner, rev, change, DataOf(id, type, uid));
            }).ToList();
        });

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
            CleanIfNeeded();
            return 0;
        });

        void CleanIfNeeded()
        {
            Interlocked.Increment(ref changes);
            if ((long)db.Scalar("SELECT unclean FROM stamp") == 1) Clean();
        }

        // ---------------- chat text ----------------
        public const int KeepMessages = 500, MostInOne = 200;
        public static readonly TimeSpan KeepText = TimeSpan.FromDays(30);   // after the chat was last used

        const string DropUnfinished = "DELETE FROM messages WHERE NOT EXISTS (SELECT 1 FROM texts t WHERE t.owner=messages.owner AND t.chat=messages.chat AND t.load=messages.load)";

        // Messages first, first+1, … of one load of a chat. A message with a number that's there already replaces it. start: the first ones of a
        // load that's new here; what's shown stays until more is false, and then goes in the same step.
        public void SaveText(Guid owner, Guid chat, Guid load, long first, IReadOnlyList<SyncMessage> messages, bool start, bool more, DateTime active)
        {
            if (owner == Guid.Empty || chat == Guid.Empty || load == Guid.Empty || first < 0 || first > int.MaxValue || messages.Count is 0 or > MostInOne) throw SyncRules.Refusal(SyncCode.Malformed);
            string o = Id(owner), c = Id(chat), l = Id(load);
            long next = first + messages.Count;
            Save(() =>
            {
                var shown = db.Query("SELECT load, next FROM texts WHERE owner=? AND chat=?", o, c).Select(r => ((string)r["load"], (long)r["next"])).FirstOrDefault();
                bool current = shown.Item1 == l;
                if (current)
                {
                    if (first > shown.Item2) throw new SyncTroubleException(NotThere);
                    next = Math.Max(next, shown.Item2);
                }
                else if (start) db.Exec("DELETE FROM messages WHERE owner=? AND chat=? AND load IS NOT ?", o, c, shown.Item1);
                else if (db.Scalar("SELECT MAX(n) FROM messages WHERE owner=? AND chat=? AND load=?", o, c, l) is not long last || first > last + 1) throw new SyncTroubleException(NotThere);
                for (int i = 0; i < messages.Count; i++)
                    db.Exec("INSERT OR REPLACE INTO messages(owner, chat, load, n, data) VALUES(?,?,?,?,?)", o, c, l, first + i, JsonSerializer.Serialize(messages[i], JsonSerializerOptions.Web));
                if (current || !more)
                {
                    db.Exec("INSERT INTO texts(owner, chat, load, next, active_at, edits) VALUES(?,?,?,?,?,?) ON CONFLICT(owner, chat) DO UPDATE SET load=excluded.load, next=excluded.next, edits=edits+1, active_at=excluded.active_at",
                        o, c, l, next, active, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());   // so a version never comes back after the text was deleted
                    db.Exec("DELETE FROM messages WHERE owner=? AND chat=? AND (load<>? OR n<?)", o, c, l, next - KeepMessages);
                }
                return 0;
            });
        }

        // What the owner is told is here: for each chat its load and the number of the message expected next.
        public IReadOnlyList<(Guid Chat, Guid Load, long Next)> Texts(Guid owner) => Do(CouldNotRead, () =>
            db.Query("SELECT chat, load, next FROM texts WHERE owner=?", Id(owner)).Select(r => (SyncId.FromDatabase((string)r["chat"]), SyncId.FromDatabase((string)r["load"]), (long)r["next"])).ToList());

        // Another one whenever the chat's messages changed. Only chats that have any.
        public IReadOnlyDictionary<Guid, string> TextVersions(Guid owner) => Do(CouldNotRead, () =>
            db.Query("SELECT chat, load, edits FROM texts WHERE owner=?", Id(owner)).ToDictionary(r => SyncId.FromDatabase((string)r["chat"]), r => ((string)r["load"])[..8] + "." + r["edits"]));

        public string TextVersion(Guid owner, Guid chat) => Do(CouldNotRead, () =>
            db.Query("SELECT load, edits FROM texts WHERE owner=? AND chat=?", Id(owner), Id(chat)).Select(r => ((string)r["load"])[..8] + "." + r["edits"]).FirstOrDefault());

        // The newest messages before a number (null = from the end), oldest first, and the number of the first one. Null: there's no text of this chat.
        public (long First, bool Earlier, IReadOnlyList<SyncMessage> Messages)? Text(Guid owner, Guid chat, int most, long? before = null) => Do(CouldNotRead, () =>
        {
            string o = Id(owner), c = Id(chat);
            if (db.Scalar("SELECT load FROM texts WHERE owner=? AND chat=?", o, c) is not string load) return ((long, bool, IReadOnlyList<SyncMessage>)?)null;
            var rows = db.Query("SELECT n, data FROM messages WHERE owner=? AND chat=? AND load=? AND n < ? ORDER BY n DESC LIMIT ?", o, c, load, before ?? long.MaxValue, most + 1);
            bool earlier = rows.Count > most;
            var shown = rows.Take(most).Reverse().ToList();
            try { return (shown.Count == 0 ? 0 : (long)shown[0]["n"], earlier, shown.Select(r => JsonSerializer.Deserialize<SyncMessage>((string)r["data"], JsonSerializerOptions.Web)).ToList()); }
            catch (JsonException ex) { throw new DamagedException("A stored message can't be read.", ex); }
        });

        // The person turned it off.
        public void RemoveText(Guid owner) => DeleteText(() =>
            db.Exec("DELETE FROM messages WHERE owner=?", Id(owner)) + db.Exec("DELETE FROM texts WHERE owner=?", Id(owner)));

        // Chats nobody used for so long. A first copy that's still coming in isn't in texts yet, and stays.
        public void PruneText(DateTime before) => DeleteText(() =>
            db.Exec("DELETE FROM messages WHERE EXISTS (SELECT 1 FROM texts t WHERE t.owner=messages.owner AND t.chat=messages.chat AND t.active_at < ?)", before) +
            db.Exec("DELETE FROM texts WHERE active_at < ?", before));

        // delete: how many rows went.
        void DeleteText(Func<int> delete) => Do(CouldNotSave, () =>
        {
            db.InTransaction(() =>
            {
                db.Exec("UPDATE stamp SET unclean=1 WHERE unclean=2 OR ?", delete() > 0 ? 1 : 0);
                return 0;
            });
            CleanIfNeeded();
            return 0;
        });

        // A load that was broken off with the connection.
        // unclean 2: some of it can still be in the file. That's cleaned up with the next text that's deleted, or at the next start: not
        // now, since that takes a while and the PC is waiting.
        public void DropUnfinishedText(Guid owner) => Save(() => db.Exec(DropUnfinished + " AND owner=?", Id(owner)) > 0 ? db.Exec("UPDATE stamp SET unclean=2 WHERE unclean=0") : 0);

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
