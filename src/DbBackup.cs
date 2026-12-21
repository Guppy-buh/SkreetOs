using System;
using System.IO;
using System.Linq;

namespace SkreetOs
{
    // The optional daily copy of skreetos.db (Settings → Connections → App settings, MainWindow.Backup.cs).
    // VACUUM INTO writes one consistent file from a read snapshot, so it's safe while SkreetOs is using the database.
    // The copy is made next to the old one and checked; only a good copy replaces it.
    public static class DbBackup
    {
        public static string DefaultPath => Path.Combine(AppConfig.Dir, "backups", "skreetos.db");

        // When the copy was made (UTC), from the file itself, so a deleted copy is simply made again. Null = no copy.
        public static DateTime? LastBackup(string target)
        {
            var file = new FileInfo(target);
            return file.Exists ? file.LastWriteTimeUtc : null;
        }

        // Once per calendar day on this PC's clock. A copy dated in the future (the clock was changed) doesn't block new ones.
        public static bool IsDue(DateTime? lastUtc, DateTime nowUtc) =>
            lastUtc is not DateTime last || last.ToLocalTime().Date != nowUtc.ToLocalTime().Date;

        // overwrite: false never replaces a file that is already there.
        // Slow (disk work): call it off the UI thread. Throws when the backup fails, and then the old copy is untouched.
        public static void Run(string source, string target, bool overwrite = true)
        {
            // Opening a missing database would create an empty one.
            if (!File.Exists(source)) throw new FileNotFoundException("The database isn't there: " + source);
            Profiles.CheckDatabase(source);   // the other profile's database is never copied, or copied over
            if (IsProfileDatabase(target)) Profiles.CheckDatabase(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            var tmp = target + ".tmp";
            File.Delete(tmp);   // left over if SkreetOs was closed mid-backup; VACUUM INTO wants a new file
            try
            {
                // Its own connection: the shared one's lock would hold up the UI thread.
                using (var db = new SqliteDb(source)) db.Exec("VACUUM INTO ?", tmp);
                Verify(tmp);
                // SQLite doesn't flush a VACUUM INTO file; it must be on disk before it replaces the old copy.
                using (var f = new FileStream(tmp, FileMode.Open, FileAccess.ReadWrite)) f.Flush(flushToDisk: true);
                File.Move(tmp, target, overwrite);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }

        // False for a missing or damaged old copy, which may be replaced.
        static bool IsProfileDatabase(string file)
        {
            try { return File.Exists(file) && WinSqlite.Query(file, "PRAGMA application_id").FirstOrDefault()?.Values.FirstOrDefault() is string mark && mark != "0"; }
            catch { return false; }
        }

        // Throws unless the file is an undamaged SkreetOs database.
        public static void Verify(string file)
        {
            var check = WinSqlite.Query(file, "PRAGMA integrity_check");
            if (check.Count != 1 || check[0].Values.FirstOrDefault() != "ok")
                throw new InvalidDataException("The new copy failed its integrity check: " + (check.FirstOrDefault()?.Values.FirstOrDefault() ?? "it can't be read"));
            // An empty file passes the integrity check, but a SkreetOs database always has a schema version.
            if (WinSqlite.Query(file, "PRAGMA user_version").FirstOrDefault()?.Values.FirstOrDefault() is null or "0")
                throw new InvalidDataException("The new copy has no SkreetOs data in it.");
        }
    }
}
