using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace SkreetOs
{
    // The copy made of SkreetOs's data from before profiles, before it becomes Personal (Profiles.Finish). Everything goes
    // in one new folder, ~/.skreetos-backups/before-profiles-<time> on Windows:
    //   manifest.json   written last: every file with its size and SHA-256, and the database's version and row counts
    //   data/           settings, history, saved facts, archives, daily backup
    //   config/ phone/ agent-dashboard/   where those are kept elsewhere
    // Not copied: task worktrees (git checkouts this change doesn't touch; listed in manifest.json), the hook program, and
    // the agent CLIs' own folders, which hold sign-ins and aren't changed. A link inside the data stops the backup: what it
    // leads to would be missing from a backup that passed its check.
    internal static class ProfileBackup
    {
        internal sealed class Item
        {
            public string Path { get; set; }
            public long Size { get; set; }
            public string Sha256 { get; set; }
        }

        internal sealed class Manifest
        {
            public DateTime MadeUtc { get; set; }
            public List<Item> Files { get; set; } = new();
            public long? SchemaVersion { get; set; }   // null: there was no database
            public Dictionary<string, long> Rows { get; set; } = new();
            public List<string> NotCopied { get; set; } = new();
        }

        const string ManifestName = "manifest.json", Database = "data/skreetos.db";

        internal static string RootOf(Profile p) => Platform.DataDirOf(p) + "-backups";

        // Makes the backup and returns its folder. Throws, without a finished backup, when anything can't be copied.
        public static string Make()
        {
            var root = Platform.OneFolder ? Platform.DataDir + "-backups" : RootOf(Profiles.Current);
            var name = "before-profiles-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var final = Path.Combine(root, name);
            for (int n = 2; Directory.Exists(final); n++) final = Path.Combine(root, name + "-" + n);
            var partial = final + ".partial";
            if (Directory.Exists(partial)) Directory.Delete(partial, true);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(partial);
            else Directory.CreateDirectory(partial, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try
            {
                var manifest = new Manifest { MadeUtc = DateTime.UtcNow };
                var data = Platform.DataDir;
                CopyTree(data, "data", partial, manifest, "worktrees", "hook", "install-profile.json", "skreetos.db", "skreetos.db-wal", "skreetos.db-shm");
                if (Directory.Exists(Path.Combine(data, "worktrees"))) manifest.NotCopied.Add(Path.Combine(data, "worktrees"));
                if (Platform.ConfigDir != data) CopyTree(Platform.ConfigDir, "config", partial, manifest);
                if (Platform.LocalDir != data) CopyTree(Path.Combine(Platform.LocalDir, "phone"), "phone", partial, manifest);
                if (OperatingSystem.IsWindows() && !Platform.OneFolder) CopyTree(Path.Combine(Platform.Home, ".agent-dashboard"), "agent-dashboard", partial, manifest);
                CopyDatabase(Path.Combine(data, "skreetos.db"), partial, manifest);
                using (var f = new FileStream(Path.Combine(partial, ManifestName), FileMode.CreateNew))
                {
                    JsonSerializer.Serialize(f, manifest, new JsonSerializerOptions { WriteIndented = true });
                    f.Flush(flushToDisk: true);
                }
                Directory.Move(partial, final);
                return final;
            }
            catch
            {
                try { Directory.Delete(partial, true); } catch { }
                throw;
            }
        }

        static void CopyTree(string from, string to, string backup, Manifest manifest, params string[] skipAtTop)
        {
            if (!Directory.Exists(from)) return;
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos())
            {
                if (skipAtTop.Contains(entry.Name, Platform.PathComparer)) continue;
                var name = to + "/" + entry.Name;
                if (entry.LinkTarget != null) throw new IOException(entry.FullName + " is a link, so what it leads to can't be backed up with the rest. Replace it with the real folder or file, then start SkreetOs again.");
                else if (entry is DirectoryInfo) CopyTree(entry.FullName, name, backup, manifest);
                else
                {
                    File.Copy(entry.FullName, Place(backup, name));
                    var item = Describe(backup, name);
                    if (item.Sha256 != Hash(entry.FullName)) throw new IOException(entry.FullName + " changed while it was being copied.");
                    manifest.Files.Add(item);
                }
            }
        }

        // VACUUM INTO: one consistent file, with everything that was still in the write-ahead log.
        static void CopyDatabase(string source, string backup, Manifest manifest)
        {
            if (!File.Exists(source)) return;
            var target = Place(backup, Database);
            using (var db = new SqliteDb(source))
            {
                manifest.SchemaVersion = Convert.ToInt64(db.Scalar("PRAGMA user_version"));
                foreach (var row in db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"))
                {
                    var table = (string)row["name"];
                    manifest.Rows[table] = Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM " + WinSqlite.QuoteName(table)));
                }
                db.Exec("VACUUM INTO ?", target);
            }
            using (var f = new FileStream(target, FileMode.Open, FileAccess.ReadWrite)) f.Flush(flushToDisk: true);
            manifest.Files.Add(Describe(backup, Database));
        }

        // Reads the whole backup back from disk and throws unless it's exactly what the manifest says.
        public static void Verify(string backup)
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(backup, ManifestName)))
                ?? throw new InvalidDataException("The backup's manifest is empty.");
            foreach (var item in manifest.Files)
            {
                var now = Describe(backup, item.Path);
                if (now.Size != item.Size || now.Sha256 != item.Sha256) throw new InvalidDataException("The backup's copy of " + item.Path + " is damaged.");
            }
            if (Directory.EnumerateFiles(backup, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Count() != manifest.Files.Count + 1)
                throw new InvalidDataException("The backup doesn't hold exactly the files its manifest lists.");
            if (manifest.SchemaVersion is not long version) return;
            var db = Path.Combine(backup, "data", "skreetos.db");
            string One(string sql) => WinSqlite.Query(db, sql).FirstOrDefault()?.Values.FirstOrDefault();
            if (One("PRAGMA integrity_check") != "ok") throw new InvalidDataException("The backup's database failed its integrity check.");
            if (One("PRAGMA user_version") != version.ToString()) throw new InvalidDataException("The backup's database has another version.");
            foreach (var (table, rows) in manifest.Rows)
                if (One("SELECT COUNT(*) FROM " + WinSqlite.QuoteName(table)) != rows.ToString())
                    throw new InvalidDataException($"The backup's database is missing rows in {table}.");
        }

        static string Place(string backup, string name)
        {
            var path = Local(backup, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            return path;
        }

        static string Local(string backup, string name) => Path.Combine(backup, name.Replace('/', Path.DirectorySeparatorChar));

        static Item Describe(string backup, string name)
        {
            var path = Local(backup, name);
            return new Item { Path = name, Size = new FileInfo(path).Length, Sha256 = Hash(path) };
        }

        static string Hash(string path)
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(f));
        }
    }
}
