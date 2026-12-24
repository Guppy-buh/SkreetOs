using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using SkreetOs;

internal static class SyncTests
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("Sync " + name);
    }

    // Why the hub can't be reached (Sync/SyncReach.cs): from the kind of failure, in words the person can act on, and never with the
    // exception's own text, which could hold a request or header.
    static void Reach()
    {
        const string marker = "Bearer abc123-not-shown";
        Exception Socket(SocketError e) => new HttpRequestException(marker, new SocketException((int)e));
        Check(SyncReach.Kind(Socket(SocketError.HostNotFound)) == SyncReach.NoName, "R1 a name that isn't found");
        Check(SyncReach.Kind(new HttpRequestException(HttpRequestError.NameResolutionError, marker)) == SyncReach.NoName, "R1 a name that isn't found, as HttpClient says it");
        Check(SyncReach.Kind(Socket(SocketError.ConnectionRefused)) == SyncReach.Refused, "R1 nothing listening");
        Check(SyncReach.Kind(Socket(SocketError.TimedOut)) == SyncReach.Silent, "R1 no answer");
        Check(SyncReach.Kind(Socket(SocketError.HostUnreachable)) == SyncReach.Silent, "R1 out of reach");
        Check(SyncReach.Kind(new TimeoutException(marker)) == SyncReach.Silent, "R1 too slow to answer");
        Check(SyncReach.Kind(Socket(SocketError.NetworkDown)) == SyncReach.NoNetwork, "R1 no network here");
        Check(SyncReach.Kind(new WebSocketException(WebSocketError.ConnectionClosedPrematurely, new IOException(marker, new SocketException((int)SocketError.ConnectionReset))), true) == SyncReach.Dropped, "R1 a drop after connecting");
        Check(SyncReach.Kind(new IOException(marker)) == SyncReach.Other && SyncReach.Kind(new IOException(marker), true) == SyncReach.Dropped, "R1 anything else");
        foreach (var e in new Exception[] { Socket(SocketError.HostNotFound), Socket(SocketError.ConnectionRefused), new TimeoutException(marker), new IOException(marker) })
            Check(!SyncReach.Why(e, "hub.example.ts.net:8379").Contains(marker) && !SyncReach.Why(e, "hub.example.ts.net:8379", true).Contains(marker), "R2 never the exception's text");
        var silent = SyncReach.Why(new TimeoutException(), "hub.example.ts.net:8379");
        Check(silent.StartsWith("hub.example.ts.net didn't answer") && silent.Contains("asleep") && silent.Contains("Tailscale") && !silent.Contains("8379"), "R3 the host, what to check, no port: " + silent);
        Check(SyncReach.Host("[fd7a:115c::1]:8379") == "fd7a:115c::1" && SyncReach.Host("fd7a:115c::1") == "fd7a:115c::1" && SyncReach.Host("hub:1") == "hub", "R3 addresses");
        Check(SyncReach.Host(null) == "the hub" && SyncReach.Host("user:pw@hub:1") == "the hub" && SyncReach.Host("hub/path") == "the hub", "R3 what isn't a plain host");
    }

    static void Fields<T>(string expected)
    {
        var actual = JsonSerializerOptions.Web.GetTypeInfo(typeof(T)).Properties.Select(p => p.Name);
        Check(actual.Order().SequenceEqual(expected.Split(' ').Order()), "S1 " + typeof(T).Name);
    }

    public static void Run()
    {
        Reach();

        Fields<SyncRecord<SyncTask>>("type uid owner rev changeId deleted data");
        Fields<SyncKeyBlock>("start end");
        Fields<SyncInstalledAgent>("id name");
        Fields<SyncComputer>("name platform version keyBlock installedAgents");
        Fields<SyncProject>("name prefix folder repo");
        Fields<SyncTask>("projectUid key title summary prompt status priority pinned orderKey branch baseBranch hasWorktree created updated closed waitsOn");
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
        var record = new SyncRecord<SyncTask>(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), false, task);
        var json = JsonSerializer.Serialize(record, JsonSerializerOptions.Web);
        Check(json.Contains("\"hasWorktree\":true") && !json.Contains("marker") && !json.Contains("projects") &&
            !json.Contains("files") && !json.Contains("folder"), "S1 local fields and uploads");
        var pasted = SyncTask.From(record.Uid, new TaskItem
        {
            Title = @"Check C:\fake folder\upload-marker.jpg",
            Prompt = "See /tmp/phone/upload-marker.jpg", Summary = @"See \\fake\share\upload-marker.jpg"
        });
        Check(!JsonSerializer.Serialize(pasted).Contains("marker"), "S1 pasted upload paths");
        var removed = new SyncRecord<SyncTask>(record.Uid, record.Owner, 2, Guid.NewGuid(), true, task);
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
            Check(SyncText.Repo(odd) == null && new SyncProject("app", "APP", "folder", odd).Repo == null, "S5 malformed or sensitive");
        Check(SyncProject.From("app", "APP", "folder", "team/app").Repo == null, "S5 a folder isn't a repository's address");
        foreach (var address in new[] { "git@nas:team/app.git", "https://host.test/team/app" })
            Check(SyncProject.From("app", "APP", "folder", address) is var made && made.Repo != null && new SyncProject("app", "APP", "folder", made.Repo).Repo == made.Repo, "S5 the address stays when the record is read back");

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
        Check(SyncMessage.Growing("user", "", "start " + fake[..10], null, []).Text == "start " &&
            SyncMessage.Growing("user", "", "start done ", null, []).Text == "start done ", "S6 growing");
        Leaks();
        PrivateKeys();
        Ordinary();
        Paths();
        CutText();
        Envelope();
        Large();
        Console.WriteLine("Sync S1, S3, S4, S5 and S6 passed.");
    }

    // Everything the filter gives must survive being read back and passed on.
    static string Clean(string text)
    {
        var once = SyncText.Clean(text);
        Check(once != SyncText.Hidden, "the check itself works: " + text[..Math.Min(80, text.Length)]);
        Check(SyncText.Clean(once) == once, "cleaning twice is cleaning once: " + once + " → " + SyncText.Clean(once));
        return once;
    }

    const string R = "q7Rk2LmX9vTz4BnWc8JdY3sHf6GpA1eUo5iKxQ0Z";

    // Made-up secrets. "secret" is the part that must be gone; not even its first six characters may stay.
    static void Leaks()
    {
        var aws = "AKIA" + "Q7RK2LMX9VTZ4BNW";
        var wrong = new List<string>();
        var cases = new List<(string Text, string Secret)>
        {
            // headers and logins
            ("Authorization: Basic ZmFrZXVzZXI6ZmFrZXBhc3M5", "ZmFrZXVzZXI6"), ("send Basic ZmFrZXVzZXI6ZmFrZXBhc3M5 with it", "ZmFrZXVzZXI6"),
            ("Authorization: Bearer " + R, R[4..]), ("AUTHORIZATION: token " + R, R[4..]), ("{\"authorization\": \"" + R + "\"}", R[4..]),
            ("Authorization: Digest username=\"a\", response=\"Fake7a8b9c0d1e2f\"", "Fake7a8b"),
            ("curl -u admin:Fake7pass! https://h.test", "Fake7pass"), ("curl --user 'admin:Fake7 pass!' https://h.test", "Fake7 pass"),
            ("mysql -uroot -pFake7pass db", "Fake7pass"), ("tool --password Fakepass --verbose", "Fakepass"),
            ("Cookie: session=Fake7a8b9c0d1e2f; other=Fake8", "Fake7a8b"), ("X-Api-Key: " + R, R[4..]),
            // names and values
            ("DB_PASSWORD=correcthorsebattery", "correct"), ("{\"password\":\"correcthorsebattery\"}", "correct"), ("password=\"correct horse 9 battery\"", "horse"),
            ("password=#Fake7secret!", "Fake7secret"), ("password: \"$Fake7secret!\"", "Fake7secret"), ("password=ab1!x", "ab1!x"), ("PASSWORD=Fake(7)secret!", "Fake(7)"),
            ("password=\"Fak'e7secret\"", "e7secret"), ("password=Fake7,Rest8secret", "Rest8secret"), ("password=Fake7;Rest8secret", "Rest8secret"),
            ("password:            Fake7secret!", "Fake7secret"), ("password: |\n  Fake7secret!\n  Second8line\nnext: ok", "Second8line"),
            ("PaSsWoRd=Fake7secret", "Fake7secret"), ("DB_PASS=correcthorse", "correct"), ("SENTRY_AUTH=Fake7a8b9c0d1e2f", "Fake7a8b"),
            ("CLIENT_CREDENTIAL=7f3a9c2e51b84d06a7f3a9c2e51b84d0", "9c2e51b8"), ("SECRET_KEY_BASE=Fake7a8b9c0d", "Fake7a8b"), ("token: 84729163", "84729163"),
            ("the password is swordfish", "swordfish"), ("aws_secret_access_key = " + R, R[4..]),
            ("Server=db;User Id=sa;Password=Fakepass;Encrypt=true", "Fakepass"), ("AccountName=a;AccountKey=" + R + "==;EndpointSuffix=x", R[4..]),
            ("Password is: Fakepass", "Fakepass"), ("the API key is: Fake7a8b9c0d", "Fake7a8b"), ("password -> Fake7secret", "Fake7secret"), ("<password>Fakepass</password>", "Fakepass"),
            ("setx OPENAI_API_KEY Fake7abcdef12345", "Fake7abc"), ("ConvertTo-SecureString \"Fakepass\" -AsPlainText", "Fakepass"),
            // addresses
            ("https://Fake7tokenvalue@host.test/x", "Fake7token"), ("https://user:Fake7pass@host.test/x", "Fake7pass"), ("postgres://user:Fake7/pass@host.test/x", "Fake7"),
            ("postgres://user:Fake7@pass8word@host.test/x", "pass8word"), ("postgres://user:Yourfake7Zq@host.test/x", "Yourfake"), ("mongodb+srv://u:letters@host.test", "letters"),
            ("https://a.blob.test/c?sv=2024&sig=Fake7%2Bab9cd8ef%3D", "Fake7"), ("https://a.test/?token=Fake7secret&x=1", "Fake7secret"),
            // formats
            ("SG." + R[..22] + "." + R, R[4..22]), ("shpat_" + "7f3a9c2e51b84d06a7f3a9c2e51b84d0", "7f3a9c2e"), ("ghp_" + R[..36], R[4..]), ("x " + aws, aws[4..]),
            // written so it doesn't look like one at first
            ("password%3DFake7secret", "Fake7secret"), ("Bearer%20" + R, R[4..]), ("pass\u200Bword=Fake7secret", "Fake7secret"), ("password\uFF1DFake7secret", "Fake7secret"),
            ("{\"body\":\"{\\u0022password\\u0022:\\u0022Fake7secret\\u0022}\"}", "Fake7secret"), ("{\"body\":\"{\\\"api_key\\\": \\\"a1b2c3d4e5f6\\\"}\"}", "a1b2c3d4"),
        };
        foreach (var key in new[] { aws, "sk-" + "Fake9ForTestingOnly98765", "glpat-" + R[..20], "xox" + "b-318264907512-Fake9" })
            foreach (var gap in new[] { "\\n", "\\t", "\\r\\n", "\\u000a" }) cases.Add(("{\"content\":\"line" + gap + key + "\"}", key[6..]));
        // The same secret one, two and three layers of JSON deep, as agents write it.
        var nested = JsonSerializer.Serialize(new { password = "Fake7secret", note = "line\n" + aws });
        for (int depth = 1; depth <= 3; depth++)
        {
            nested = JsonSerializer.Serialize(new { body = nested });
            cases.Add((nested, "Fake7secret"));
            cases.Add((nested, aws[4..]));
            var input = JsonDocument.Parse(nested).RootElement;
            var (summary, detail) = Approvals.Describe("mcp__x__write", input);
            cases.Add((summary + "\n" + detail, "Fake7secret"));
            cases.Add((Util.Brief(input), "Fake7secret"));
        }
        foreach (var (text, secret) in cases)
        {
            var clean = Clean(text);
            if (clean.Contains(secret[..Math.Min(6, secret.Length)])) wrong.Add(text + "  =>  " + clean);
        }
        Check(wrong.Count == 0, "S3 leaked:\n  " + string.Join("\n  ", wrong));
        // What's left of JSON is still JSON, and what isn't secret is still there.
        Check(JsonDocument.Parse(Clean(nested)).RootElement.GetProperty("body").GetString().Contains("note"), "S3 masked JSON can still be read");
        Check(Clean("Server=db;Password=Fakepass;Encrypt=true") == "Server=db;Password=••••••••;Encrypt=true", "S3 only the value goes");
        Check(Clean("https://user:Fake7pass@host.test/x") == "https://user:••••••••@host.test/x", "S3 the address stays");
    }

    static void PrivateKeys()
    {
        var body = string.Concat(Enumerable.Range(0, 5).Select(i => R[i..] + R[..i] + "\n")) + "Zz9TAIL=\n";
        foreach (var kind in new[] { "PRIVATE KEY", "RSA PRIVATE KEY", "OPENSSH PRIVATE KEY", "ENCRYPTED PRIVATE KEY", "PGP PRIVATE KEY BLOCK", "private key", "pgp private key block" })
        {
            string begin = "-----BEGIN " + kind + "-----\n", end = "-----END " + kind + "-----";
            if (char.IsLower(kind[0])) (begin, end) = (begin.ToLowerInvariant(), end.ToLowerInvariant());
            void Gone(string text, string how)
            {
                var clean = Clean(text);
                Check(!clean.Contains("TAIL") && !Enumerable.Range(0, 5).Any(i => clean.Contains(R[i..(i + 4)])), "S3 " + kind + " " + how + ": " + clean);
            }
            Gone(begin + body + end, "whole");
            Gone(begin + "Version: 1\n\n" + body + end, "with a header");
            Gone(begin.TrimEnd() + "\r\n" + body.Replace("\n", "\r\n") + end, "with Windows line ends");
            Gone(begin + body, "without its end");
            Gone(body + end, "without its start");
            Gone(JsonSerializer.Serialize(new { file = begin + body + end }), "in JSON");
            Check(Clean("before\n" + begin + body + end + "\nafter") == "before\n[private key hidden]\nafter", "S3 the text around " + kind + " stays");
        }
        Check(Clean("Look for -----BEGIN PRIVATE KEY----- headers in the repo") == "Look for -----BEGIN PRIVATE KEY----- headers in the repo", "S3 talk about private keys stays");
    }

    // Unchanged, to the letter.
    static void Ordinary()
    {
        var wrong = new List<string>();
        foreach (var text in new[]
        {
            "Loading… then it stops", "Wait… what?", "Waiting for review…", "Use `foo(…)` here", "打开设置页面然后点击保存按钮…再试一次", "Alpha beta gamma…",
            "Never commit passwords; the token is expired", "The password is required and must be at least 12 characters.", "Add a password reset page, then a token refresh.",
            "commit 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b", "The API key is missing from the config", "Token: the thing the phone keeps", "token limit is 200000 tokens",
            "Basic authentication is used everywhere", "Put it in OPENAI_API_KEY", "set GITHUB_TOKEN=$GITHUB_PAT", "PASSWORD=%DB_PASS1%", "token: ${{ secrets.NPM_TOKEN2 }}", "password=<your-password1>",
            "var token = Guid.NewGuid().ToString(\"N\");", "string password = null;", "token = request.Headers[\"X-Auth2\"]", "api_key = os.environ[\"OPENAI_API_KEY\"]", "password = getPassword()",
            "public string Password { get; set; }", "token: color.gray.500", "cancellationToken: cts.Token1", "maxTokens: 4096, token: 100000",
            "http://localhost:3000/@scope/pkg", "ssh://git@github.com:22/a/b.git", "https://git@github.com/a/b.git", "docker run -u 1000:1000 image", "git push -u origin main", "mkdir -p src/x",
            "Task SKR-012 (tracked in SkreetOs's task queue).", "feature/2026-12-19-appearance-editor-liquid-glass-v2", "100% of 50%20 is fine", "a cookie: chocolate", "var x = token => user1;", "<Password>$(DB_PASS)</Password>", "ConvertTo-SecureString $value -AsPlainText", @"C:\new\tools\readme.txt", "KEY=value",
        })
            if (Clean(text) is var clean && clean != text) wrong.Add(text + "  =>  " + clean);
        foreach (var text in new[] { "Add a /health endpoint", "Fix </div> nesting in the header", "Run /review then fix it", @"Use Regex \\d+ here", "Support 1 /2 widths", "See https://a.test/x and src/Util.cs", "Fix and/or wording",
            "Route GET /api/v2/tasks returns 500. Long prompt with many details that matter." })
            if (SyncText.TaskText(text) != text || SyncText.TaskText(text, title: true) != text) wrong.Add(text + "  =>  " + SyncText.TaskText(text));
        Check(wrong.Count == 0, "changed ordinary text:\n  " + string.Join("\n  ", wrong));
    }

    static void Paths()
    {
        string T(string text)
        {
            var once = SyncText.TaskText(text);
            Check(SyncText.TaskText(once) == once, "S1 paths twice: " + once);
            return once;
        }
        Check(T(@"Check C:\fake folder\upload-marker.jpg and fix the menu") == "Check [Local path hidden] and fix the menu", "S1 only the path goes: " + T(@"Check C:\fake folder\upload-marker.jpg and fix the menu"));
        foreach (var path in new[] { "/home/someone/marker.jpg", "/Users/someone/marker", "~/marker/x", "/tmp/marker.png", "D:/work/marker.cs", @"\\server\share\marker.txt", "file:///home/x/marker", "/run/media/deck/marker" })
            Check(T("See " + path + " now") == "See [Local path hidden] now", "S1 " + path + ": " + T("See " + path + " now"));
        Check(T("Look at these.\n\nAttached files:\n- C:\\x\\marker one.jpg\n- marker two.jpg") == "Look at these.", "S1 the list of attached files");
        var upload = Path.Combine(Platform.LocalDir, "phone", "0123456789abcdef", "marker my photo.jpg");
        Check(T("See " + upload + "\nand go on") == "See [Local path hidden]\nand go on", "S1 uploaded files, with spaces in the name");
    }

    static void CutText()
    {
        // Half a key before a plain "…" goes, whatever kind of cut it was.
        foreach (var half in new[] { "sk-Fake9ForTe", "AKIAQ7RK", "ghp_q7R", "q7Rk2LmX9v", "postgres://app:hunter", "eyJhbGci" })
        {
            var clean = Clean("Use " + half + "…");
            Check(clean == "Use ••••••••…", "S6 " + half + ": " + clean);
        }
        Check(Clean("the password hunt…") == "the password ••••••••…", "S6 after a word for a password");
        Check(Clean("start of wor… [16 more characters]") == "start of ••••••••… [16 more characters]" && Clean("start of wor\n… [16 more characters]").StartsWith("start of ••••••••\n…"), "S6 a cut that says so always takes the last word");
        foreach (var title in new[] { string.Concat(Enumerable.Repeat("word ", 60)), new string('x', 158) + " y z", "a " + string.Concat(Enumerable.Repeat("b3c4 ", 60)) })
            Check(SyncText.Title(title) is var once && once.Length <= 160 && SyncText.Title(once) == once && SyncText.Tool(SyncText.Tool(title)) == SyncText.Tool(title), "S6 a title twice: " + once);
        // Each length a growing message can have on the way.
        var key = "sk-" + "Fake9ForTestingOnly98765";
        foreach (var (text, secret) in new[] { ("Use " + key + " here", "Fake9F"), ("password=Fake7secret! ok", "Fake7s"), ("Authorization: Basic ZmFrZXVzZXI6ZmFrZXBhc3M5 ok", "ZmFrZX") })
            for (int n = 0; n <= text.Length; n++)
                Check(!SyncMessage.Growing("user", "", text[..n], null, []).Text.Contains(secret), "S6 growing at " + n);
    }

    static void Envelope()
    {
        var web = JsonSerializerOptions.Web;
        Guid id = Guid.NewGuid(), owner = Guid.NewGuid();
        var when = new DateTime(2026, 12, 20, 1, 2, 3, DateTimeKind.Utc);
        void Round<T>(string type, T data) where T : SyncData
        {
            var record = new SyncRecord<T>(id, owner, 7, Guid.NewGuid(), false, data);
            var json = JsonSerializer.Serialize(record, web);
            Check(record.Type == type && json.StartsWith("{\"type\":\"" + type + "\""), "type of " + typeof(T).Name);
            Check(JsonSerializer.Serialize(JsonSerializer.Deserialize<SyncRecord<T>>(json, web), web) == json, type + " reads back the same");
            foreach (var bad in new[] { json.Replace("\"type\":\"" + type + "\"", "\"type\":\"config\""), json.Replace("\"type\":\"" + type + "\",", "") })
                Check(Throws(() => JsonSerializer.Deserialize<SyncRecord<T>>(bad, web)), type + " under another name, or none, is refused");
            Check(!JsonSerializer.Serialize(JsonSerializer.Deserialize<SyncRecord<T>>(json.Replace("\"data\":{", "\"extra\":\"marker\",\"data\":{\"extra\":\"marker\","), web), web).Contains("marker"), type + " drops what it doesn't know");
        }
        Round("computer", new SyncComputer("PC", "Windows", "1.0", new SyncKeyBlock(1, 4999), [new SyncInstalledAgent("claude", "Claude")]));
        Round("project", new SyncProject("app", "APP", "C:/app", "git@host.test:team/app"));
        Round("task", SyncTask.From(id, new TaskItem { Key = "APP-001", Title = "Fix…", Prompt = "Use password=Fake7secret", CreatedUtc = when, UpdatedUtc = when }));
        Round("agent", new SyncAgent(id, null, "claude", "opus", null, "auto", "T", "Reading", when));
        Round("schedule", new SyncSchedule(id, when, "daily", "claude", true));
        Round("need", new SyncNeed(null, "a", "decision", "Which one?", when, null));
        Round("orchestratorMessage", new SyncOrchestratorMessage("you", "Hello", when));
        Round("chat", new SyncChat(null, "claude", null, "T", id, null, when, when, null));
        Round("usage", new SyncUsage(true, null, when, [new SyncPlanUsage("claude", "5 hours", 12.3, when)], [new SyncTokenUsage("claude", "Today", 5)], [new SyncDayUsage(new DateOnly(2026, 12, 20), 5)], [new SyncModelUsage("opus", 5)]));
        Check(Throws(() => new SyncRecord<SyncData>(id, owner, 1, id, false, new SyncOrchestratorMessage("you", "x", when))), "a record of no type in particular can't be made");
        Check(SyncData.Types.Keys.ToHashSet().SetEquals(typeof(SyncData).Assembly.GetTypes().Where(t => t.BaseType == typeof(SyncData))), "every record type has its name");

        foreach (var message in new[] { new SyncMessage("user", "you", "Use password=Fake7secret", when, ["Read x"]), SyncMessage.Growing("assistant", null, "half a wor", null, null) })
        {
            var json = JsonSerializer.Serialize(message, web);
            Check(JsonSerializer.Serialize(JsonSerializer.Deserialize<SyncMessage>(json, web), web) == json, "a message reads back the same");
        }
    }

    static bool Throws(Action action)
    {
        try { action(); return false; } catch (Exception) { return true; }
    }

    // Long or hostile text is checked in time; the checks are off the window's thread, so seconds are fine and minutes aren't.
    static void Large()
    {
        var key = "sk-" + "Fake9ForTestingOnly98765";
        foreach (var (name, text) in new[]
        {
            ("prose", string.Concat(Enumerable.Repeat("The quick brown fox sets token = Next(); in src/Some/File2.cs…\n", 15000)) + key),
            ("JSON", JsonSerializer.Serialize(new { body = JsonSerializer.Serialize(new { a = string.Concat(Enumerable.Repeat("line \"x\"\n", 40000)) + key }) })),
            ("one word", new string('a', 300_000) + " " + key), ("dashes", new string('-', 300_000) + " " + key), ("dots", string.Concat(Enumerable.Repeat("a.-_", 75_000)) + " " + key),
            ("addresses", string.Concat(Enumerable.Repeat("http://a:", 30_000)) + " " + key), ("ends", string.Concat(Enumerable.Repeat("-----BEGIN PRIVATE KEY-----\n", 5_000)) + " " + key),
            ("ellipses", string.Concat(Enumerable.Repeat("a1b2c3…", 40_000)) + " " + key), ("spaces", "password:" + new string(' ', 300_000) + key), ("backslashes", new string('\\', 300_000) + " " + key)
        })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var clean = SyncText.Clean(text);
            Check(!clean.Contains("Fake9") && clean != SyncText.Hidden, "large " + name);
            Check(clock.Elapsed < TimeSpan.FromSeconds(15), "large " + name + " took " + clock.ElapsedMilliseconds + " ms");
        }
    }
}
