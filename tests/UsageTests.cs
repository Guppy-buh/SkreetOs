using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SkreetOs;

// What SkreetOs measures about usage (src\UsageReport.cs), and GET /api/usage, which sends it to the phone.
internal static class UsageTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static readonly DateTime Now = new(2026, 3, 15, 10, 30, 0, DateTimeKind.Local);
    static readonly DateTime Reset = new(2026, 3, 15, 18, 0, 0, DateTimeKind.Utc), Seen = Now.ToUniversalTime().AddMinutes(-3);

    static SessionInfo Session(string tool, string name, long tokens, DateTime at, string model = null) =>
        new() { Source = tool, SourceName = name, Tokens = tokens, Updated = at, Model = model };

    static PlanUsage.Window[] NoPlan(string tool) => Array.Empty<PlanUsage.Window>();
    static PlanUsage.Window[] SomePlan(string tool) => tool != "claude" ? NoPlan(tool)
        : new[] { new PlanUsage.Window("Weekly", 0.5, Seen, Reset.AddDays(3)), new PlanUsage.Window("5 hours", 0.1234, Seen.AddMinutes(-1), Reset) };

    static ScanResult Scanned() => new()
    {
        At = Now.AddMinutes(-5),
        Sessions =
        {
            Session("claude", "Claude Code", 100, Now.Date.ToUniversalTime(), "opus"),              // the first moment of today, as files report it (UTC)
            Session("claude", "Claude Code", 20, Now.Date.AddTicks(-1), "sonnet"),                  // the last of yesterday
            Session("codex", "Codex", 3000, Now.Date.AddDays(-6), "gpt"),                           // the first of the 7 days
            Session("codex", "Codex", 400, Now.Date.AddDays(-6).AddTicks(-1), "gpt"),               // just before them
            Session("codex", "Codex", 50, Now.Date.AddDays(-13), " "),                              // the first of the 14 days, model unknown
            Session("claude", "Claude Code", 7, Now.Date.AddDays(-29), "opus"),                     // the first of the 30 days
            Session("claude", "Claude Code", 9000, Now.Date.AddDays(-29).AddTicks(-1), "old"),      // just before them
            Session("gemini", "Gemini CLI", 0, Now, "flash")                                        // no token count
        }
    };

    public static async Task Run()
    {
        Numbers();
        Nothing();
        await Endpoint();
    }

    static void Numbers()
    {
        var u = new UsageReport(Scanned(), Now, SomePlan).ForPhone();
        Check(u.Available && u.Reason == null && u.Updated == Seen, "Available, as new as its newest part");
        Check(u.Plan.SequenceEqual(new[] { new RemotePlanUsage("claude", "5 hours", 12.3, Reset), new RemotePlanUsage("claude", "Weekly", 50, Reset.AddDays(3)) }), "Plan limits, the weekly one last");
        Check(u.Tokens.SequenceEqual(new[]
        {
            new RemoteTokenUsage("claude", "Today", 100), new("claude", "7 days", 120), new("claude", "30 days", 127), new("claude", "All time", 9127),
            new("codex", "Today", 0), new("codex", "7 days", 3000), new("codex", "30 days", 3450), new("codex", "All time", 3450)
        }), "Tokens by tool and period: " + string.Join("; ", u.Tokens));
        Check(u.Daily.Count == 14 && u.Daily[0] == new RemoteDayUsage(new DateOnly(2026, 3, 2), 50) && u.Daily[^1] == new RemoteDayUsage(new DateOnly(2026, 3, 15), 100) &&
              u.Daily[^2].Tokens == 20 && u.Daily.Sum(d => d.Tokens) == 3570, "14 days, oldest first: " + string.Join("; ", u.Daily));
        Check(u.Models.SequenceEqual(new[] { new RemoteModelUsage("gpt", 3400), new("opus", 107), new("sonnet", 20) }), "Models of the last 30 days: " + string.Join("; ", u.Models));

        var many = new ScanResult { At = Now };
        for (int i = 1; i <= 10; i++) many.Sessions.Add(Session("claude", "Claude Code", i, Now, "m" + i));
        var top = new UsageReport(many, Now, NoPlan);
        Check(top.Models.Length == 8 && top.Models[0].Model == "m10" && Math.Abs(top.Models[0].Share - 10 / 55.0) < 1e-9, "The top 8, with their share of all of them");
        Check(top.ForPhone().Updated == Now.ToUniversalTime(), "Without a plan: when the files were read");
    }

    static void Nothing()
    {
        foreach (var scan in new[] { new ScanResult(), new ScanResult { At = Now, Sessions = { Session("gemini", "Gemini CLI", 0, Now) } } })
        {
            var none = new UsageReport(scan, Now, NoPlan).ForPhone();
            Check(!none.Available && none.Reason == "No usage reported yet" && none.Updated == null && none.Plan.Count + none.Tokens.Count + none.Daily.Count + none.Models.Count == 0, "Nothing measured yet");
        }
        var limits = new UsageReport(new ScanResult(), Now, SomePlan).ForPhone();
        Check(limits.Available && limits.Tokens.Count == 0 && limits.Daily.Count == 14 && limits.Updated == Seen, "Only plan limits");
    }

    static async Task Endpoint()
    {
        var host = new RemoteTests.FakeHost();
        await Serve(host, async (ask, token) =>
        {
            Check((await ask(HttpMethod.Get, null)).Status == 401 && (await ask(HttpMethod.Get, "no-such-token")).Status == 401, "Only for a paired phone");
            Check((await ask(HttpMethod.Post, token)).Status == 404, "Read only");
            Check(host.Calls.Count == 0, "Nothing reached SkreetOs");

            var a = await ask(HttpMethod.Get, token);
            Check(a is { Status: 200, NoStore: true } && a.Body == """{"available":false,"reason":"Usage is not available on this computer","updated":null,"plan":[],"tokens":[],"daily":[],"models":[]}""",
                "A host that measures none: " + a.Body);

            var culture = CultureInfo.CurrentCulture;
            CultureInfo.DefaultThreadCurrentCulture = new CultureInfo("ar-SA");   // its own calendar and digits: the JSON doesn't change with them
            try
            {
                host.Measured = new UsageReport(new ScanResult { At = Now, Sessions = { Session("codex", "Codex", 5, Now, "gpt") } }, Now, SomePlan).ForPhone();
                a = await ask(HttpMethod.Get, token);
            }
            finally { CultureInfo.DefaultThreadCurrentCulture = null; CultureInfo.CurrentCulture = culture; }
            using var d = JsonDocument.Parse(a.Body);
            var r = d.RootElement;
            Check(string.Join(",", r.EnumerateObject().Select(p => p.Name)) == "available,reason,updated,plan,tokens,daily,models", "Its fields: " + a.Body);
            Check(r.GetProperty("available").GetBoolean() && r.GetProperty("reason").ValueKind == JsonValueKind.Null && r.GetProperty("updated").GetDateTime() == Now.ToUniversalTime() &&
                  r.GetProperty("updated").GetString().EndsWith("Z"), "Available, with a UTC time");
            Check(r.GetProperty("plan")[0].GetRawText() == """{"tool":"claude","name":"5 hours","usedPercent":12.3,"resetsAt":"2026-03-15T18:00:00Z"}""", "Plan: " + a.Body);
            Check(r.GetProperty("tokens")[0].GetRawText() == """{"tool":"codex","period":"Today","tokens":5}""", "Tokens: " + a.Body);
            Check(r.GetProperty("daily").GetArrayLength() == 14 && r.GetProperty("daily")[13].GetRawText() == """{"date":"2026-03-15","tokens":5}""", "Daily: " + a.Body);
            Check(r.GetProperty("models")[0].GetRawText() == """{"model":"gpt","tokens":5}""", "Models: " + a.Body);
        });
    }

    // dotnet run --project tests -- --usage --live: this PC's own history files, through the endpoint. Asks nobody for plan limits,
    // so Claude's are only there if a history file has them.
    public static async Task Live()
    {
        var cfg = new AppConfig();
        foreach (var s in Scanner.Sources) cfg.For(s.Id).Enabled = true;
        var host = new RemoteTests.FakeHost { Measured = new UsageReport(Scanner.Scan(cfg), DateTime.Now).ForPhone() };
        await Serve(host, async (ask, token) =>
        {
            using var d = JsonDocument.Parse((await ask(HttpMethod.Get, token)).Body);
            Console.WriteLine(JsonSerializer.Serialize(d.RootElement, new JsonSerializerOptions { WriteIndented = true }));
        });
    }

    static async Task Serve(IRemoteHost host, Func<Func<HttpMethod, string, Task<(int Status, string Body, bool NoStore)>>, string, Task> use)
    {
        var auth = new RemoteAuth();
        var server = new RemoteServer(host, auth);
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            var at = "http://127.0.0.1:" + server.Port;
            using var http = new HttpClient(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };
            await use(async (method, token) =>
            {
                using var r = new HttpRequestMessage(method, at + "/api/usage");
                if (method == HttpMethod.Post) { r.Content = new StringContent("{}", new MediaTypeHeaderValue("application/json")); r.Headers.Add("Origin", at); }
                if (token != null) r.Headers.Add("Cookie", "skreetos=" + token);
                using var a = await http.SendAsync(r);
                return ((int)a.StatusCode, await a.Content.ReadAsStringAsync(), a.Headers.CacheControl?.NoStore == true);
            }, auth.Pair(auth.NewCode(), "phone"));
        }
        finally { await server.StopAsync(); }
    }
}
