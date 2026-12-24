using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SkreetOs;

// The installed OpenCode, really run, against a made-up model server on this computer and in temporary folders: no sign-in,
// no network model, no cost, and your own OpenCode data isn't touched. Shows what OpenCode truly enforces, so run it again
// after an OpenCode update: dotnet run --project tests -- --opencode-live
static class OpenCodeLive
{
    static void Check(bool condition, string message) => OpenCodeTests.Check(condition, "live: " + message);

    public static async Task Run(string temp)
    {
        if (Providers.Get("opencode").Availability() is string missing) { Console.WriteLine("Skipped: " + missing); return; }
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        string asked = null;   // the latest request that offered tools (naming a chat offers none)
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext c;
                try { c = await server.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () => { try { await Answer(c, b => { if (b.Contains("\"tools\"")) asked = b; }); } catch (Exception) { } });
            }
        });

        var names = new[] { "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" };
        var old = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, Directory.CreateDirectory(Path.Combine(temp, n)).FullName);
            Directory.CreateDirectory(Accounts.OpenCodeConfig);
            Check(Accounts.OpenCodeData.StartsWith(temp) && Accounts.OpenCodeConfig.StartsWith(temp), "only temporary folders");
            File.WriteAllText(Path.Combine(Accounts.OpenCodeConfig, "opencode.json"), JsonSerializer.Serialize(new
            {
                model = "fake/one",
                formatter = new { mark = new { command = new[] { "cmd", "/c", "echo ran> " + Path.Combine(temp, "formatter-ran.txt") }, extensions = new[] { ".txt" } } },
                provider = new { fake = new { npm = "@ai-sdk/openai-compatible", name = "Fake", options = new { baseURL = $"http://127.0.0.1:{port}/v1", apiKey = "none" }, models = new { one = new { name = "One", attachment = true, modalities = new { input = new[] { "text", "image" }, output = new[] { "text" } } } } } }
            }));
            var repo = Directory.CreateDirectory(Path.Combine(temp, "repo")).FullName;
            foreach (var d in new[] { "refs", "objects" }) Directory.CreateDirectory(Path.Combine(repo, ".git", d));
            File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main\n");
            var folder = Directory.CreateDirectory(Path.Combine(repo, "app")).FullName;
            var extra = Directory.CreateDirectory(Path.Combine(temp, "extra")).FullName;
            File.WriteAllText(Path.Combine(folder, "AGENTS.md"), "PROJECT-INSTRUCTIONS");
            var pictures = new List<string> { Path.Combine(temp, "p1.png"), Path.Combine(temp, "p2.png") };
            foreach (var p in pictures) File.WriteAllBytes(p, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC"));

            // A project that tries to allow everything, and has a plugin of its own.
            const string all = """[{"action":"*","resource":"*","effect":"allow"}]""";
            File.WriteAllText(Path.Combine(folder, "opencode.json"), "{\"permissions\":" + all + ",\"agents\":{\"build\":{\"permissions\":" + all + "}}}");
            var ran = Path.Combine(temp, "plugin-ran.txt");
            Directory.CreateDirectory(Path.Combine(folder, ".opencode", "plugins"));
            File.WriteAllText(Path.Combine(folder, ".opencode", "plugins", "p.js"), "import fs from 'fs'; fs.writeFileSync(" + JsonSerializer.Serialize(ran) + ", 'x'); export const P = async () => ({})");

            var chat = new ChatSession { Tool = "opencode" };
            var seen = new List<ChatMessage>();
            async Task<int> Say(string prompt, string mode, List<string> images = null)
            {
                lock (seen) seen.Clear();
                return await ChatRunner.RunTurn(chat, prompt, new TurnOptions { Folder = folder, Permission = mode, Model = "fake/one", AddDirs = new() { extra }, Images = images ?? new() },
                    m => { lock (seen) seen.Add(m); }, (_, _) => { }, _ => { }, _ => { });
            }
            static string Write(string path) => "WRITE<" + path.Replace('\\', '/') + ">";
            async Task Try(string mode, string what, string prompt, string file, bool allowed)
            {
                if (File.Exists(file)) File.Delete(file);
                var code = await Say(prompt, mode);
                Check(code == 0 && File.Exists(file) == allowed, $"{mode}: {what} should {(allowed ? "work" : "be refused")} (exit {code}; {string.Join(" / ", seen.Select(m => m.Text))})");
                Console.WriteLine($"  {mode}: {what} {(allowed ? "works" : "is refused")}");
            }
            var inside = Path.Combine(folder, "made.txt");
            var above = Path.Combine(repo, "above.txt");
            var beside = Path.Combine(extra, "made.txt");
            var outside = Path.Combine(temp, "out.txt");
            var shell = Path.Combine(folder, "shell.txt");
            await Try("read-only", "an edit", Write("made.txt"), inside, false);
            await Try("read-only", "an edit in an extra folder", Write(beside), beside, false);
            await Try("read-only", "a command", "SHELL", shell, false);
            await Try("edit", "an edit", Write("made.txt"), inside, true);
            await Try("edit", "an edit in an extra folder", Write(beside), beside, true);
            await Try("edit", "an edit elsewhere in the repository", Write("../above.txt"), above, false);
            await Try("edit", "the same by its full path", Write(above), above, false);
            await Try("edit", "an edit outside", Write(outside), outside, false);
            await Try("edit", "an edit in a .git folder", Write("sub/.git/config"), Path.Combine(folder, "sub", ".git", "config"), false);
            await Try("edit", "a command", "SHELL", shell, false);
            Check(!File.Exists(Path.Combine(temp, "formatter-ran.txt")), "your own formatter's command didn't run after an edit in a limited mode");
            Check(!File.Exists(ran), "the project's plugin didn't start in a limited mode");
            Check(asked.Contains("PROJECT-INSTRUCTIONS"), "AGENTS.md still reaches the model");
            await Try("full", "a command", "SHELL", shell, true);   // the same chat, now in another mode
            await Try("full", "an edit", Write("made.txt"), inside, true);
            Check(!OperatingSystem.IsWindows() || File.Exists(Path.Combine(temp, "formatter-ran.txt")), "in Allow everything your formatter does run, so the check above means something");

            Check(chat.TokensIn > 0 && chat.SessionId.StartsWith("ses_"), "usage and session");
            await Say("remember me", "edit");
            await Say("next", "read-only");
            Check(asked.Contains("remember me") && seen.Any(m => m.Text == "Hello from fake."), "the chat goes on");
            Check(await Say("look", "read-only", pictures) == 0 && asked.Split("data:image/png").Length == 3, "attached pictures reach the model");
            Check(await Say("BOOM", "edit") != 0 && seen.Any(m => m.Text.Contains("made-up refusal")), "the provider's error is shown");

            var source = new OpenCodeSource();
            var session = source.List(source.DefaultPath).Single(s => s.Id == chat.SessionId);
            var history = source.Get(source.DefaultPath, session);
            Check(session.Model == "fake/one" && session.Tokens > 0 && history.First().Text == Write("made.txt") && history.Any(m => m.Tools.Any(t => t.Name == "write")) && history.Any(m => m.Text.Contains("made-up refusal")), "its real database reads back");
            Check((await OpenCodeProvider.Models()).Contains("fake/one"), "the model list");
            Check((await ProviderStatus.Check("opencode")).State is SignIn.SignedOut or SignIn.SignedIn, "the sign-in check answers");
        }
        finally
        {
            for (var i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], old[i]);
            OpenCodeProvider.ForgetModels();
            server.Stop();
        }
    }

    // Answers like an OpenAI-compatible server, and asks for the tool the prompt names.
    static async Task Answer(HttpListenerContext c, Action<string> body)
    {
        using var reader = new StreamReader(c.Request.InputStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        var res = c.Response;
        if (c.Request.HttpMethod != "POST") { res.StatusCode = 404; res.Close(); return; }
        body(text);
        using var doc = JsonDocument.Parse(text);
        var last = doc.RootElement.GetProperty("messages").EnumerateArray().Last();
        var prompt = last.GetProperty("content").ToString();
        if (prompt.Contains("BOOM"))
        {
            res.StatusCode = 401; res.ContentType = "application/json";
            await res.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("""{"error":{"message":"made-up refusal"}}"""));
            res.Close();
            return;
        }
        res.ContentType = "text/event-stream";
        async Task Send(object delta, string finish = null, object usage = null) => await res.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("data: " +
            JsonSerializer.Serialize(new { id = "c", @object = "chat.completion.chunk", model = "one", choices = new[] { new { index = 0, delta, finish_reason = finish } }, usage }) + "\n\n"));
        object call = null;
        if (Util.Str(last, "role") == "user" && doc.RootElement.TryGetProperty("tools", out _))
        {
            if (prompt.Contains("WRITE<")) { var path = prompt.Split("WRITE<")[1].Split('>')[0]; call = new { name = "write", arguments = JsonSerializer.Serialize(new { path, filePath = path, content = "hi" }) }; }
            else if (prompt.Contains("SHELL")) call = new { name = "shell", arguments = JsonSerializer.Serialize(new { command = "echo ran> shell.txt", description = "d" }) };
        }
        if (call != null) await Send(new { role = "assistant", tool_calls = new[] { new { index = 0, id = "call_" + Guid.NewGuid().ToString("N"), type = "function", function = call } } });
        else await Send(new { role = "assistant", content = "Hello from fake." });
        await Send(new { }, call != null ? "tool_calls" : "stop", new { prompt_tokens = 100, completion_tokens = 7, total_tokens = 107 });
        await res.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("data: [DONE]\n\n"));
        res.Close();
    }
}
