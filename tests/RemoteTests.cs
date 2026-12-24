using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SkreetOs;

// The phone web app's server (src\Remote): pairing, who may connect, and the API over real HTTP on this PC only.
internal static class RemoteTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task Run()
    {
        Settings();
        Pairing();
        Network();
        TailscaleOutput();
        FileNames();
        Projects();
        await Server();
        await StalledUpload();
        WebClient();
        await RemoteDiffTests.Run();
    }

    static void Settings()
    {
        var fresh = new AppConfig().Remote;
        Check(!fresh.Enabled && fresh.Listen == "tailscale" && fresh.Port == 8377 && fresh.Devices.Count == 0, "Phone access is off by default");
        Check(RemoteNetwork.Port(80) == 8377 && RemoteNetwork.Port(70000) == 8377 && RemoteNetwork.Port(9000) == 9000, "Bad ports fall back");
        Check(RemoteNetwork.Mode("internet") == "tailscale" && RemoteNetwork.Mode(null) == "tailscale" && RemoteNetwork.Mode("all") == "all", "Unknown modes fall back");
    }

    static void Pairing()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var auth = new RemoteAuth(null, () => now);
        List<RemoteDevice> saved = null;
        int paired = 0;
        auth.Changed += d => saved = d;
        auth.Paired += _ => paired++;

        Check(auth.Pair("", "x") == null && auth.Pair(null, null) == null, "No pairing without a code");
        var code = auth.NewCode();
        Check(code.Length == 9 && code[4] == '-' && auth.CodeExpiresUtc == now + RemoteAuth.CodeLife, "Code shape and expiry");
        Check(auth.Pair("AAAA-AAAA", "x") == null, "Wrong code");
        var token = auth.Pair(" " + code.ToLowerInvariant().Replace("-", " "), "My\niPhone");
        Check(token?.Length == 64 && paired == 1, "A code pairs, whatever its case and spacing");
        Check(auth.Pair(code, "again") == null && auth.CodeExpiresUtc == null, "A code works once");
        Check(saved.Count == 1 && !saved[0].Name.Contains('\n') && saved[0].TokenHash != token, "Device saved by hash");
        Check(!JsonSerializer.Serialize(saved).Contains(token), "The token itself is never saved");
        Check(auth.Check(token) == saved[0].Id && auth.Check(token[..63] + "!") == null && auth.Check(saved[0].TokenHash) == null && auth.Check(null) == null,
            "Only the token signs in, not its hash");

        code = auth.NewCode();
        for (int i = 0; i < RemoteAuth.MaxTries; i++) Check(auth.Pair("AAAA-AAAA", "x") == null, "Wrong try");
        Check(auth.Pair(code, "x") == null, "Five wrong tries end the code");
        code = auth.NewCode();
        now += RemoteAuth.CodeLife;
        Check(auth.Pair(code, "x") == null, "Codes expire");
        var old = auth.NewCode();
        auth.NewCode();
        Check(auth.Pair(old, "x") == null, "A new code replaces the old one");
        code = auth.NewCode();
        auth.CancelCode();
        Check(auth.Pair(code, "x") == null, "Cancelled code");

        // Saved and loaded again, as config.json does, next to a damaged entry.
        var again = new RemoteAuth(saved.Append(new RemoteDevice { Id = "bad", TokenHash = "zz" }), () => now);
        Check(again.Devices.Count == 1 && again.Check(token) == saved[0].Id, "Pairing survives a restart");
        now += RemoteAuth.IdleLife - TimeSpan.FromDays(1);
        Check(again.Check(token) != null, "Still paired before the idle limit");
        now += RemoteAuth.IdleLife + TimeSpan.FromDays(1);
        Check(again.Check(token) == null && again.Devices.Count == 0, "Unused for 90 days: pair again");

        var id = auth.Devices[0].Id;
        Check(auth.Remove(id) && !auth.Remove(id) && !auth.IsPaired(id), "Removed device");
        for (int i = 0; i < RemoteAuth.MaxDevices + 3; i++) { now += TimeSpan.FromMinutes(1); auth.Pair(auth.NewCode(), "d" + i); }
        Check(auth.Devices.Count == RemoteAuth.MaxDevices && auth.Devices.All(d => d.Name != "d0"), "The longest unused device makes room");
    }

    static void Network()
    {
        static bool Caller(string ip, string mode) => RemoteNetwork.CallerAllowed(IPAddress.Parse(ip), mode);
        foreach (var mode in RemoteNetwork.Modes)
        {
            Check(Caller("127.0.0.1", mode) && Caller("::1", mode) && Caller("::ffff:127.0.0.1", mode), "This PC, " + mode);
            Check(!Caller("8.8.8.8", mode) && !Caller("2606:4700::1111", mode) && !Caller("::ffff:8.8.8.8", mode), "Never the internet, " + mode);
            Check(!Caller("100.63.255.255", mode) && !Caller("100.128.0.1", mode), "Edges of the tailnet range, " + mode);
            Check(Caller("100.101.102.103", mode) == (mode != "local") && Caller("fd7a:115c:a1e0::5", mode) == (mode != "local"), "Tailnet, " + mode);
            Check(Caller("192.168.1.20", mode) == (mode == "all") && !Caller("172.32.0.1", mode), "Home network, " + mode);
        }
        Check(!RemoteNetwork.CallerAllowed(null, "all"), "Unknown caller");

        var ts = new TailscaleInfo(new[] { IPAddress.Parse("100.101.102.103") }, "my-pc.tail1234.ts.net", null, false);
        foreach (var ok in new[] { "localhost", "127.0.0.1", "[::1]", "100.101.102.103", "my-pc", "MY-PC.tail1234.ts.net", "DESK", "desk.local", "192.168.1.5" })
            Check(RemoteNetwork.HostAllowed(ok, ts, "DESK"), "Host " + ok);
        foreach (var bad in new[] { "", null, "evil.example", "8.8.8.8", "other.tail9999.ts.net", "my-pc.tail1234.ts.net.evil.example", "localhost.evil.example" })
            Check(!RemoteNetwork.HostAllowed(bad, ts, "DESK"), "Host refused: " + bad);

        Check(RemoteNetwork.ListenOn("all", ts.Addresses) == null, "Every interface only when chosen");
        Check(RemoteNetwork.ListenOn("local", ts.Addresses).Single().Equals(IPAddress.Loopback), "This PC only");
        Check(RemoteNetwork.ListenOn("tailscale", ts.Addresses).SequenceEqual(new[] { IPAddress.Loopback, ts.Addresses[0] }), "Tailnet and this PC");
        Check(RemoteNetwork.ListenOn("tailscale", TailscaleInfo.None.Addresses).Single().Equals(IPAddress.Loopback), "No tailnet: not the home network instead");
    }

    static void TailscaleOutput()
    {
        Check(RemoteNetwork.DnsNameFrom("""{"Self":{"DNSName":"my-pc.tail1234.ts.net."}}""") == "my-pc.tail1234.ts.net", "MagicDNS name");
        foreach (var odd in new[] { null, "", "not json", "{}", """{"Self":{"DNSName":""}}""" })
            Check(RemoteNetwork.DnsNameFrom(odd) == null, "No MagicDNS name: " + odd);

        const string serve = """
            {"TCP":{"443":{"HTTPS":true}},"Web":{"my-pc.tail1234.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:8377"}}}}FUNNEL}
            """;
        var (url, funnel) = RemoteNetwork.ServeFrom(serve.Replace("FUNNEL", ""), 8377);
        Check(url == "https://my-pc.tail1234.ts.net" && !funnel, "tailscale serve address");
        Check(RemoteNetwork.ServeFrom(serve.Replace("FUNNEL", ""), 9000).Url == null, "Another app's port");
        Check(RemoteNetwork.ServeFrom(serve.Replace("FUNNEL", ""","AllowFunnel":{"my-pc.tail1234.ts.net:443":true}"""), 8377).Funnel, "Funnel noticed");
        Check(RemoteNetwork.ServeFrom("{}", 8377).Url == null && RemoteNetwork.ServeFrom("oops", 8377).Url == null, "Nothing served");
    }

    // A phone's file name ends up on the disk and in a prompt.
    static void FileNames()
    {
        foreach (var (given, safe) in new[]
        {
            ("IMG_0001.jpeg", "IMG_0001.jpeg"), ("..\\..\\evil.exe", "evil.exe"), ("/etc/passwd", "passwd"), ("a:b?.txt", "a_b_.txt"), ("", "file"), (null, "file"), ("..", "file"),
            ("x.txt\n- C:\\secret", "secret"), ("a\nb\u202Egpj.mov", "abgpj.mov"), ("CON.txt", "_CON.txt"), ("Été 🎉.png", "Été 🎉.png"), ("trail. ", "trail")
        })
            Check(RemoteUploads.SafeName(given) == safe, $"File name {given} became {RemoteUploads.SafeName(given)}");
        Check(RemoteUploads.SafeName(new string('x', 400) + ".mov") == new string('x', 80) + ".mov", "Long names keep their extension");
    }

    static void Projects()
    {
        var root = Path.Combine(Path.GetTempPath(), "SkreetOs-projects-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Free space is asked where the files go, not at "/": SteamOS's is small and full while /home has room.
            Directory.CreateDirectory(root);
            Check(RemoteUploads.MeasureAt(Path.Combine(root, "not", "yet"), windows: false) == root && RemoteUploads.MeasureAt(root, windows: false) == root, "Linux: the disk the folder is on");
            if (OperatingSystem.IsWindows()) Check(RemoteUploads.MeasureAt(root, windows: true) == Path.GetPathRoot(root), "Windows: the drive");
            Check(new RemoteUploads(Path.Combine(root, "phone")).HasRoom(1), "Room for a photo");

            var settings = new TaskSettings { ProjectsFolder = Path.Combine(root, "projects") };
            foreach (var bad in new[] { null, " ", "..", ".git", "-x", "a/b", "a\\b", "../up", "C:\\x", "a\nb", "CON", "end.", new string('x', 81) })
                Check(ProjectFolders.Create(settings, bad) is { Folder: null, Problem: not null }, "Not a project name: " + bad);
            Check(!Directory.Exists(settings.ProjectsFolder) && settings.Projects.Count == 0, "Bad names make nothing");
            var (made, _) = ProjectFolders.Create(settings, " My app ");
            Check(made == Path.Combine(settings.ProjectsFolder, "My app") && Directory.Exists(made) && settings.Projects.SequenceEqual(new[] { made }), "A project folder is made and remembered");
            Check(ProjectFolders.Create(settings, "My app") is { Folder: null } again && again.Problem.Contains("already"), "Not twice");
        }
        finally { Directory.Delete(root, true); }
    }

    // ---------------- over HTTP ----------------
    static async Task Server()
    {
        var host = new FakeHost();
        var auth = new RemoteAuth();
        var folder = Path.Combine(Path.GetTempPath(), "SkreetOs-uploads-" + Guid.NewGuid().ToString("N"));
        var server = new RemoteServer(host, auth, folder) { Tick = TimeSpan.FromMilliseconds(50) };
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        int port = server.Port;
        var site = $"http://127.0.0.1:{port}";
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(site), Timeout = TimeSpan.FromSeconds(20) };
        string cookie = null;

        async Task<(int Status, string Body, HttpResponseMessage Raw)> Ask(string path, object body = null, Action<HttpRequestMessage> change = null)
        {
            var r = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
            if (body != null)
            {
                r.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                r.Headers.Add("Origin", site);
            }
            if (cookie != null) r.Headers.Add("Cookie", cookie);
            change?.Invoke(r);
            var a = await http.SendAsync(r);
            return ((int)a.StatusCode, await a.Content.ReadAsStringAsync(), a);
        }
        async Task Expect(int status, string what, string path, object body = null, Action<HttpRequestMessage> change = null)
        {
            var got = await Ask(path, body, change);
            Check(got.Status == status, $"{what}: expected {status}, got {got.Status} {got.Body}");
        }
        static Action<HttpRequestMessage> From(string origin) => r =>
        {
            r.Headers.Remove("Origin");
            if (origin != null) r.Headers.Add("Origin", origin);
        };

        try
        {
            // The app's own files: no pairing needed, and nothing private in them.
            foreach (var (path, type) in new[] { ("/", "text/html"), ("/app.js", "text/javascript"), ("/uploads.js", "text/javascript"), ("/usage.js", "text/javascript"), ("/files.js", "text/javascript"), ("/style.css", "text/css"), ("/sw.js", "text/javascript"),
                                                 ("/manifest.webmanifest", "application/manifest+json"), ("/apple-touch-icon.png", "image/png"), ("/icon-512.png", "image/png") })
            {
                var a = await Ask(path);
                Check(a.Status == 200 && a.Raw.Content.Headers.ContentType.MediaType == type, "File " + path);
                Check(a.Raw.Headers.GetValues("Content-Security-Policy").Single().Contains("default-src 'none'"), "CSP on " + path);
            }
            Check(!(await Ask("/sw.js")).Body.Contains("__BUILD__"), "Service worker has a version");
            var tag = (await Ask("/app.js")).Raw.Headers.ETag;
            await Expect(304, "Unchanged file", "/app.js", null, r => r.Headers.IfNoneMatch.Add(tag));
            await Expect(404, "Unknown file", "/config.json");
            using (var manifest = JsonDocument.Parse((await Ask("/manifest.webmanifest")).Body))
                foreach (var icon in manifest.RootElement.GetProperty("icons").EnumerateArray())
                    await Expect(200, "Manifest icon", icon.GetProperty("src").GetString());

            // Nothing without pairing.
            foreach (var path in new[] { "state", "events", "usage", "tasks/1", "tasks/1/changes", "tasks/1/diff?file=0123456789abcdef", "agents/a-1/messages", "agents/a-1/file?path=a.txt", "nonsense" }) await Expect(401, "Unpaired GET " + path, "/api/" + path);
            foreach (var path in new[] { "tasks", "projects", "tasks/1/move", "tasks/1/launch", "agents/a-1/messages", "agents/a-1/files", "agents/a-1/links", "agents/a-1/discard", "agents/a-1/stop", "orchestrator", "orchestrator/clear", "needs/5/done", "approvals/ap1", "unpair" })
                await Expect(401, "Unpaired POST " + path, "/api/" + path, new { text = "hi" }, r => { if (path.EndsWith("/files")) r.Content = Bytes(new byte[10]); });
            Check(!Directory.Exists(folder), "An unpaired phone writes nothing");
            Check((await Ask("/api/session")).Body.Contains("false") && host.Calls.Count == 0, "Nothing reached SkreetOs");
            await Expect(403, "Wrong code", "/api/pair", new { code = "AAAA-AAAA", name = "x" });

            var code = auth.NewCode();
            await Expect(403, "Pairing from another site", "/api/pair", new { code, name = "x" }, From("http://evil.example"));
            var pair = await Ask("/api/pair", new { code, name = "Test phone" });
            var set = pair.Raw.Headers.GetValues("Set-Cookie").Single();
            Check(pair.Status == 200 && set.Contains("httponly", StringComparison.OrdinalIgnoreCase) && set.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), "Cookie flags");
            cookie = set.Split(';')[0];
            var token = cookie.Split('=')[1];
            Check(!pair.Body.Contains(token), "The token is only in the cookie");
            Check((await Ask("/api/session")).Body.Contains("true"), "Paired");
            await Expect(403, "Code used twice", "/api/pair", new { code, name = "y" });

            // Behind `tailscale serve` (HTTPS) the cookie is Secure.
            var https = await Ask("/api/pair", new { code = auth.NewCode(), name = "https" }, r =>
            {
                From("https://my-pc.tail1234.ts.net")(r);
                r.Headers.Host = "my-pc.tail1234.ts.net";
                r.Headers.Add("X-Forwarded-Proto", "https");
            });
            var secure = https.Raw.Headers.GetValues("Set-Cookie").Single();
            Check(secure.StartsWith("__Host-skreetos=") && secure.Contains("secure", StringComparison.OrdinalIgnoreCase), "Secure cookie over HTTPS");

            // Other sites, other names, Funnel, and malformed requests.
            await Expect(403, "No origin", "/api/orchestrator", new { text = "hi" }, From(null));
            await Expect(403, "Null origin", "/api/orchestrator", new { text = "hi" }, From("null"));
            await Expect(403, "Another port", "/api/orchestrator", new { text = "hi" }, From("http://127.0.0.1:1"));
            await Expect(403, "Cross-site read", "/api/state", null, r => r.Headers.Add("Sec-Fetch-Site", "cross-site"));
            await Expect(403, "DNS rebinding", "/api/state", null, r => r.Headers.Host = "evil.example");
            await Expect(403, "Funnel", "/", null, r => r.Headers.Add("Tailscale-Funnel-Request", "?1"));
            await Expect(415, "Form post", "/api/orchestrator", "text=hi", r => r.Content = new StringContent("text=hi", Encoding.UTF8, "text/plain"));
            await Expect(400, "Broken JSON", "/api/orchestrator", "{oops");
            await Expect(400, "Not an object", "/api/orchestrator", "[1]");
            await Expect(413, "Huge body", "/api/orchestrator", new { text = new string('x', RemoteServer.MaxBody) });
            await Expect(400, "Long text", "/api/orchestrator", new { text = new string('x', RemoteServer.MaxText + 1) });
            await Expect(400, "Empty message", "/api/agents/a-1/messages", new { text = "  " });
            await Expect(400, "Empty task", "/api/tasks", new { title = "x" });
            await Expect(400, "Unknown answer", "/api/approvals/ap1", new { choice = "always" });
            await Expect(404, "Unknown path", "/api/nonsense");
            Check(host.Calls.Count == 0, "Refused requests never reach SkreetOs: " + string.Join(", ", host.Calls));

            // Reading.
            var state = await Ask("/api/state");
            using (var d = JsonDocument.Parse(state.Body))
            {
                Check(d.RootElement.GetProperty("tasks")[0].GetProperty("key").GetString() == "SKR-001", "State: tasks");
                Check(d.RootElement.GetProperty("approvals")[0].GetProperty("id").GetString() == "ap1", "State: approvals");
            }
            Check(!state.Body.Contains(token) && state.Raw.Headers.CacheControl.NoStore, "State holds no token and isn't cached");
            Check((await Ask("/api/tasks/1")).Body.Contains("Do it") && (await Ask("/api/agents/a-1/messages")).Body.Contains("Hello"), "Task and messages");
            await Expect(404, "Unknown task", "/api/tasks/99");
            await Expect(404, "Unknown agent", "/api/agents/zzz/messages");

            // Doing.
            await Expect(200, "Create", "/api/tasks", new { title = "T", prompt = "P", folder = "C:\\x", priority = "high", provider = "claude", launch = true, worktree = false });
            await Expect(200, "Move", "/api/tasks/1/move", new { to = "Qa" });
            await Expect(200, "Launch", "/api/tasks/1/launch", new { provider = "codex" });
            await Expect(200, "Message", "/api/agents/a-1/messages", new { text = " hi " });
            await Expect(200, "Stop", "/api/agents/a-1/stop", new { });
            await Expect(200, "Orchestrator", "/api/orchestrator", new { text = "plan" });
            await Expect(200, "Clear the orchestrator", "/api/orchestrator/clear", new { });
            await Expect(404, "Unknown orchestrator route", "/api/orchestrator/nonsense", new { });
            await Expect(200, "Need", "/api/needs/5/done", new { });
            await Expect(200, "Allow", "/api/approvals/ap1", new { choice = "allow" });
            await Expect(200, "Deny and stop", "/api/approvals/ap1", new { choice = "stop" });
            var want = new[] { "create T|P|C:\\x|high|claude|True|False", "move 1 Qa", "launch 1 codex", "send a-1 hi", "stop a-1", "orchestrator plan", "clear orchestrator", "need 5",
                               "approve ap1 AllowOnce", "approve ap1 DenyAndStop" };
            Check(host.Calls.SequenceEqual(want), "Actions arrive as sent: " + string.Join("; ", host.Calls));

            // Photos, videos and files: uploaded first, then named by ID in a message.
            host.Calls.Clear();
            async Task<string> Upload(string name, byte[] bytes, string agent = "a-1")
            {
                var a = await Ask($"/api/agents/{agent}/files?name={Uri.EscapeDataString(name)}", new { }, r => r.Content = Bytes(bytes));
                Check(a.Status == 200 && !a.Body.Contains("\\"), $"Upload {name}: {a.Status} {a.Body}");
                using var d = JsonDocument.Parse(a.Body);
                return d.RootElement.GetProperty("id").GetString();
            }
            string[] OnDisk() => Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : Array.Empty<string>();
            var video = new byte[3 * 1024 * 1024 + 7];   // far over the JSON limit
            new Random(1).NextBytes(video);
            var (one, two) = (await Upload("image.jpg", new byte[] { 1, 2, 3 }), await Upload("image.jpg", video));
            await Expect(200, "Message with files", "/api/agents/a-1/messages", new { text = "look", files = new[] { one, two } });
            Check(host.Calls.SequenceEqual(new[] { "send a-1 look" }) && host.Files.Select(Path.GetFileName).SequenceEqual(new[] { "image.jpg", "image (2).jpg" }), "Files arrive with the message, in order");
            Check(File.ReadAllBytes(host.Files[1]).SequenceEqual(video), "The file is intact");
            await Expect(409, "Files sent twice", "/api/agents/a-1/messages", new { text = "again", files = new[] { one } });
            await Expect(200, "Only a file", "/api/agents/a-1/messages", new { text = "", files = new[] { await Upload("notes.pdf", new byte[5]) } });
            Check(host.Files.Count == 1 && host.Files[0].EndsWith("notes.pdf"), "A message can be just a file");

            var mine = await Upload("b.txt", new byte[5]);
            await Expect(409, "Another agent's file", "/api/agents/b-2/messages", new { text = "x", files = new[] { mine } });
            await Expect(409, "A path instead of an ID", "/api/agents/a-1/messages", new { text = "x", files = new[] { "C:\\Windows\\win.ini" } });
            await Expect(400, "Too many files", "/api/agents/a-1/messages", new { text = "x", files = Enumerable.Repeat(mine, RemoteUploads.MaxPerMessage + 1) });
            var phone = cookie;
            cookie = (await Ask("/api/pair", new { code = auth.NewCode(), name = "other" })).Raw.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            await Expect(409, "Another phone's file", "/api/agents/a-1/messages", new { text = "x", files = new[] { mine } });
            cookie = phone;
            host.Refuse = "Busy";
            await Expect(409, "Refused message", "/api/agents/a-1/messages", new { text = "x", files = new[] { mine } });
            host.Refuse = null;
            await Expect(200, "Its files can be sent again", "/api/agents/a-1/messages", new { text = "x", files = new[] { mine } });
            var gone = await Upload("gone.txt", new byte[5]);
            int before = OnDisk().Length;
            await Expect(200, "Discard", "/api/agents/a-1/discard", new { file = gone });
            await Expect(200, "Discard a sent file", "/api/agents/a-1/discard", new { file = mine });
            Check(OnDisk().Length == before - 1 && File.Exists(host.Files[0]), "Discarding deletes only what wasn't sent");

            // A refusal is readable even when the phone is still sending: before, the connection was cut and the phone never knew why.
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                var s = tcp.GetStream();
                await s.WriteAsync(Encoding.ASCII.GetBytes($"POST /api/agents/zzz/files?name=a.jpg HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: {site}\r\nCookie: {cookie}\r\n" +
                    $"Content-Type: application/octet-stream\r\nContent-Length: {video.Length}\r\n\r\n"));
                await Task.Delay(100);
                await s.WriteAsync(video);
                var said = "";
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var buffer = new byte[4096];
                while (!said.Contains("open in SkreetOs") && await s.ReadAsync(buffer, limit.Token) is > 0 and var got) said += Encoding.UTF8.GetString(buffer, 0, got);
                Check(said.Contains("404") && said.Contains("open in SkreetOs"), "A refused upload says why: " + said);
            }

            // A new agent's photos: uploaded under an ID the phone made up, and given to the agent when it starts.
            host.Calls.Clear();
            string drafted = "new-0123456789abcdef0123456789abcdef", other = "new-" + new string('a', 32);
            Check(RemoteUploads.IsDraft(drafted) && !RemoteUploads.IsDraft("new-1") && !RemoteUploads.IsDraft("new-" + new string('G', 32)) && !RemoteUploads.IsDraft(null), "Draft IDs");
            object NewAgent(string id, bool launch, params string[] files) => new { prompt = "Look", folder = "C:\\x", provider = "claude", launch, draft = id, files };
            var (p1, p2) = (await Upload("image.jpg", new byte[] { 1, 2, 3 }, drafted), await Upload("image.jpg", video, drafted));
            await Expect(400, "Files without an agent", "/api/tasks", NewAgent(drafted, false, p1));
            await Expect(400, "Files of an open agent", "/api/tasks", NewAgent("a-1", true, p1));
            await Expect(409, "Another draft's files", "/api/tasks", NewAgent(other, true, p1));
            Check(host.Calls.Count == 0, "Refused before a task is filed");
            host.Refuse = "Every pane is in use";
            await Expect(409, "A launch that fails", "/api/tasks", NewAgent(drafted, true, p1, p2));
            host.Refuse = null;
            var began = await Ask("/api/tasks", NewAgent(drafted, true, p1, p2));
            Check(began.Status == 200 && began.Body.Contains("\"agentId\":\"a-1\""), "The answer names the new agent: " + began.Body);
            Check(host.Files.Select(Path.GetFileName).SequenceEqual(new[] { "image.jpg", "image (2).jpg" }) && File.ReadAllBytes(host.Files[1]).SequenceEqual(video), "The new agent gets the photos");
            await Expect(409, "Sent once", "/api/tasks", NewAgent(drafted, true, p1));
            await Expect(200, "Without photos", "/api/tasks", NewAgent(drafted, true));
            Check(host.Files.Count == 0, "No photos, none given");
            var dropped = await Upload("c.jpg", new byte[5], drafted);
            before = OnDisk().Length;
            await Expect(200, "Discard from a new agent", "/api/agents/" + drafted + "/discard", new { file = dropped });
            Check(OnDisk().Length == before - 1, "A removed photo is deleted");

            void File5(HttpRequestMessage r) => r.Content = Bytes(new byte[5]);
            await Expect(404, "File for an unknown agent", "/api/agents/zzz/files?name=a.txt", new { }, File5);
            await Expect(415, "File as JSON", "/api/agents/a-1/files?name=a.txt", new { });
            await Expect(403, "File from another site", "/api/agents/a-1/files?name=a.txt", new { }, r => { File5(r); From("http://evil.example")(r); });
            async Task<string> Raw(long length, int send)   // announces length bytes, sends some and hangs up
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                var s = tcp.GetStream();
                await s.WriteAsync(Encoding.ASCII.GetBytes($"POST /api/agents/a-1/files?name=cut.mov HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: {site}\r\nCookie: {cookie}\r\n" +
                    $"Content-Type: application/octet-stream\r\nContent-Length: {length}\r\n\r\n"));
                if (send > 0) { await s.WriteAsync(new byte[send]); await Task.Delay(300); return null; }
                return await new StreamReader(s).ReadLineAsync();
            }
            Check((await Raw(RemoteUploads.MaxFile + 1, 0)).Contains("413"), "Too large a file is refused before it's sent");
            before = OnDisk().Length;
            await Raw(1000, 500);
            for (int i = 0; i < 50 && OnDisk().Length != before; i++) await Task.Delay(100);
            Check(OnDisk().Length == before, "A cut-off upload leaves nothing behind");

            // Sent files are cleared after 30 days, at the next upload.
            var old = OnDisk()[0];
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-31));
            await Upload("new.txt", new byte[5]);
            Check(!File.Exists(old), "Old files are cleared");
            host.Calls.Clear();

            // A message that looks like it holds a key is held back until you say Send anyway, and never comes back unmasked.
            host.Calls.Clear();
            var key = "ghp_" + "a1B2c3D4e5F6g7H8i9J0k1L2m3N4o5P6q7R8";
            foreach (var (path, body, sent) in new (string, object, object)[]
            {
                ("/api/agents/a-1/messages", new { text = "use " + key }, new { text = "use " + key, sendAnyway = true }),
                ("/api/orchestrator", new { text = "use " + key }, new { text = "use " + key, sendAnyway = true }),
                ("/api/tasks", new { prompt = "use " + key }, new { prompt = "use " + key, sendAnyway = true }),
                ("/api/tasks", new { prompt = "deploy", title = key }, new { prompt = "deploy", title = key, sendAnyway = true }),
                ("/api/tasks/1/launch", new { prompt = "use " + key }, new { prompt = "use " + key, sendAnyway = true })
            })
            {
                var held = await Ask(path, body);
                Check(held.Status == 422 && held.Body.Contains("\"secret\"") && held.Body.Contains("GitHub token") && !held.Body.Contains(key[5..]), "Key held back on " + path);
                Check(host.Calls.Count == 0, "A held message never reaches SkreetOs: " + path);
                await Expect(200, "Send anyway on " + path, path, sent);
                Check(host.Calls.Count == 1, "Sent once: " + path);
                host.Calls.Clear();
            }
            // The phone starts an agent without sending the task's saved prompt, so that is checked too.
            host.Prompt = "use " + key;
            var launch = await Ask("/api/tasks/1/launch", new { provider = "codex" });
            Check(launch.Status == 422 && !launch.Body.Contains(key[5..]) && host.Calls.Count == 0, "A key in the saved prompt holds the launch back");
            await Expect(200, "Launch anyway", "/api/tasks/1/launch", new { provider = "codex", sendAnyway = true });
            host.Prompt = "Do it";
            host.Calls.Clear();
            // A task that waits on others: the page is told, and may ask again with your word for it.
            host.Waits = "SKR-001 still waits on SKR-002 (Backlog).";
            var waits = await Ask("/api/tasks/1/launch", new { provider = "codex" });
            Check(waits.Status == 409 && waits.Body.Contains("\"waiting\":true") && waits.Body.Contains("SKR-002") && host.Calls.Count == 0, "A task that waits isn't started: " + waits.Body);
            await Expect(200, "Start anyway", "/api/tasks/1/launch", new { provider = "codex", startWaiting = true });
            Check(host.Calls.Single() == "launch 1 codex anyway", "with your word for it");
            host.Waits = null;
            host.Calls.Clear();
            host.Refuse = "Not now";
            var refused = await Ask("/api/tasks/1/move", new { to = "Qa" });
            Check(refused.Status == 409 && refused.Body.Contains("Not now") && !refused.Body.Contains("waiting"), "SkreetOs's reason is passed on");
            host.Refuse = null;
            host.Break = true;
            var broken = await Ask("/api/tasks/1");
            Check(broken.Status == 500 && !broken.Body.Contains("secret detail"), "Errors don't leak details");
            host.Break = false;

            // Live updates: everything first, then only what changed, and the end when the phone is removed.
            var ask = new HttpRequestMessage(HttpMethod.Get, "/api/events");
            ask.Headers.Add("Cookie", cookie);
            using var stream = await http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead);
            using var lines = new StreamReader(await stream.Content.ReadAsStreamAsync());
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            async Task<(string Name, string Data)> Event()
            {
                string name = null;
                while (await lines.ReadLineAsync(patience.Token) is string l)
                {
                    if (l.StartsWith("event: ")) name = l[7..];
                    else if (l.StartsWith("data: ")) return (name, l[6..]);
                }
                return (null, null);
            }
            Check(stream.Content.Headers.ContentType.MediaType == "text/event-stream", "Event stream");
            var first = new List<string>();
            for (int i = 0; i < 7; i++) first.Add((await Event()).Name);
            Check(first.SequenceEqual(new[] { "tasks", "agents", "needs", "approvals", "orchestrator", "update", "options" }), "First batch: " + string.Join(",", first));
            host.Title = "Renamed";
            var next = await Event();
            Check(next.Name == "tasks" && next.Data.Contains("Renamed"), "Only the changed part is sent: " + next.Name);
            auth.Remove(auth.Check(token));
            Check((await Event()).Name == null, "Removing a phone ends its stream");
            await Expect(401, "Removed phone", "/api/state");

            // Unpairing from the phone.
            cookie = null;
            var last = await Ask("/api/pair", new { code = auth.NewCode(), name = "z" });
            cookie = last.Raw.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            await Expect(200, "Unpair", "/api/unpair", new { });
            await Expect(401, "After unpairing", "/api/state");

            // A taken port is reported.
            var second = new RemoteServer(host, auth);
            bool taken = false;
            try { await second.StartAsync(new[] { IPAddress.Loopback }, port, "local"); } catch (IOException) { taken = true; }
            Check(taken && !second.Running, "Port in use");
        }
        finally
        {
            await server.StopAsync();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        Check(!server.Running, "Stopped");
        using var probe = new TcpListener(IPAddress.Loopback, port);   // stopping frees the port
        probe.Start();
        probe.Stop();
    }

    // A phone that goes silent partway, without hanging up: the server lets go of it, and other uploads go on.
    static async Task StalledUpload()
    {
        var auth = new RemoteAuth();
        var folder = Path.Combine(Path.GetTempPath(), "SkreetOs-stalled-" + Guid.NewGuid().ToString("N"));
        var server = new RemoteServer(new FakeHost(), auth, folder) { QuietUpload = TimeSpan.FromSeconds(1) };
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        var token = auth.Pair(auth.NewCode(), "phone");
        var phones = new List<TcpClient>();
        try
        {
            async Task<NetworkStream> Send(int length, int send)
            {
                var tcp = new TcpClient();
                phones.Add(tcp);
                await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
                var s = tcp.GetStream();
                await s.WriteAsync(Encoding.ASCII.GetBytes($"POST /api/agents/a-1/files?name=p.jpg HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nOrigin: http://127.0.0.1:{server.Port}\r\n" +
                    $"Cookie: skreetos={token}\r\nContent-Type: application/octet-stream\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n"));
                await s.WriteAsync(new byte[send]);
                return s;
            }
            var stuck = new List<NetworkStream>();
            for (int i = 0; i < RemoteServer.MaxUploads; i++) stuck.Add(await Send(2_000_000, 300_000));   // enough to look fast on average
            foreach (var s in stuck)
                Check((await new StreamReader(s).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30))).Contains("408"), "A silent upload is ended with an answer");
            Check((await new StreamReader(await Send(500, 500)).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10))).Contains("200 OK"), "Its place is free again");
            Check(Directory.GetFiles(folder, "*.part", SearchOption.AllDirectories).Length == 0, "Nothing half-written stays");
        }
        finally
        {
            foreach (var p in phones) p.Dispose();
            await server.StopAsync();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    // The page's own upload code (tests\web), when this PC has Node.js.
    static void WebClient([System.Runtime.CompilerServices.CallerFilePath] string here = null)
    {
        if (CliLauncher.FindNode() is not string node) { Console.WriteLine("  (web client checks skipped: Node.js isn't installed)"); return; }
        var psi = new System.Diagnostics.ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
                                                                  ArgumentList = { "--test" } };
        foreach (var file in Directory.GetFiles(Path.Combine(Path.GetDirectoryName(here), "web"), "*.test.mjs")) psi.ArgumentList.Add(file);
        using var p = System.Diagnostics.Process.Start(psi);
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Check(p.ExitCode == 0, "Web client checks failed:\n" + output);
    }

    static ByteArrayContent Bytes(byte[] bytes)
    {
        var c = new ByteArrayContent(bytes);
        c.Headers.ContentType = new("application/octet-stream");
        return c;
    }

    internal sealed class FakeHost : IRemoteHost
    {
        public IReadOnlyList<string> Files = Array.Empty<string>();   // what the last message came with
        public readonly List<string> Calls = new();
        public string Refuse;
        public string Waits;   // why a launch needs Start anyway
        public volatile string Title = "First task";
        public bool Break;
        public string Prompt = "Do it";
        public RemoteUsage Measured;   // null: a host that measures no usage (UsageTests)
        public readonly List<TaskItem> Reviewed = new();   // tasks with a worktree (RemoteDiffTests)

        Task<RemoteResult> Did(string call)
        {
            if (Refuse != null) return Task.FromResult(new RemoteResult(false, Refuse));
            Calls.Add(call);
            return Task.FromResult(new RemoteResult(true, "Done", call.StartsWith("create") ? "a-1" : null));
        }

        public Task<RemoteState> State() => Task.FromResult(new RemoteState(
            new[] { new RemoteTask(1, "SKR-001", Title, "Backlog", "high", false, "Demo", null, null, new[] { "Qa" }, Array.Empty<RemoteTaskAgent>()) },
            new[] { new RemoteAgent("a-1", "Agent", "Claude", null, "Idle", "Idle", null, "C:\\x", 1, "SKR-001", 0, "1") },
            Array.Empty<RemoteNeed>(),
            new[] { new RemoteApproval("ap1", "a-1", "Agent", "Bash", "Run it", "dir", "C:\\x", "Low", null, true, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)) },
            new RemoteOrchestrator(false, false, Array.Empty<RemoteMessage>()),
            new RemoteOptions(new[] { "C:\\x" }, "C:\\x", new[] { new RemoteProvider("claude", "Claude") }, "claude")));
        Task<RemoteUsage> IRemoteHost.Usage() => Task.FromResult(Measured ?? RemoteUsage.None("Usage is not available on this computer"));
        public Task<RemoteTaskDetail> TaskDetail(long id) => Break ? throw new InvalidOperationException("secret detail")
            : Task.FromResult(id == 1 ? new RemoteTaskDetail(1, Prompt, null, "C:\\x") : null);
        public Task<RemoteChanges> TaskChanges(long id) => Task.FromResult(RemoteDiffs.List(Reviewed.FirstOrDefault(t => t.Id == id)));
        public Task<RemoteDiff> TaskDiff(long id, string file) => Task.FromResult(RemoteDiffs.Diff(Reviewed.FirstOrDefault(t => t.Id == id), file));
        public readonly Dictionary<string, RemoteFolders> Folders = new();   // agents whose files can be asked for (FileLinkViewTests)
        public Task<RemoteFolders> AgentFolders(string id) => Task.FromResult(Folders.GetValueOrDefault(id));
        public Task<IReadOnlyList<RemoteMessage>> AgentMessages(string id) =>
            Task.FromResult<IReadOnlyList<RemoteMessage>>(id == "a-1" ? new[] { new RemoteMessage("agent", "Claude", "Hello", null, null) } : null);
        public Task<RemoteResult> CreateTask(RemoteNewTask t) { Files = t.Files; return Did($"create {t.Title}|{t.Prompt}|{t.Folder}|{t.Priority}|{t.Provider}|{t.Launch}|{t.Worktree}"); }
        public Task<RemoteResult> CreateProject(string name) => Did("project " + name);
        public Task<RemoteResult> MoveTask(long id, string to) => Did($"move {id} {to}");
        public Task<RemoteResult> LaunchTask(long id, string provider, string prompt, bool startWaiting = false) => Waits != null && !startWaiting ? Task.FromResult(new RemoteResult(false, Waits, Waiting: true)) : Did($"launch {id} {provider}" + (startWaiting ? " anyway" : ""));
        public Task<RemoteResult> SendToAgent(string id, string text, IReadOnlyList<string> files) { Files = files; return Did($"send {id} {text}"); }
        public Task<RemoteResult> StopAgent(string id) => Did("stop " + id);
        public Task<RemoteResult> SendToOrchestrator(string text) => Did("orchestrator " + text);
        public Task<RemoteResult> ClearOrchestrator() => Did("clear orchestrator");
        public Task<RemoteResult> ResolveNeed(long id) => Did("need " + id);
        public Task<RemoteResult> AnswerApproval(string id, ApprovalChoice choice) => Did($"approve {id} {choice}");
    }
}
