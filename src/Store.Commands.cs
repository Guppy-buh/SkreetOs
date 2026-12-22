using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // How far a command is. The last six are final; whoever owns what it's about decides, except for Expired and Cancelled (docs/SYNC.md 7.6).
    internal enum CommandState { Waiting, Delivered, Done, Refused, NotSent, Expired, Cancelled, Unknown }

    // How a command ended. Message is for the person.
    internal sealed record CommandEnd(CommandState State, string Message)
    {
        public static CommandEnd Done(string message) => new(CommandState.Done, message);
        public static CommandEnd Refused(string why) => new(CommandState.Refused, why);
    }

    // A command on the hub's list. Args: null once it has ended, and for one that's only passed on live. Seq: the order they came in.
    internal sealed record CommandRow(long Seq, string Id, string Target, string Command, string About, string Args, bool Live, string Control, CommandState State, string Message,
                                      DateTime Created, DateTime Expires, DateTime? Ended, string Phone = null, string Pc = null)   // Phone or Pc: which one asked
    {
        public bool Open => State is CommandState.Waiting or CommandState.Delivered;
    }

    // A file that goes with a command. Path: where it is on the hub. It never leaves the hub.
    internal sealed record CommandFile(string Id, string CommandId, string Name, string Path, long Size, string Sha256);

    // Control from the phone (docs/SYNC.md 7.6; migration 9 in Store.cs).
    public sealed partial class SkreetStore
    {
        internal const int ControlSchema = 9;
        internal bool ControlReady => Version >= ControlSchema;
        internal static readonly TimeSpan KeepResults = TimeSpan.FromDays(30);   // longer than any command lives

        // ---------------- on a PC: the person's yes ----------------
        // Null is no. Every yes has another id, so a command from before "off and on again" doesn't count for the new one.
        internal string Control() => ControlReady ? Db.Scalar("SELECT control FROM sync_binding WHERE confirmed=1 AND hub_device_id IS NOT NULL") as string : null;

        // Only for the hub this PC is paired with. A yes that stands stays the same one. False: there's no hub.
        internal bool SetControl(bool on) => ControlReady && Db.Exec(
            "UPDATE sync_binding SET control=CASE WHEN ? THEN COALESCE(control, ?) END WHERE confirmed=1 AND hub_device_id IS NOT NULL", on, NewUid()) > 0;

        // ---------------- on the owner: what was started ----------------
        const string Started = "Started";

        // A command that was started when SkreetOs stopped. Whether it got through can't be known, so it's never started again.
        internal void CommandsFromBefore() => Db.Exec("UPDATE sync_command_results SET state=?, message=?, at=? WHERE state=?", CommandState.Unknown.ToString(),
            "SkreetOs closed while it was doing this. Check there before you send it again.", DateTime.UtcNow, Started);

        // Null: this id hasn't ended here.
        internal CommandEnd CommandResult(string id) => Db.Query("SELECT state, message FROM sync_command_results WHERE id=? AND state<>?", id, Started)
            .Select(r => new CommandEnd(Enum.Parse<CommandState>((string)r["state"]), r["message"] as string)).FirstOrDefault();

        // False: it was started before.
        internal bool StartCommand(string id) => Db.Exec("INSERT OR IGNORE INTO sync_command_results(id, state, at) VALUES(?,?,?)", id, Started, DateTime.UtcNow) > 0;

        // The first end stays.
        internal void EndCommand(string id, CommandEnd end) => Db.Exec(
            "INSERT INTO sync_command_results(id, state, message, at) VALUES(?,?,?,?) ON CONFLICT(id) DO UPDATE SET state=excluded.state, message=excluded.message, at=excluded.at WHERE state='" + Started + "'",
            id, end.State.ToString(), end.Message, DateTime.UtcNow);

        internal long? IdOfUid(string table, string uid) => table is "tasks" or "projects" or "needs_you" && IsUid(uid) ? Db.Scalar($"SELECT id FROM {table} WHERE uid=?", uid) as long? : null;
        internal bool HasChat(string uid) => IsUid(uid) && Db.Scalar("SELECT 1 FROM chats WHERE uid=?", uid) != null;
        internal Dictionary<long, string> Uids(string table) => table is "tasks" or "needs_you" && SyncReady
            ? Db.Query($"SELECT id, uid FROM {table} WHERE uid IS NOT NULL").ToDictionary(r => (long)r["id"], r => (string)r["uid"]) : new();
        internal string ProjectFolder(long id) => Db.Scalar("SELECT folder FROM projects WHERE id=?", id) as string;

        // ---------------- on the hub: its list ----------------
        static CommandRow CommandOf(Dictionary<string, object> r) => new((long)r["seq"], (string)r["id"], (string)r["target"], (string)r["command"], r["about"] as string, r["args"] as string, (long)r["live"] != 0,
            r["control"] as string, Enum.Parse<CommandState>((string)r["state"]), r["message"] as string, Utc(r["created_at"]), Utc(r["expires_at"]), UtcOrNull(r["ended_at"]), r["phone"] as string, r["pc"] as string);

        internal CommandRow Command(string id) => Db.Query("SELECT * FROM sync_commands WHERE id=?", id).Select(CommandOf).FirstOrDefault();
        internal List<CommandRow> OpenCommands(string target = null) => Db.Query("SELECT * FROM sync_commands WHERE state IN ('Waiting','Delivered') AND (? IS NULL OR target=?) ORDER BY seq", target, target).Select(CommandOf).ToList();
        // For the phones, or for the PC that asked, newest first: everything that's still open, and the last few that ended. That a chat was read is never news.
        internal List<CommandRow> RecentCommands(DateTime since, int most, string pc = null) => Db.Query("SELECT * FROM sync_commands WHERE command<>'chat.read' AND pc IS ? AND (state IN ('Waiting','Delivered') OR seq IN " +
            "(SELECT seq FROM sync_commands WHERE command<>'chat.read' AND pc IS ? AND ended_at >= ? ORDER BY seq DESC LIMIT ?)) ORDER BY seq DESC", pc, pc, since, most).Select(CommandOf).ToList();

        // False: there is one with that id.
        internal bool AddCommand(CommandRow c, IEnumerable<CommandFile> files) => Db.InTransaction(() =>
        {
            if (Db.Exec("INSERT OR IGNORE INTO sync_commands(id, target, command, about, args, live, control, state, created_at, expires_at, phone, pc) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
                        c.Id, c.Target, c.Command, c.About, c.Args, c.Live, c.Control, c.State.ToString(), c.Created, c.Expires, c.Phone, c.Pc) == 0) return false;
            foreach (var f in files) Db.Exec("INSERT INTO sync_command_files(id, command_id, name, path, size, sha256) VALUES(?,?,?,?,?,?)", f.Id, c.Id, f.Name, f.Path, f.Size, f.Sha256);
            return true;
        });

        // Only one that's still waiting: after that it can't be called back.
        internal bool DeliverCommand(string id) => Db.Exec("UPDATE sync_commands SET state='Delivered' WHERE id=? AND state='Waiting'", id) > 0;

        // from: only when it's in that state. Without: the owner's word, which replaces whatever the hub thought.
        internal bool FinishCommand(string id, CommandEnd end, DateTime now, CommandState? from = null) => Db.Exec(
            "UPDATE sync_commands SET state=?, message=?, args=NULL, ended_at=? WHERE id=? AND (state=? OR ? IS NULL AND state IN ('Waiting','Delivered','Expired','Cancelled'))",
            end.State.ToString(), end.Message, now, id, from?.ToString(), from?.ToString()) > 0;

        internal bool DropCommandText(string id) => Db.Exec("UPDATE sync_commands SET args=NULL WHERE id=? AND args IS NOT NULL", id) > 0;
        internal List<CommandFile> CommandFiles(string command = null) => Db.Query("SELECT * FROM sync_command_files WHERE ? IS NULL OR command_id=?", command, command)
            .Select(r => new CommandFile((string)r["id"], (string)r["command_id"], (string)r["name"], (string)r["path"], (long)r["size"], (string)r["sha256"])).ToList();
        internal void ForgetCommandFile(string id) => Db.Exec("DELETE FROM sync_command_files WHERE id=?", id);
        // That PC was removed or paired anew: what was asked of it goes. What it asked itself isn't its own any more, but keeps its id, so that never runs twice.
        internal void ForgetCommands(string device) => Db.InTransaction(() =>
        {
            Db.Exec("DELETE FROM sync_commands WHERE target=?", device);
            Db.Exec("UPDATE sync_commands SET pc=pc || ' before' WHERE pc=?", device);
            return 0;
        });

        internal string ControlOf(string deviceId) => ControlReady ? Db.Scalar("SELECT control FROM sync_computers WHERE device_id=?", deviceId) as string : null;
        internal void SetControlOf(string deviceId, string control) => Db.Exec("UPDATE sync_computers SET control=? WHERE device_id=?", control, deviceId);

        // ---------------- on the hub: which PCs may control it ----------------
        // The person's yes for one PC, given on the hub (SyncHub.Allow) and never by a PC. Every yes has another id, and pairing again makes
        // another row, so it's no again. False: no such PC.
        internal bool SetAllowed(string deviceId, bool on) => Db.Exec("UPDATE sync_computers SET allowed=CASE WHEN ? THEN COALESCE(allowed, ?) END WHERE device_id=? AND confirmed=1", on, NewUid(), deviceId) > 0;
        internal string AllowedOf(string deviceId) => Db.Scalar("SELECT allowed FROM sync_computers WHERE device_id=? AND confirmed=1", deviceId) as string;
        // The PC a yes that still stands belongs to.
        internal SyncComputerRow AllowedBy(string yes) => yes == null ? null : Db.Query(ComputerColumns + " WHERE allowed=? AND confirmed=1", yes).Select(ComputerOf).FirstOrDefault();
        internal void SetSharesText(string deviceId, bool on) => Db.Exec("UPDATE sync_computers SET shares_text=? WHERE device_id=?", on, deviceId);

        internal void PruneCommands(DateTime now)
        {
            if (!ControlReady) return;
            Db.Exec("DELETE FROM sync_command_results WHERE state<>? AND at < ?", Started, now - KeepResults);
            Db.Exec("DELETE FROM sync_commands WHERE ended_at < ? OR state='Delivered' AND created_at < ?", now - KeepResults, now - KeepResults);
        }

        // Deleted text is overwritten in the file, and doesn't stay in the log beside it either. False: something else was reading, try again.
        internal bool WipeDeleted() => Db.Query("PRAGMA wal_checkpoint(TRUNCATE)")[0]["busy"] is 0L;
        internal void OverwriteDeleted() => Db.Query("PRAGMA secure_delete=ON");
    }
}
