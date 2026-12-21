using System.Text.Json;
using SkreetOs;

internal static class SyncTests
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("Sync " + name);
    }

    static void Fields<T>(string expected)
    {
        var actual = JsonSerializerOptions.Web.GetTypeInfo(typeof(T)).Properties.Select(p => p.Name);
        Check(actual.Order().SequenceEqual(expected.Split(' ').Order()), "S1 " + typeof(T).Name);
    }

    public static void Run()
    {
        Fields<SyncRecord<SyncTask>>("type uid owner rev changeId deleted data");
        Fields<SyncKeyBlock>("start end");
        Fields<SyncInstalledAgent>("id name");
        Fields<SyncComputer>("name platform version keyBlock installedAgents");
        Fields<SyncProject>("name prefix folder repo");
        Fields<SyncTask>("projectUid key title summary prompt status priority pinned orderKey branch baseBranch hasWorktree created updated closed");
        Fields<SyncAgent>("taskUid chatUid provider model effort permissionMode title activity updated");
        Fields<SyncSchedule>("taskUid nextTime repeat provider enabled");
        Fields<SyncNeed>("taskUid agent reason text created resolved");
        Fields<SyncOrchestratorMessage>("role text time");
        Fields<SyncChat>("name provider model title taskUid projectUid created lastActive closed");
        Fields<SyncMessage>("role speaker text time tools");
        Fields<SyncPresence>("online since");
        Fields<SyncChatState>("chatUid tone activity working turnId queued");
        Fields<SyncApproval>("id chatUid tool summary detail folder risk riskReason canStop expires");
        Fields<SyncOrchestratorState>("busy watching");

        const string fake = "sk-" + "Fake9ForTestingOnly98765";
        var several = fake + " and " + fake + " plus password=Fake7!Testing";
        var settings = new TaskSettings { Projects = ["local-project-marker"], ProjectsFolder = "local-root-marker" };
        var phone = new RemoteNewTask(several, several, settings.Projects[0], "medium", "provider", true, true,
            [Path.Combine(settings.ProjectsFolder, "upload-marker.jpg")]);
        var local = new TaskItem { Title = phone.Title, Prompt = phone.Prompt, Summary = several,
            ProjectFolder = phone.Folder, Worktree = "local-worktree-marker", BaseCommit = "local-commit-marker" };
        var task = SyncTask.From(Guid.NewGuid(), local);
        var record = new SyncRecord<SyncTask>("task", Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), false, task);
        var json = JsonSerializer.Serialize(record, JsonSerializerOptions.Web);
        Check(json.Contains("\"hasWorktree\":true") && !json.Contains("marker") && !json.Contains("projects") &&
            !json.Contains("files") && !json.Contains("folder"), "S1 local fields and uploads");
        var pasted = SyncTask.From(record.Uid, new TaskItem
        {
            Title = @"Check C:\fake folder\upload-marker.jpg",
            Prompt = "See /tmp/phone/upload-marker.jpg", Summary = @"See \\fake\share\upload-marker.jpg"
        });
        Check(!JsonSerializer.Serialize(pasted).Contains("marker"), "S1 pasted upload paths");
        var removed = new SyncRecord<SyncTask>("task", record.Uid, record.Owner, 2, Guid.NewGuid(), true, task);
        Check(!JsonSerializer.Serialize(removed, JsonSerializerOptions.Web).Contains("\"data\""), "S1 tombstone");

        var message = new SyncMessage("user", several, several, null, [several]);
        var approval = new SyncApproval("id", Guid.NewGuid(), "tool", several, several, "folder", "risk", several, true, default);
        foreach (var copy in new[] { task.Title, task.Summary, task.Prompt, message.Text, message.Speaker,
            message.Tools.Single(), approval.Detail, approval.Summary, approval.RiskReason })
            Check(copy.Split("••••••••").Length == 4 && !copy.Contains("Testing"), "S3 multiple hits");
        Check(local.Prompt == several, "S3 unchanged local prompt");
        var pem = "-----BEGIN PRIVATE KEY-----\n" + new string('Q', 48) + "\n-----END PRIVATE KEY-----";
        Check(!SecretFilter.MaskAll(pem).Contains('Q'), "S3 private key body");

        var hidden = SyncText.Clean(several, scan: _ => throw new InvalidOperationException());
        var failed = new SyncMessage("user", "speaker", hidden, null, ["ok"]);
        Check(failed.Text == "Hidden: SkreetOs couldn't check this text." && failed.Tools.Single() == "ok", "S4");

        foreach (var address in new[] { "https://fake:fake-only@host.test/team/app?token=fake#private",
            "ssh://fake@host.test:22/team/app", "fake@host.test:team/app", "https://fake-only@host.test/team/app" })
            Check(new SyncProject("app", "APP", "folder", address).Repo == "host.test/team/app", "S5 credentials");
        foreach (var odd in new[] { null, "C:/local/app", "file:///local/app", "bad address", "fake:fake@host.test:path",
            "https://host.test/", "https://host.test/" + fake + "/app", "ssh://host.test/a%40b" })
            Check(SyncText.Repo(odd) == null, "S5 malformed or sensitive");

        string Across(int limit) => new string('a', limit - 12) + " " + fake;
        void Safe(string value) => Check(!value.Contains("Fake9"), "S6 partial key");
        var large = new SyncMessage("user", "", Across(20000), null, [Across(300)]);
        Safe(large.Text);
        Safe(large.Tools.Single());
        Check(large.Text.Length <= 20000 && large.Tools.Single().Length <= 300, "S3 limits");
        Safe(SyncText.TaskText(Across(12000)[..12000]));
        Safe(SyncText.TaskText(Across(20000)[..20000]));
        Safe(SyncText.Title(Across(160)));
        Safe(SyncText.Title(Util.OneLine(Across(160), 160)));
        Safe(SyncText.Title(Across(160)[..160]));
        Safe(SyncText.Tool(Util.Brief(JsonSerializer.SerializeToElement(Across(160)))));
        foreach (int limit in new[] { 4000, 1000, 250, 60 })
        {
            var capped = Across(limit)[..limit] + "… [16 more characters]";
            var input = JsonSerializer.SerializeToElement(new { command = capped });
            var (summary, detail) = Approvals.Describe("Bash", input);
            Safe(SyncText.Clean(summary));
            Safe(SyncText.Clean(detail));
            Safe(SyncText.Clean(input.GetRawText()));
        }
        foreach (int limit in new[] { 70, 4000 })
        {
            var (summary, detail) = Approvals.Describe("Bash", JsonSerializer.SerializeToElement(new { command = Across(limit) }));
            Safe(SyncText.Clean(summary));
            Safe(SyncText.Clean(detail));
        }
        Check(new SyncMessage("user", "", "start " + fake[..10], null, [], true).Text == "start " &&
            new SyncMessage("user", "", "start done ", null, [], true).Text == "start done ", "S6 growing");
        Console.WriteLine("Sync S1, S3, S4, S5 and S6 passed.");
    }
}
