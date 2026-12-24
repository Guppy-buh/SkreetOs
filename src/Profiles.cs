using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SkreetOs
{
    public enum Profile { Personal, Work }

    // SkreetOs refused because it can't tell which profile something belongs to, or because it belongs to the other one.
    // The message says why and is meant for the person.
    public sealed class ProfileException : Exception
    {
        public ProfileException(string message, Exception inner = null) : base(message, inner) { }
    }

    // Every install is exactly one profile, Personal or Work, and the two never share anything (docs/PROFILES.md).
    //
    // The profile is written down in four places, and all of them have to agree:
    //   · the install          install-profile.json in Platform.SharedDir (older Linux builds: Platform.LegacySharedDir)
    //   · the data folder      profile.json in Platform.DataDir
    //   · the database         SQLite's application_id, so a copied database still says whose it is
    //   · config.json          ProfileId
    // Anything unmarked is from before profiles and counts as Personal: Personal adopts it, Work refuses it.
    //
    // Startup: Begin decides the profile and checks everything without writing; Finish backs up data from before
    // profiles (ProfileBackup.cs) and writes the marks. Until Begin, every profile folder in Platform.cs throws.
    public static class Profiles
    {
        const long PersonalMark = 0x536B5031, WorkMark = 0x536B5731;   // "SkP1" and "SkW1"

        static Profile? current;
        static bool ready, needsBackup;

        public static Profile Current => current ?? throw new ProfileException(
            "SkreetOs doesn't know whether this is Personal or Work, so it did nothing.");
        public static bool Ready => current != null && ready;

        // This install's own random id, which tells it apart from the profile's other computers (docs/SYNC.md 3). Kept in the install's
        // record, not the data folder, so a restored backup doesn't bring another computer's id. Null before it's known, and when it
        // can't be read or written: then this computer can't be paired, and everything else works. Never made up again over a bad one.
        public static string DeviceId { get; private set; }

        // Where this start backed up the data from before profiles, or null.
        public static string BackedUpTo { get; private set; }

        public static Profile Other(Profile p) => p == Profile.Personal ? Profile.Work : Profile.Personal;
        public static string Id(Profile p) => p == Profile.Work ? "work" : "personal";
        public static string Name(Profile p) => p.ToString();

        // "personal" or "work" in any case; null for anything else.
        public static Profile? Parse(string text) => text?.Trim().ToLowerInvariant() switch
        {
            "personal" => Profile.Personal, "work" => Profile.Work, _ => null
        };

        internal static string RecordFile => Path.Combine(Platform.SharedDir, "install-profile.json");
        // Where older Linux builds wrote it (Personal's data folder). Read once, then moved to RecordFile by Finish.
        static string LegacyRecordFile => Platform.LegacySharedDir is string dir ? Path.Combine(dir, "install-profile.json") : null;
        static string MarkFile => Path.Combine(Platform.DataDir, "profile.json");

        // ---------------- startup ----------------
        // Decides this install's profile. requested: --profile. choose: asks the person, told whether there's Personal data
        // here already; null = nobody can be asked. Writes nothing. Throws ProfileException when it isn't clear.
        public static void Begin(Profile? requested = null, Func<bool, Profile?> choose = null)
        {
            if (current != null) throw new InvalidOperationException("The profile is already decided.");
            var recorded = ReadMark(RecordFile);
            bool recordedHere = recorded != null;
            DeviceId = recordedHere && SavedDeviceId() is string saved && IsDeviceId(saved) ? saved : null;
            if (!recordedHere && LegacyRecordFile is string legacy) recorded = ReadMark(legacy);
            if (recorded is Profile r && requested is Profile q && r != q)
                throw new ProfileException($"This SkreetOs is set to {Name(r)}, so it can't start as {Name(q)}.");
            var p = recorded ?? requested ?? choose?.Invoke(HasData(Profile.Personal)) ?? throw new ProfileException(
                "SkreetOs hasn't been told whether it is Personal or Work, so it didn't start.");
            if (recorded == null && !Platform.OneFolder && HasData(Other(p)))
                throw new ProfileException($"This computer account already has {Name(Other(p))} data ({Platform.DataDirOf(Other(p))}), so SkreetOs can't be set to {Name(p)} here. " +
                    "One computer account holds one profile." + (p == Profile.Work ? " Data from before profiles counts as Personal." : ""));
            current = p;
            try
            {
                var marked = ReadMark(MarkFile);
                if (marked is Profile m && m != p) throw Belongs(Platform.DataDir, m);
                bool unmarked = marked == null && HasData(p);
                if (unmarked && p == Profile.Work) throw Unmarked(Platform.DataDir);
                var config = Path.Combine(Platform.ConfigDir, "config.json");
                if (File.Exists(config)) CheckConfig(ReadConfigProfile(config), config);
                var db = Path.Combine(Platform.DataDir, "skreetos.db");
                if (File.Exists(db)) CheckDatabase(db);
                Accounts.Apply();
                needsBackup = unmarked;
                ready = recordedHere && marked != null;
            }
            catch
            {
                Accounts.Restore();
                current = null;
                throw;
            }
        }

        // Backs up and adopts data from before profiles, then writes the marks; the install's comes last, so an
        // interrupted start is simply done again. Nothing is marked unless the backup was made and checked.
        public static void Finish()
        {
            var p = Current;
            if (ready) { AddDeviceId(p); return; }
            try
            {
                if (needsBackup)
                {
                    var backup = ProfileBackup.Make();
                    ProfileBackup.Verify(backup);
                    BackedUpTo = backup;
                }
                var file = Path.Combine(Platform.DataDir, "skreetos.db");
                if (File.Exists(file))
                    using (var db = new SqliteDb(file)) ClaimDatabase(db, file);
                WriteMark(MarkFile, p);
                DeviceId ??= NewDeviceId();
                WriteMark(RecordFile, p, DeviceId);
                MoveLegacyRecord();
                ready = true;
            }
            catch (Exception ex)
            {
                Accounts.Restore();
                current = null;
                if (ex is ProfileException) throw;
                throw new ProfileException(needsBackup && BackedUpTo == null
                    ? "SkreetOs couldn't make a checked backup of your data, so it didn't turn it into Personal data and didn't start. Your data is where it was. " + ex.Message
                    : $"SkreetOs couldn't finish setting itself to {Name(p)}, so it didn't start. {ex.Message}", ex);
            }
        }

        static string NewDeviceId() => Guid.NewGuid().ToString("N");
        internal static bool IsDeviceId(string s) => Guid.TryParseExact(s, "N", out var id) && id != Guid.Empty;

        // The record's deviceId as it's written, "" when it's there but isn't text, or null when there is none.
        static string SavedDeviceId()
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(RecordFile));
                return !doc.RootElement.TryGetProperty("deviceId", out var id) ? null : id.ValueKind == JsonValueKind.String ? id.GetString() : "";
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return ""; }
        }

        // For an install recorded by a build from before device ids. Failing doesn't stop SkreetOs: only pairing needs it.
        static void AddDeviceId(Profile p)
        {
            if (DeviceId != null || SavedDeviceId() != null) return;
            var id = NewDeviceId();
            try { WriteMark(RecordFile, p, id); DeviceId = id; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // The record has been written at its own place: remove an older Linux build's copy from Personal's data folder, and
        // that folder too when nothing else is in it (a Work install made it only for the record).
        static void MoveLegacyRecord()
        {
            if (LegacyRecordFile is not string legacy || !File.Exists(legacy)) return;
            File.Delete(legacy);
            try { if (!Directory.EnumerateFileSystemEntries(Platform.LegacySharedDir).Any()) Directory.Delete(Platform.LegacySharedDir); }
            catch (IOException) { }
        }

        // For anything that writes or starts something: the profile is decided and its folders are marked.
        internal static Profile Required()
        {
            var p = Current;
            return ready ? p : throw new ProfileException($"SkreetOs isn't set up as {Name(p)} yet. Start it normally once first.");
        }

        // True when this profile has anything of SkreetOs's on this computer account.
        internal static bool HasData(Profile p)
        {
            string data = Platform.OneFolder ? Platform.SharedDir : Platform.DataDirOf(p),
                   config = Platform.OneFolder ? data : Platform.ConfigDirOf(p),
                   local = Platform.OneFolder ? data : Platform.LocalDirOf(p);
            static bool Any(string path) => File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
            return Any(Path.Combine(config, "config.json")) || Any(Path.Combine(local, "phone"))
                || new[] { "profile.json", "skreetos.db", "context", "worktrees", "archives", "backups", "accounts", "new-task-drafts.json" }.Any(n => Any(Path.Combine(data, n)))
                || p == Profile.Personal && !Platform.OneFolder && OperatingSystem.IsWindows() && File.Exists(Path.Combine(Platform.Home, ".agent-dashboard", "config.json"));
        }

        // ---------------- marks ----------------
        static Profile? ReadMark(string file)
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Unclear(file, ex); }
            try
            {
                using var doc = JsonDocument.Parse(text);
                return (doc.RootElement.ValueKind == JsonValueKind.Object ? Parse(Util.Str(doc.RootElement, "profile")) : null) ?? throw Unclear(file);
            }
            catch (JsonException ex) { throw Unclear(file, ex); }
        }

        static void WriteMark(string file, Profile p, string deviceId = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var tmp = file + ".tmp";
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (deviceId == null) JsonSerializer.Serialize(f, new { profile = Id(p), since = DateTime.UtcNow });
                else JsonSerializer.Serialize(f, new { profile = Id(p), since = DateTime.UtcNow, deviceId });
                f.Flush(flushToDisk: true);
            }
            File.Move(tmp, file, true);
        }

        static ProfileException Unclear(string file, Exception inner = null) =>
            new($"SkreetOs can't tell which profile this is: {file} can't be read or doesn't name a profile SkreetOs knows. Nothing was opened.", inner);
        static ProfileException Belongs(string what, Profile to) =>
            new($"{what} belongs to {Name(to)}, and this SkreetOs is {Name(Other(to))}. Nothing was opened.");
        static ProfileException Unmarked(string what) =>
            new($"{what} doesn't say which profile it belongs to, which counts as Personal, and this SkreetOs is Work. Nothing was opened.");

        // ---------------- config.json ----------------
        static string ReadConfigProfile(string file)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                return doc.RootElement.ValueKind == JsonValueKind.Object ? Util.Str(doc.RootElement, nameof(AppConfig.ProfileId)) : null;
            }
            catch (JsonException) { return Id(Current); }   // damaged: AppConfig.Load keeps a copy and starts fresh, in this profile's folder
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Unclear(file, ex); }
        }

        internal static void CheckConfig(string profileId, string file)
        {
            var p = Current;
            if (profileId == null) { if (p == Profile.Work) throw Unmarked(file); return; }
            var mine = Parse(profileId) ?? throw Unclear(file);
            if (mine != p) throw Belongs(file, mine);
        }

        // ---------------- databases ----------------
        static void CheckMark(long mark, bool empty, string file)
        {
            var p = Current;
            if (mark == (p == Profile.Work ? WorkMark : PersonalMark)) return;
            if (mark is PersonalMark or WorkMark) throw Belongs(file, Other(p));
            if (mark != 0) throw Unclear(file);
            if (!empty && p == Profile.Work) throw Unmarked(file);
        }

        // Refuses a database of the other profile, without writing to it.
        internal static void CheckDatabase(string file)
        {
            long mark, parts;
            try
            {
                mark = long.Parse(WinSqlite.Query(file, "PRAGMA application_id")[0].Values.First());
                parts = long.Parse(WinSqlite.Query(file, "SELECT COUNT(*) AS n FROM sqlite_master")[0]["n"]);
            }
            catch (Exception ex) { throw new ProfileException($"SkreetOs can't read {file}, so it can't tell which profile it belongs to. {ex.Message}", ex); }
            CheckMark(mark, parts == 0, file);
        }

        // The same, before anything in it is changed; then marks a new database, or one from before profiles.
        internal static void ClaimDatabase(SqliteDb db, string file)
        {
            var p = Current;
            var mark = Convert.ToInt64(db.Scalar("PRAGMA application_id") ?? 0L);
            CheckMark(mark, Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM sqlite_master")) == 0, file);
            if (mark == 0) db.Exec("PRAGMA application_id=" + (p == Profile.Work ? WorkMark : PersonalMark));
        }

        // The profile a database says it belongs to; null when it's unmarked or says something else.
        internal static Profile? StampOf(SqliteDb db) => Convert.ToInt64(db.Scalar("PRAGMA application_id") ?? 0L) switch
        {
            PersonalMark => Profile.Personal, WorkMark => Profile.Work, _ => null
        };

        // ---------------- folders and launches ----------------
        // The other profile's folders, at their usual places.
        static IEnumerable<string> ForeignFolders()
        {
            var other = Other(Current);
            yield return Platform.DataDirOf(other);
            yield return Platform.ConfigDirOf(other);
            yield return ProfileBackup.RootOf(other);
            if (other == Profile.Work) { yield return Platform.LocalDirOf(other); yield break; }
            yield return Path.Combine(Platform.LocalDirOf(other), "phone");   // the rest of that folder is the install's (hook, voices)
            foreach (var dir in new[] { ".agent-dashboard", ".claude", ".codex", ".gemini" }) yield return Path.Combine(Platform.Home, dir);
            foreach (var dir in Accounts.PersonalOpenCode()) yield return dir;
        }

        // Why this profile may not use a folder, or null when it may. orAbove: also refuse a folder that contains one of the
        // other profile's, for anything that reads everything inside it.
        public static string Refusal(string path, bool orAbove = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string real;
            try { real = Real(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
            { return $"SkreetOs can't tell which profile {path} belongs to ({ex.Message.TrimEnd('.')})."; }
            foreach (var folder in ForeignFolders())
            {
                string foreign;
                try { foreign = Real(folder); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { foreign = Path.GetFullPath(folder); }
                if (Inside(real, foreign) || orAbove && Inside(foreign, real))
                    return $"{path} holds {Name(Other(Current))} data, and this SkreetOs is {Name(Current)}.";
            }
            return null;
        }

        public static void CheckFolder(string path)
        {
            if (Refusal(path) is string why) throw new ProfileException(why + " It wasn't used.");
        }

        // An agent's working folder: not the other profile's, and for Work not the home folder itself, where the agent would
        // read Personal's ~/.claude and ~/.codex as its project's settings.
        public static void CheckAgentFolder(string path)
        {
            CheckFolder(path);
            if (Current == Profile.Work && !string.IsNullOrWhiteSpace(path) &&
                string.Equals(Platform.TrimEnd(Path.GetFullPath(path)), Platform.TrimEnd(Path.GetFullPath(Platform.Home)), Platform.PathComparison))
                throw new ProfileException($"An agent working in {path} would read Personal's settings there (.claude, .codex). Pick a project folder instead.");
        }

        // Call before starting an agent CLI: its folder and its account folders must be this profile's.
        public static void CheckLaunch(ProcessStartInfo psi)
        {
            Required();
            CheckAgentFolder(psi.WorkingDirectory);
            Accounts.Check(name => psi.UseShellExecute ? Environment.GetEnvironmentVariable(name) : psi.Environment.TryGetValue(name, out var v) ? v : null);
            Accounts.Create();
        }

        // The same for a terminal, which takes SkreetOs's own environment.
        public static void CheckTerminal(string folder)
        {
            Required();
            CheckFolder(folder);
            Accounts.Check(Environment.GetEnvironmentVariable);
            Accounts.Create();
        }

        static bool Inside(string path, string folder) =>
            string.Equals(Platform.TrimEnd(path), Platform.TrimEnd(folder), Platform.PathComparison) ||
            path.StartsWith(Platform.TrimEnd(folder) + Path.DirectorySeparatorChar, Platform.PathComparison);

        // The full path with links and junctions followed, so a link can't lead into the other profile.
        static string Real(string path)
        {
            var full = Platform.TrimEnd(Path.GetFullPath(path));
            for (int hops = 0; hops < 32; hops++)
            {
                string link = null, target = null;
                for (var at = full; at != null && at != Path.GetPathRoot(at); at = Path.GetDirectoryName(at))
                {
                    if ((Directory.Exists(at) ? (FileSystemInfo)new DirectoryInfo(at) : new FileInfo(at)).LinkTarget is not string to) continue;
                    link = at;
                    target = Path.GetFullPath(to, Path.GetDirectoryName(at));
                    break;
                }
                if (link == null) return full;
                full = Platform.TrimEnd(target) + full.Substring(link.Length);
            }
            throw new IOException("too many links");
        }

        // ---------------- tests ----------------
        internal static void UseForTests(Profile p) { Reset(); current = p; ready = true; }
        internal static void Reset() { Accounts.Restore(); current = null; ready = needsBackup = false; BackedUpTo = DeviceId = null; }
    }
}
