using System.Diagnostics;
using System.Text.Json;
using SkreetOs;

// Sign-in status (src/ProviderStatus.cs) and the helper models' order and switches (HelperSettings, HelperModels.Plan).
// Uses made-up output and cmd.exe as the CLI: your own CLIs, sign-ins and settings aren't touched.
static class ProviderStatusTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Provider status: " + message);
    }

    static ProcessStartInfo Cmd(string line)
    {
        var psi = HelperModels.Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        psi.Arguments = "/d /c " + line;
        return psi;
    }

    // With OpenCodeTests' stand-in as the CLI.
    public static async Task OpenCode()
    {
        var state = await ProviderStatus.Check("opencode");
        Check(state.State == SignIn.SignedIn && !state.ToString().Contains("secret"), "OpenCode signed in, and nothing it printed is kept");
    }

    public static async Task Run()
    {
        // Claude: only the loggedIn boolean counts, whatever the exit code.
        Check(ProviderStatus.Read("claude", 0, """{"loggedIn":true,"email":"a@b.c"}""", "") == SignIn.SignedIn, "Claude signed in");
        Check(ProviderStatus.Read("claude", 1, """{"loggedIn":false,"authMethod":"none"}""", "") == SignIn.SignedOut, "Claude signed out");
        foreach (var odd in new[] { "", null, "error: unknown command 'auth'", "[]", "{}", """{"loggedIn":"true"}""", """{"loggedIn":null}""" })
            Check(ProviderStatus.Read("claude", 0, odd, "") == SignIn.Unknown, "Claude odd output is unknown: " + odd);

        // Codex: one line, on either stream.
        Check(ProviderStatus.Read("codex", 0, "Logged in using ChatGPT\n", "") == SignIn.SignedIn, "Codex signed in");
        Check(ProviderStatus.Read("codex", 0, "", "WARNING: x\r\nLogged in using an API key - sk-***\r\n") == SignIn.SignedIn, "Codex on stderr, after a warning");
        Check(ProviderStatus.Read("codex", 1, "", "Not logged in\n") == SignIn.SignedOut, "Codex signed out");
        Check(ProviderStatus.Read("codex", 1, "Logged in using ChatGPT", "") == SignIn.Unknown, "Codex failed after saying it's signed in");
        Check(ProviderStatus.Read("codex", 0, "", "") == SignIn.Unknown && ProviderStatus.Read("codex", 101, "", "panicked") == SignIn.Unknown, "Codex without an answer");

        // OpenCode: the providers connected in it.
        Check(ProviderStatus.Read("opencode", 0, "[]", "") == SignIn.SignedOut, "OpenCode with nothing connected");
        Check(ProviderStatus.Read("opencode", 0, """[{"id":"openrouter","connections":[{"type":"env"}]}]""", "") == SignIn.SignedIn, "OpenCode with OpenRouter connected");
        foreach (var odd in new[] { "", null, "{}", "[1]", """[{"id":"x","connections":[]}]""", "error" })
            Check(ProviderStatus.Read("opencode", 0, odd, "") == SignIn.Unknown, "OpenCode odd output is unknown: " + odd);
        Check(ProviderStatus.Read("opencode", 1, "[]", "") == SignIn.Unknown, "OpenCode's command failed");

        // Gemini has no status command.
        Check(ProviderStatus.Command("gemini") == null && ProviderStatus.Read("gemini", 0, "Logged in", "") == SignIn.Unknown, "Gemini is unknown");
        Check((await ProviderStatus.Check("no-such-cli")).State == SignIn.NotInstalled, "Nothing to run");
        Check(new ProviderState(SignIn.Unknown, null).Label == "Unknown" && new ProviderState(SignIn.SignedOut, null).Label == "Not signed in", "Labels");

        // Real processes: nothing the CLI prints is kept, and one that hangs is given up on.
        var keyed = await ProviderStatus.Ask("codex", Cmd("echo Logged in using an API key - sk-secret123"), TimeSpan.FromSeconds(30));
        Check(keyed.State == SignIn.SignedIn && !keyed.ToString().Contains("secret"), "Output isn't kept when signed in");
        var odd2 = await ProviderStatus.Ask("codex", Cmd("echo token sk-secret123"), TimeSpan.FromSeconds(30));
        Check(odd2.State == SignIn.Unknown && odd2.Detail != null && !odd2.ToString().Contains("secret"), "Output isn't kept when unclear");
        var clock = Stopwatch.StartNew();
        var hung = await ProviderStatus.Ask("codex", Cmd("ping -n 60 127.0.0.1"), TimeSpan.FromSeconds(1));
        Check(hung.State == SignIn.Unknown && clock.Elapsed < TimeSpan.FromSeconds(20), "A CLI that hangs is unknown");

        HelperOrder();
    }

    static void HelperOrder()
    {
        static string Text(IEnumerable<string> ids) => string.Join(",", ids);
        static HelperSettings Load(string json)
        {
            var h = JsonSerializer.Deserialize<HelperSettings>(json);
            h.Normalize();
            return h;
        }

        // Older files had one preferred provider, or "auto".
        Check(Text(Load("{}").Order) == "claude,codex,gemini" && Load("{}").Off.Count == 0, "Defaults");
        Check(Text(Load("""{"Provider":"auto"}""").Order) == "claude,codex,gemini", "Old automatic choice");
        Check(Text(Load("""{"Provider":"gemini","LiveStatus":false}""").Order) == "gemini,claude,codex", "The old choice goes first");
        Check(!Load("""{"Provider":"gemini","LiveStatus":false}""").LiveStatus, "Live status is kept");
        var messy = Load("""{"Order":["codex","nope",null,"codex"],"Off":["gemini","nope",null]}""");
        Check(Text(messy.Order) == "codex,claude,gemini" && Text(messy.Off) == "gemini", "Bad ids go, missing ones are added");

        var h = Load("{}");
        h.Move("gemini", -1);
        Check(Text(h.Order) == "claude,gemini,codex", "Move up");
        h.Move("claude", 1);
        Check(Text(h.Order) == "gemini,claude,codex", "Move down");
        h.Move("gemini", -1); h.Move("codex", 1); h.Move("nope", 1);
        Check(Text(h.Order) == "gemini,claude,codex", "Moves past the ends do nothing");
        h.Turn("claude", false); h.Turn("claude", false);
        Check(!h.IsOn("claude") && h.IsOn("codex") && h.Off.Count == 1, "Turn off");
        var back = Load(JsonSerializer.Serialize(h));
        Check(Text(back.Order) == "gemini,claude,codex" && Text(back.Off) == "claude", "Round-trips");

        Check(Text(HelperModels.Order(null, h)) == "gemini,codex" && Text(HelperModels.Order("auto", h)) == "gemini,codex", "Off is skipped");
        Check(Text(HelperModels.Order("codex", h)) == "codex,gemini", "A pick goes first");
        Check(Text(HelperModels.Order("claude", h)) == "claude,gemini,codex", "A pick is used even when it's off for helpers");
        Check(Text(HelperModels.Order(null, null)) == "claude,codex,gemini", "No settings");
        h.Turn("claude", true);
        Check(h.IsOn("claude") && Text(HelperModels.Order(null, h)) == "gemini,claude,codex", "Back on, in its place");

        // Cooldowns work as before, within your order.
        Check(Text(HelperModels.Plan(h.Order, _ => true, p => p == "gemini")) == "claude,codex", "One cooling down is skipped");
        Check(Text(HelperModels.Plan(h.Order, _ => true, _ => true)) == "gemini,claude,codex", "All cooling down: all are tried");
        Check(Text(HelperModels.Plan(h.Order, p => p != "claude", p => p == "gemini")) == "codex", "Not installed is skipped");
        Check(Text(HelperModels.Plan(h.Order, p => p == "gemini", p => p == "gemini")) == "gemini", "The only installed one is tried while cooling down");
        foreach (var id in HelperModels.Ids) h.Turn(id, false);
        Check(HelperModels.Plan(HelperModels.Order(null, h), _ => true, _ => true).Count == 0, "All off: nothing runs");
    }
}
