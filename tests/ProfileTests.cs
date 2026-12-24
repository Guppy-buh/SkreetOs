using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using SkreetOs;

// Personal and Work (Profiles.cs): nothing crosses between them, data from before profiles becomes Personal only after a
// checked backup, and anything unclear is refused. Everything happens in stand-in home folders under the test's scratch
// folder; your own data is never touched. Also compiled into the Linux checks (linux/tests), where the paths are Linux's.
static class ProfileTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Profiles: " + message);
    }

    // The refusal's message; a failed check when nothing was refused.
    static string Refused(Action action, string what)
    {
        try { action(); }
        catch (ProfileException ex) { return ex.Message; }
        throw new InvalidOperationException("Profiles: not refused: " + what);
    }

    static readonly string[] Variables = { "CLAUDE_CONFIG_DIR", "CODEX_HOME", "GEMINI_CLI_HOME" };

    // host: makes a phone web app host, to check the sign-in cookies (null = skip that part).
    public static async Task Run(string temp, Func<IRemoteHost> host = null)
    {
        var folder = Platform.OneFolderPath;
        var variables = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var v in Variables) Environment.SetEnvironmentVariable(v, null);
            Platform.UseFolder(null);
            AppConfig.FilePath = null;
            ContextStore.UseFolder(null);
            Git.WorktreeRoot = null;
            WorktreeArchive.Root = null;

            var home = Directory.CreateDirectory(Path.Combine(temp, "profiles", "home pc")).FullName;
            Platform.UseHome(home);
            var claude = new PaneState { Tool = "claude" };
            var readOnly = new PaneState { Tool = "codex", Permission = "read-only" };
            var saved = new[] { claude, readOnly };
            var workPanes = PaneState.Startup(saved, Profile.Work, 3);
            var provider = Providers.Get(Providers.DefaultChat(Profile.Work));
            Check(provider.Id == "codex" && provider.FixedDefaultModel == "gpt-6.3-astra"
                && provider.FixedDefaultEffort == "medium" && provider.DefaultPermission == "workspace-write", "Work chat defaults");
            Check(workPanes.Count == 3 && workPanes[0].Tool == provider.Id && workPanes.Skip(1).SequenceEqual(saved), "keep existing chats");
            Check(PaneState.Startup(saved.Append(workPanes[0]), Profile.Work, 4).SequenceEqual(workPanes), "reuse Work chat");
            Check(PaneState.Startup(saved, Profile.Work, 2).SequenceEqual(saved), "respect pane limit");
            Check(Providers.DefaultChat(Profile.Personal) == "claude" && PaneState.Startup(saved, Profile.Personal, 3).SequenceEqual(saved), "Personal chat defaults");
            Unclear(home);
            var personalDb = Migration(home);
            Restart();
            CorruptMarks();
            DeviceIds();

            var linked = Directory.CreateDirectory(Path.Combine(temp, "profiles", "linked pc")).FullName;
            Platform.UseHome(linked);
            LinkInData(linked);

            if (!OperatingSystem.IsWindows())
            {
                var older = Directory.CreateDirectory(Path.Combine(temp, "profiles", "older linux pc")).FullName;
                Platform.UseHome(older);
                LegacyRecord();
            }

            var work = Directory.CreateDirectory(Path.Combine(temp, "profiles", "work pc")).FullName;
            Platform.UseHome(work);
            WorkStart(work);
            NothingCrosses(work, personalDb);
            if (host != null) await Cookies(host);
            OneAccountOneProfile();
            Links(work);
        }
        finally
        {
            Profiles.Reset();
            foreach (var (v, value) in variables) Environment.SetEnvironmentVariable(v, value);
            Platform.UseHome(null);
            Platform.UseFolder(folder);
            Profiles.UseForTests(Profile.Personal);
        }
    }

    // ---------------- nobody said which profile ----------------
    static void Unclear(string home)
    {
        Profiles.Reset();
        Refused(() => Profiles.Begin(), "no profile given and nobody to ask");
        Refused(() => Profiles.Begin(choose: _ => null), "the question was closed without an answer");
        Refused(() => _ = Platform.DataDir, "a profile folder without a profile");
        Refused(() => AppConfig.Load(), "settings without a profile");
        Refused(() => new SkreetStore(Path.Combine(home, "x.db")).Dispose(), "a database without a profile");
        Refused(() => new AppConfig().Save(), "saving settings without a profile");
        Refused(() => Profiles.CheckFolder(home), "a folder check without a profile");
        Refused(() => CliLauncher.Prepare(new ProcessStartInfo("claude") { UseShellExecute = false }), "starting an agent CLI without a profile");
        Check(!Directory.EnumerateFileSystemEntries(home).Any(), "nothing is written while the profile is unclear");
    }

    // ---------------- data from before profiles becomes Personal, after a checked backup ----------------
    static string Migration(string home)
    {
        // What an older SkreetOs left: settings, history, saved facts, a phone upload, a worktree.
        string data = Platform.DataDirOf(Profile.Personal), config = Path.Combine(Platform.ConfigDirOf(Profile.Personal), "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config));
        File.WriteAllText(config, """{ "Theme": "SkreetOs", "MaxAgents": 3 }""");
        Directory.CreateDirectory(Path.Combine(data, "context"));
        File.WriteAllText(Path.Combine(data, "context", "user.md"), "- I like tabs\n");
        var phone = Directory.CreateDirectory(Path.Combine(Platform.LocalDirOf(Profile.Personal), "phone", "0123")).FullName;
        File.WriteAllBytes(Path.Combine(phone, "photo.jpg"), new byte[] { 1, 2, 3 });
        Directory.CreateDirectory(Path.Combine(data, "worktrees", "repo-1", "APP-001"));
        File.WriteAllText(Path.Combine(data, "worktrees", "repo-1", "APP-001", "a.txt"), "work in progress");
        var db = Path.Combine(data, "skreetos.db");
        Profiles.UseForTests(Profile.Personal);
        using (var store = new SkreetStore(db))   // a database as an older SkreetOs made it: the right schema, no profile mark
        {
            var project = store.ProjectFor(home);
            store.CreateTask(project, "Fix the tab order");
            store.CreateTask(project, "Write the release notes");
            store.Db.Exec("PRAGMA application_id=0");
        }
        Profiles.Reset();
        var before = Snapshot(home);

        // Work can't take this account over: the data here counts as Personal.
        bool? told = null;
        var why = Refused(() => Profiles.Begin(choose: personalData => { told = personalData; return Profile.Work; }), "Work on an account with Personal data");
        Check(told == true && why.Contains("Personal data"), "the question says there is Personal data, and the refusal says why: " + why);
        Refused(() => Profiles.Begin(Profile.Work), "--profile work on an account with Personal data");
        Check(Same(before, Snapshot(home)), "a refused start changes nothing");

        // A backup that can't be made: nothing is marked, and everything is exactly as it was.
        if (OperatingSystem.IsWindows())   // a file nobody else may open; Linux has no such lock
        {
            Profiles.Begin(Profile.Personal);
            using (new FileStream(Path.Combine(data, "context", "user.md"), FileMode.Open, FileAccess.Read, FileShare.None))
                Check(Refused(Profiles.Finish, "a migration whose backup failed").Contains("backup"), "the refusal names the backup");
            Check(Same(before, Snapshot(home)), "a failed backup leaves everything as it was, with no half backup");
            Check(!Profiles.Ready && !File.Exists(Path.Combine(data, "profile.json")), "and nothing is marked Personal");
        }

        // The real thing.
        Profiles.Begin(choose: personalData => personalData ? Profile.Personal : null);
        Check(Profiles.Current == Profile.Personal && !Profiles.Ready, "Personal, not set up yet");
        Refused(() => new SkreetStore(db).Dispose(), "opening the database before the backup");
        Profiles.Finish();
        var backup = Profiles.BackedUpTo;
        Check(Profiles.Ready && backup != null && Directory.Exists(backup) && !backup.EndsWith(".partial"), "migrated, with a backup: " + backup);
        Check(!backup.StartsWith(data + Path.DirectorySeparatorChar), "the backup is outside the folder it copies");
        ProfileBackup.Verify(backup);
        Check(File.ReadAllText(Path.Combine(backup, "data", "context", "user.md")) == "- I like tabs\n", "the backup has the saved facts");
        Check(File.ReadAllText(Path.Combine(backup, OperatingSystem.IsWindows() ? "data" : "config", "config.json")).Contains("MaxAgents"), "and the settings");
        Check(File.Exists(Path.Combine(backup, OperatingSystem.IsWindows() ? "phone" : Path.Combine("data", "phone"), "0123", "photo.jpg")), "and the phone upload");
        Check(!Directory.Exists(Path.Combine(backup, "data", "worktrees")) && File.ReadAllText(Path.Combine(backup, "manifest.json")).Contains("worktrees"),
              "worktrees aren't copied, and the manifest says so");
        var copy = Path.Combine(backup, "data", "skreetos.db");
        Check(WinSqlite.Query(copy, "SELECT COUNT(*) AS n FROM tasks")[0]["n"] == "2" && WinSqlite.Query(copy, "PRAGMA application_id")[0].Values.Single() == "0",
              "the backup's database is the one from before, unmarked, with every task");

        // Everything is where it was, and now says it's Personal.
        Check(File.ReadAllText(config).Contains("MaxAgents") && File.ReadAllText(Path.Combine(data, "context", "user.md")) == "- I like tabs\n", "the data stayed where it was");
        Check(File.Exists(Path.Combine(data, "worktrees", "repo-1", "APP-001", "a.txt")), "worktrees too");
        Check(WinSqlite.Query(db, "PRAGMA application_id")[0].Values.Single() == "1399541809", "the database says Personal");
        Check(Platform.DataDir == data && AppConfig.FilePath == config, "Personal keeps the folders SkreetOs always used");
        var settings = AppConfig.Load();
        Check(settings.MaxAgents == 3 && settings.ProfileId == "personal", "the settings load, as Personal");
        settings.Save();
        Check(File.ReadAllText(config).Contains("\"ProfileId\": \"personal\""), "saved settings say Personal");
        using (var store = new SkreetStore(db))
            Check(store.Db.Query("SELECT title FROM tasks").Count == 2, "and the history is all there");
        Check(Accounts.Claude == Path.Combine(home, ".claude") && Accounts.Codex == Path.Combine(home, ".codex") && Accounts.Gemini == Path.Combine(home, ".gemini")
              && Accounts.ClaudeJson == Path.Combine(home, ".claude.json"), "Personal uses the CLIs' own folders, so nobody signs in again");
        Check(Variables.All(v => Environment.GetEnvironmentVariable(v) == null), "and leaves their variables alone");

        // A damaged backup is caught.
        var damaged = Path.Combine(backup, "data", "context", "user.md");
        File.WriteAllText(damaged, "- I like spaces\n");
        Check(Fails(() => ProfileBackup.Verify(backup)), "a changed copy fails the check");
        File.WriteAllText(damaged, "- I like tabs\n");
        File.WriteAllText(Path.Combine(backup, "extra.txt"), "x");
        Check(Fails(() => ProfileBackup.Verify(backup)), "so does a file the manifest doesn't list");
        File.Delete(Path.Combine(backup, "extra.txt"));
        ProfileBackup.Verify(backup);
        return db;
    }

    // ---------------- the next start ----------------
    static void Restart()
    {
        Profiles.Reset();
        Profiles.Begin(choose: _ => throw new InvalidOperationException("asked again"));
        Check(Profiles.Current == Profile.Personal && Profiles.Ready, "the next start knows it's Personal without asking");
        Profiles.Finish();
        Check(Profiles.BackedUpTo == null, "and makes no second backup");
        Profiles.Reset();
        Check(Refused(() => Profiles.Begin(Profile.Work), "--profile work on a Personal install").Contains("set to Personal"), "an install can't change profile");
    }

    // ---------------- which computer this is (docs/SYNC.md 3) ----------------
    static void DeviceIds()
    {
        var record = Profiles.RecordFile;
        void Start() { Profiles.Reset(); Profiles.Begin(); }
        Start();
        var id = Profiles.DeviceId;
        Check(Guid.TryParseExact(id, "N", out _), "a set-up install has a device id, known before anything else starts: " + id);
        Profiles.Finish();
        Start();
        Check(Profiles.DeviceId == id, "it stays the same");

        // Set up by a build from before device ids. The previous build only reads "profile", so it can read the new record too.
        File.WriteAllText(record, """{"profile":"personal","since":"2026-12-19T10:00:00Z"}""");
        Start();
        Check(Profiles.DeviceId == null && Profiles.Ready, "none yet, and SkreetOs works");
        Profiles.Finish();
        var added = Profiles.DeviceId;
        Start();
        Check(added != null && added != id && Profiles.DeviceId == added && Profiles.Current == Profile.Personal, "the first start adds one");

        // One that can't be read isn't replaced: this computer would silently become another one.
        foreach (var bad in new[] { "\"\"", "\"mine\"", "7", "null", "\"" + new string('0', 32) + "\"" })
        {
            var text = $"{{\"profile\":\"personal\",\"deviceId\":{bad}}}";
            File.WriteAllText(record, text);
            Start();
            Profiles.Finish();
            Check(Profiles.DeviceId == null && Profiles.Ready && File.ReadAllText(record) == text, "an unclear device id is no device id: " + bad);
        }

        // A record that can't be written doesn't stop SkreetOs.
        File.WriteAllText(record, """{"profile":"personal"}""");
        Directory.CreateDirectory(record + ".tmp");
        Start();
        Profiles.Finish();
        Check(Profiles.DeviceId == null && Profiles.Ready, "without a place to keep it there is none");
        Directory.Delete(record + ".tmp");
        Start();
        Profiles.Finish();
        Check(Profiles.DeviceId != null, "and the next start makes it");
    }

    static void CorruptMarks()
    {
        var record = Profiles.RecordFile;
        var good = File.ReadAllText(record);
        foreach (var bad in new[] { "", "{}", """{"profile":"both"}""", """{"profile":""}""", "not json", "[\"personal\"]" })
        {
            File.WriteAllText(record, bad);
            Profiles.Reset();
            Check(Refused(() => Profiles.Begin(Profile.Personal), "an install mark " + bad).Contains("can't tell which profile"), "an unreadable install mark is unclear: " + bad);
        }
        File.WriteAllText(record, good);
        var mark = Path.Combine(Platform.DataDirOf(Profile.Personal), "profile.json");
        var goodMark = File.ReadAllText(mark);
        File.WriteAllText(mark, """{"profile":"work"}""");
        Profiles.Reset();
        Check(Refused(() => Profiles.Begin(), "a Personal install whose folder says Work").Contains("belongs to Work"), "the folder's mark has to agree");
        File.WriteAllText(mark, goodMark);
        Profiles.Reset();
        Profiles.Begin();
    }

    // ---------------- an install record from an older Linux build ----------------
    // Older Linux builds wrote install-profile.json into ~/.local/share/skreetos, which is Personal's data folder, even for
    // Work. Such an install still starts as what it was, and its record moves to its own folder, out of Personal's.
    static void LegacyRecord()
    {
        Profiles.Reset();
        Profiles.Begin(Profile.Work);
        Profiles.Finish();
        var personal = Platform.DataDirOf(Profile.Personal);
        Check(!Profiles.RecordFile.StartsWith(personal + Path.DirectorySeparatorChar), "the install record isn't in Personal's folder: " + Profiles.RecordFile);
        var legacy = Path.Combine(personal, "install-profile.json");
        Directory.CreateDirectory(personal);
        File.Move(Profiles.RecordFile, legacy);

        Profiles.Reset();
        Profiles.Begin(choose: _ => throw new InvalidOperationException("asked again"));
        Check(Profiles.Current == Profile.Work && !Profiles.Ready, "an older build's record is still read, and gets moved");
        Profiles.Reset();
        Check(Refused(() => Profiles.Begin(Profile.Personal), "--profile personal on an older Work install").Contains("set to Work"), "and still can't change profile");
        Profiles.Reset();
        Profiles.Begin();
        Profiles.Finish();
        Check(File.Exists(Profiles.RecordFile) && !File.Exists(legacy), "the record moved to its own folder");
        Check(!Directory.Exists(personal), "and the Personal folder it made is gone");
        Profiles.Reset();
        Profiles.Begin();
        Check(Profiles.Current == Profile.Work && Profiles.Ready, "the next start is ready at once");
    }

    // ---------------- a Work computer ----------------
    static void WorkStart(string work)
    {
        Profiles.Reset();
        Profiles.Begin(choose: personalData => personalData ? null : Profile.Work);
        Profiles.Finish();
        var data = Platform.DataDirOf(Profile.Work);
        Check(Profiles.Current == Profile.Work && Profiles.Ready && Profiles.BackedUpTo == null, "a fresh Work install");
        Check(Platform.DataDir == data && data != Platform.DataDirOf(Profile.Personal) && data.EndsWith("-work"), "Work has its own data folder: " + data);
        static bool Under(string path, string folder) => path.StartsWith(folder + Path.DirectorySeparatorChar);
        Check(Under(AppConfig.FilePath, Platform.ConfigDirOf(Profile.Work)) && Under(SkreetStore.DefaultPath, data) && Under(ContextStore.Dir, data)
              && Under(Git.WorktreeRoot, data) && Under(WorktreeArchive.Root, data) && Under(DbBackup.DefaultPath, data) && Under(NewTaskDraftStore.DefaultPath, data),
              "settings, history, facts, worktrees, archives, backups and drafts are all Work's");
        Check(Platform.LocalDir == Platform.LocalDirOf(Profile.Work) && Platform.LocalDir != Platform.LocalDirOf(Profile.Personal), "phone uploads are Work's");
        Check(Platform.TempDir != Path.Combine(Path.GetTempPath(), "SkreetOs"), "pasted pictures go to Work's own temporary folder");

        var accounts = Path.Combine(data, "accounts");
        Check(Under(Accounts.Claude, accounts) && Under(Accounts.Codex, accounts) && Under(Accounts.Gemini, accounts)
              && Under(Accounts.ClaudeJson, accounts) && Under(Accounts.OpenCodeData, accounts) && Under(Accounts.OpenCodeConfig, accounts),
              "Work's agent CLIs keep sign-ins, settings and chats in Work's own folders");
        Check(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") == Accounts.Claude && Environment.GetEnvironmentVariable("CODEX_HOME") == Accounts.Codex
              && Path.Combine(Environment.GetEnvironmentVariable("GEMINI_CLI_HOME"), ".gemini") == Accounts.Gemini, "and everything SkreetOs starts inherits them");
        foreach (var s in Scanner.Sources) Check(Under(s.DefaultPath, accounts) || s.DefaultPath == Accounts.Claude, s.Id + " reads Work's chats only: " + s.DefaultPath);
        Check(Under(AgentProfiles.Folder("claude"), accounts) && Under(AgentProfiles.Folder("codex"), accounts), "your agent files are Work's");

        Profiles.CheckLaunch(new ProcessStartInfo("claude") { UseShellExecute = false, WorkingDirectory = Directory.CreateDirectory(Path.Combine(work, "projects", "report")).FullName });
        Check(Directory.Exists(Accounts.Claude) && Directory.Exists(Accounts.Codex), "Work's account folders exist once something starts");

        using (var store = new SkreetStore(SkreetStore.DefaultPath))
            store.CreateTask(store.ProjectFor(work), "Quarterly report");
        Check(WinSqlite.Query(SkreetStore.DefaultPath, "PRAGMA application_id")[0].Values.Single() == "1399543601", "Work's database says Work");

        // Before the sync migration: Work's backup is Work's, and a Personal database is neither copied nor changed.
        string Version4(string name, long mark)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(data, name)).FullName, "skreetos.db");
            using var db = new SqliteDb(file);
            foreach (var stmt in SkreetStore.Migrations.Take(4).SelectMany(m => m.Split(';'))) if (stmt.Trim() != "") db.Exec(stmt);
            db.Exec("PRAGMA user_version=4");
            db.Exec("PRAGMA application_id=" + mark);
            return file;
        }
        var old = Version4("version 4", 1399543601);
        using (var store = new SkreetStore(old)) Check(store.SyncReady, "Work's database migrates");
        var copy = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(old), "backups"), "*.db").Single();
        Check(WinSqlite.Query(copy, "PRAGMA application_id")[0].Values.Single() == "1399543601", "its backup says Work");
        foreach (var end in new[] { "", "-wal", "-shm" }) File.Delete(old + end);
        File.Copy(copy, old);
        using (var store = new SkreetStore(old)) Check(store.SyncReady, "and can be put back in Work");
        old = Version4("version 4 personal", 1399541809);
        Refused(() => new SkreetStore(old).Dispose(), "migrating Personal's database in Work");
        Check(!Directory.Exists(Path.Combine(Path.GetDirectoryName(old), "backups")) && WinSqlite.Query(old, "PRAGMA user_version")[0].Values.Single() == "4", "it isn't copied or changed");
        var settings = AppConfig.Load();
        Check(settings.ProfileId == "work", "Work's settings are Work's");
        settings.Save();
        Check(File.ReadAllText(AppConfig.FilePath).Contains("\"ProfileId\": \"work\""), "and say so");

        foreach (var personal in new[] { Platform.DataDirOf(Profile.Personal), Platform.ConfigDirOf(Profile.Personal), Path.Combine(work, ".claude"), Path.Combine(work, ".codex"), Path.Combine(work, ".gemini") })
            Check(!Directory.Exists(personal), "a Work computer never gets a Personal folder: " + personal);
    }

    static void NothingCrosses(string work, string personalDb)
    {
        var data = Platform.DataDirOf(Profile.Work);

        // A Personal database copied in (by hand, or by a sync gone wrong) is refused before anything in it changes.
        var stray = Path.Combine(data, "copied.db");
        File.Copy(personalDb, stray);
        var hash = Hash(stray);
        Check(Refused(() => new SkreetStore(stray).Dispose(), "Personal's database in Work").Contains("belongs to Personal"), "Personal's database is refused by Work");
        Check(Hash(stray) == hash, "and isn't changed");
        Refused(() => DbBackup.Run(stray, Path.Combine(data, "backups", "x.db")), "backing up Personal's database in Work");
        Refused(() => DbBackup.Run(SkreetStore.DefaultPath, stray), "a Work backup over Personal's database");
        Check(Hash(stray) == hash, "nor overwritten");
        Refused(() => Profiles.CheckDatabase(stray), "checking Personal's database in Work");
        using (var db = new SqliteDb(stray)) db.Exec("PRAGMA application_id=0");
        Check(Refused(() => new SkreetStore(stray).Dispose(), "an unmarked database in Work").Contains("counts as Personal"), "an unmarked database counts as Personal");

        // Settings from Personal, or unmarked, are refused, and nothing is saved over Work's.
        var configFile = AppConfig.FilePath;
        var workSettings = File.ReadAllText(configFile);
        File.WriteAllText(configFile, """{ "ProfileId": "personal", "MaxAgents": 9 }""");
        Check(Refused(() => AppConfig.Load(), "Personal's settings in Work").Contains("belongs to Personal"), "Personal's settings are refused");
        File.WriteAllText(configFile, """{ "MaxAgents": 9 }""");
        Refused(() => AppConfig.Load(), "unmarked settings in Work");
        File.WriteAllText(configFile, workSettings);
        Refused(() => new AppConfig { ProfileId = "personal" }.Save(), "saving Personal's settings from Work");
        Check(File.ReadAllText(configFile) == workSettings, "nothing was saved over Work's settings");

        // Personal's folders are never used: not to work in, not to read chats from, not as account folders.
        var personalChats = Directory.CreateDirectory(Path.Combine(work, ".claude", "projects", "p")).FullName;
        File.WriteAllText(Path.Combine(personalChats, "chat.jsonl"), """{"type":"user","sessionId":"s1","message":{"role":"user","content":"personal plans"}}""" + "\n");
        foreach (var folder in new[] { Path.Combine(work, ".claude"), personalChats, Path.Combine(work, ".codex", "sessions"), Path.Combine(work, ".gemini"),
                                       Path.Combine(Platform.DataDirOf(Profile.Personal), "worktrees"), Path.Combine(work, ".agent-dashboard"), Platform.ConfigDirOf(Profile.Personal) })
            Check(Profiles.Refusal(folder) != null, "Work refuses Personal's folder " + folder);
        Check(Profiles.Refusal(work) == null && Profiles.Refusal(work, orAbove: true) != null, "the home folder can be worked in, but not read as a whole");
        Check(Profiles.Refusal(Path.Combine(work, "projects", "report")) == null, "ordinary project folders are fine");
        Refused(() => ChatRunner.PrepareTurn(new ChatSession { Tool = "claude" }, "hi", new TurnOptions { Folder = personalChats }), "an agent working in Personal's folder");
        Refused(() => ChatRunner.PrepareTurn(new ChatSession { Tool = "codex" }, "hi", new TurnOptions { Folder = work, AddDirs = new() { Path.Combine(work, ".codex") } }),
                "an agent given Personal's folder as an extra folder");
        var terminal = Refused(() => Profiles.CheckTerminal(Path.Combine(work, ".claude")), "a terminal in Personal's folder");
        Check(terminal.Contains("Personal"), "and the refusal says why: " + terminal);
        Refused(() => CliLauncher.Prepare(new ProcessStartInfo("claude") { UseShellExecute = false, WorkingDirectory = personalChats }), "an agent CLI started in Personal's folder");

        var config = new AppConfig();
        config.For("claude").Enabled = true;
        config.For("claude").Path = Path.Combine(work, ".claude", "projects");
        var scan = Scanner.Scan(config);
        var claude = scan.Statuses.Single(s => s.Id == "claude");
        Check(claude.Error != null && !claude.Detected && scan.Sessions.All(s => s.Source != "claude"), "a source pointed at Personal's chats reads nothing, and says why");
        config.For("claude").Path = work;
        Check(Scanner.Scan(config).Statuses.Single(s => s.Id == "claude").Error != null, "nor at a folder that holds them");

        var launch = new ProcessStartInfo("claude") { UseShellExecute = false, WorkingDirectory = Path.Combine(work, "projects", "report") };
        launch.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(work, ".claude");
        Check(Refused(() => Profiles.CheckLaunch(launch), "a Work agent CLI given Personal's account folder").Contains("CLAUDE_CONFIG_DIR"), "a launch with another account folder is refused");
        launch.Environment.Remove("CLAUDE_CONFIG_DIR");
        Refused(() => Profiles.CheckLaunch(launch), "a Work agent CLI started without Work's account folder");
        Directory.Delete(Path.Combine(work, ".claude"), true);

        // Work's agents never start in the home folder, where ~/.claude and ~/.codex would count as the project's settings.
        Check(Refused(() => ChatRunner.PrepareTurn(new ChatSession { Tool = "claude" }, "hi", new TurnOptions { Folder = work }), "a Work agent in the home folder")
              .Contains("Pick a project folder"), "a Work agent in the home folder is refused, and told why");
        Refused(() => Profiles.CheckLaunch(new ProcessStartInfo("claude") { UseShellExecute = false, WorkingDirectory = work }), "a Work CLI started in the home folder");
        var start = ChatRunner.PrepareTurn(new ChatSession { Tool = "claude" }, "hi", new TurnOptions { Folder = Path.Combine(work, "gone") }).StartInfo.WorkingDirectory;
        Check(start == Platform.StartFolder && start.StartsWith(data + Path.DirectorySeparatorChar) && Directory.Exists(start), "without a folder, a Work agent starts in Work's own: " + start);
        var project = Directory.CreateDirectory(Path.Combine(work, "projects", "app")).FullName;
        OpenCodeTests.Work(work, project);
        Directory.CreateDirectory(Path.Combine(work, ".codex"));
        File.WriteAllText(Path.Combine(work, ".codex", "config.toml"), "developer_instructions = \"personal\"\n");
        Check(!ChatRunner.CodexHasOwnDeveloperInstructions(project), "Work's Codex turns don't take Personal's ~/.codex settings from above the project");
        Directory.Delete(Path.Combine(work, ".codex"), true);
    }

    // ---------------- a link inside the data stops the backup ----------------
    static void LinkInData(string home)
    {
        var data = Platform.DataDirOf(Profile.Personal);
        var elsewhere = Directory.CreateDirectory(Path.Combine(home, "other drive", "facts")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "user.md"), "- kept elsewhere\n");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "config.json"), "{}");
        if (!MakeLink(Path.Combine(data, "context"), elsewhere)) return;
        Profiles.Reset();
        Profiles.Begin(Profile.Personal);
        var why = Refused(Profiles.Finish, "a backup that would leave out what a link leads to");
        Check(why.Contains("is a link") && why.Contains("backup"), "the refusal names the link: " + why);
        Check(!File.Exists(Path.Combine(data, "profile.json")) && !File.Exists(Profiles.RecordFile), "and nothing is marked");
        Check(!Directory.Exists(ProfileBackup.RootOf(Profile.Personal)) || !Directory.EnumerateDirectories(ProfileBackup.RootOf(Profile.Personal)).Any(), "and no backup is left behind");
        Directory.Delete(Path.Combine(data, "context"));
        Profiles.Reset();
    }

    static bool MakeLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!OperatingSystem.IsWindows()) throw;
            using var mk = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, target }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            mk.StandardOutput.ReadToEnd();
            mk.WaitForExit();
            if (mk.ExitCode == 0) return true;
            Console.WriteLine("  (link check skipped: no link could be made here)");
            return false;
        }
    }

    // ---------------- the phone web app ----------------
    static async Task Cookies(Func<IRemoteHost> host)
    {
        var auth = new RemoteAuth();
        var server = new RemoteServer(host(), auth);
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            var site = "http://127.0.0.1:" + server.Port;
            using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(site) };
            var session = await http.GetStringAsync("/api/session");
            Check(session.Contains("\"profile\":\"Work\""), "the phone is told it's talking to Work: " + session);
            using var pair = new HttpRequestMessage(HttpMethod.Post, "/api/pair")
            { Content = new StringContent($$"""{"code":"{{auth.NewCode()}}","name":"phone"}""", System.Text.Encoding.UTF8, "application/json") };
            pair.Headers.Add("Origin", site);
            using var paired = await http.SendAsync(pair);
            var cookie = paired.Headers.GetValues("Set-Cookie").Single();
            Check(cookie.StartsWith("skreetos-work="), "Work's sign-in cookie has its own name, so Personal's server on the same computer never gets it: " + cookie.Split('=')[0]);
            using var personal = new HttpRequestMessage(HttpMethod.Get, "/api/state");
            personal.Headers.Add("Cookie", "skreetos=" + cookie.Split(';')[0].Split('=', 2)[1]);
            using var answer = await http.SendAsync(personal);
            Check((int)answer.StatusCode == 401, "and Work doesn't take a cookie under Personal's name");
        }
        finally { await server.StopAsync(); }
    }

    // ---------------- one computer account, one profile ----------------
    static void OneAccountOneProfile()
    {
        var record = Profiles.RecordFile;
        var saved = File.ReadAllText(record);
        File.Delete(record);
        Profiles.Reset();
        Check(Refused(() => Profiles.Begin(Profile.Personal), "Personal on an account with Work data").Contains("Work data"), "Personal can't move onto an account with Work data");

        // A Personal install started with an agent CLI variable leading into Work's folder.
        File.WriteAllText(record, """{"profile":"personal"}""");
        Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(Platform.DataDirOf(Profile.Work), "accounts", "codex"));
        try { Refused(() => Profiles.Begin(), "Personal with CODEX_HOME in Work's folder"); }
        finally { Environment.SetEnvironmentVariable("CODEX_HOME", null); File.WriteAllText(record, saved); }
        Profiles.Reset();
        Profiles.Begin();
        Check(Profiles.Current == Profile.Work && Profiles.Ready, "Work starts again");
    }

    // A link (or Windows junction) can't lead an agent into the other profile.
    static void Links(string work)
    {
        var target = Directory.CreateDirectory(Path.Combine(work, ".claude", "projects")).FullName;
        var link = Path.Combine(work, "projects", "innocent");
        Directory.CreateDirectory(Path.GetDirectoryName(link));
        if (!MakeLink(link, target)) return;
        try
        {
            Check(Profiles.Refusal(link) != null && Profiles.Refusal(Path.Combine(link, "p")) != null, "a link into Personal's folder is refused");
            Refused(() => ChatRunner.PrepareTurn(new ChatSession { Tool = "claude" }, "hi", new TurnOptions { Folder = link }), "an agent working through a link into Personal's folder");
        }
        finally { Directory.Delete(link); Directory.Delete(Path.Combine(work, ".claude"), true); }
    }

    // ---------------- helpers ----------------
    static bool Fails(Action action)
    {
        try { action(); return false; } catch { return true; }
    }

    static string Hash(string file)
    {
        using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(f));
    }

    // Every file under the folder with a hash of its contents (SQLite's own -shm and -wal files left out).
    static Dictionary<string, string> Snapshot(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith("-shm") && !f.EndsWith("-wal"))
            .ToDictionary(f => Path.GetRelativePath(folder, f), Hash);

    static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
