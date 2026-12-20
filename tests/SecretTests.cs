using SkreetOs;

// The warning before a message that looks like it contains a key is sent (src\SecretWarning.cs), and what agents are told
// about secrets. Every key here is made up, and put together at run time so no scanner mistakes this file for a leak.
internal static class SecretTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Secrets: " + message);
    }

    const string Random40 = "q7Rk2LmX9vTz4BnWc8JdY3sHf6GpA1eUo5iKxQ0Z";

    public static void Run()
    {
        Found();
        Ordinary();
        Masking();
        Facts();
        Instructions();
        Dialog();
        var big = string.Concat(Enumerable.Repeat("var token = Next(); // commit 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b src/Some/Long/Path/ToAFile2.cs\n", 10000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Check(SecretFilter.Find(big) == null, "A big paste of code is fine");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), "A big paste is checked quickly: " + clock.ElapsedMilliseconds + " ms");
        foreach (var run in new[] { new string('1', 380) + "X", string.Concat(Enumerable.Repeat("1.", 190)) + "X!" }) SecretFilter.Find("password=" + run);
        Check(clock.Elapsed < TimeSpan.FromSeconds(6), "A long run of digits doesn't stall it: " + clock.ElapsedMilliseconds + " ms");
        SecretFilter.Find(new string('a', 500_000) + new string('-', 100_000) + string.Concat(Enumerable.Repeat("a_", 100_000)));
        Check(clock.Elapsed < TimeSpan.FromSeconds(10), "Odd text doesn't stall it: " + clock.ElapsedMilliseconds + " ms");
    }

    static void Found()
    {
        var r = Random40;
        var wrong = new List<string>();   // all of them at once, so one run shows the whole picture
        foreach (var (text, secret) in new[]
        {
            ("Use sk-" + "proj-" + r + " for the API", r),
            ("sk-" + "ant-api03-" + r, r),
            ("token ghp_" + r[..36], r[..36]),
            ("github_" + "pat_" + r, r),
            ("xox" + "b-318264907512-" + r, r),
            ("aws AKIA" + "Q7RK2LMX9VTZ4BNW", "Q7RK2LMX9VTZ4BNW"),
            ("AIza" + r[..35], r[..35]),
            ("sk_" + "live_" + r, r),
            ("glpat-" + r[..20], r[..20]),
            ("npm_" + r[..36], r[..36]),
            ("curl -H 'Authorization: Bearer " + r + "'", r),
            ("https://hooks.slack.com/" + "services/T01AB2CD3/B04EF5GH6/" + r[..24], r[..24]),
            ("-----BEGIN RSA " + "PRIVATE KEY-----\n" + r + r + "\n-----END RSA PRIVATE KEY-----", r),
            ("postgres://app:hunter2x@db.internal:5432/app", "hunter2x"),
            ("my password is hunter2", "hunter2"),
            ("The wifi passphrase is S3cure&Long!", "S3cure&Long"),
            ("password: hunter2", "hunter2"),
            ("password=84729163", "84729163"), ("my passcode is 847291", "847291"),
            ("log in with password hunter22", "hunter22"),
            ("DB_PASSWORD=tr0ub4dor", "tr0ub4dor"),
            ("export OPENAI_API_KEY=\"" + r + "\"", r),
            ("{ \"password\": \"hunter2\" }", "hunter2"),
            ("var clientSecret = \"9fQ2x7Lp\";", "9fQ2x7Lp"),
            ("Server=db;User Id=sa;Pwd=Tr0ub4dor;", "Tr0ub4dor"),
            ("https://api.test/v1?token=a8f3k2m9q", "a8f3k2m9q"),
            ("the API key is 7f3a9c2e51b84d06a7f3a9c2e51b84d0", "7f3a9c2e51b84d06a7f3a9c2e51b84d0"),
            ("here's the key: 7f3a9c2e51b84d06a7f3a9c2e51b84d0", "7f3a9c2e51b84d06a7f3a9c2e51b84d0"),
            ("Try this one " + r, r),
        })
        {
            var hit = SecretFilter.Find(text);
            if (hit == null) { wrong.Add("missed: " + text); continue; }
            Check(hit.Index >= 0 && hit.Index + hit.Length <= text.Length && hit.Length > 0, "position in: " + text);
            Check(!hit.Message.Contains(secret) && !hit.Message.Contains(secret[..Math.Min(6, secret.Length)]), "shown unmasked: " + hit.Message);
        }
        Check(wrong.Count == 0, string.Join("\n  ", wrong));
    }

    static void Ordinary()
    {
        var wrong = new List<string>();
        foreach (var text in new[]
        {
            null, "", "   ", "Fix the tab order on the settings page",
            // prose about secrets
            "The password is required and must be at least 12 characters.", "Add a password reset page, then a token refresh.",
            "Never commit passwords; store tokens in the vault.", "The token is expired, so log in again.", "The secret is consistency.",
            "The API key is missing from the config", "password: string, optional", "Token: the thing the phone keeps", "token limit is 200000 tokens",
            "The token is base64-encoded", "Passwords use PBKDF2-SHA256, the token is RS256-signed", "the token is 256-bit", "token: 30-day expiry", "token v2.1.0 changed",
            "See token src/RemoteAuth.cs:120 and password Login2.razor", "the secret SKR-012 is about", "Bearer authentication is used everywhere", "password (see #1234)",
            "Put it in OPENAI_API_KEY", "set GITHUB_TOKEN=$GITHUB_PAT", "the password is admin", "email the token to sam2@example.com",
            // code
            "var token = Guid.NewGuid().ToString(\"N\");", "string password = null;", "const token = await getToken(user1);", "token = request.Headers[\"X-Auth2\"]",
            "api_key = os.environ[\"OPENAI_API_KEY\"]", "password=$env:DB_PASS1", "PASSWORD=%DB_PASS1%", "token: ${{ secrets.NPM_TOKEN2 }}", "token = token2;",
            "maxTokens: 4096, token: 100000", "public string Password { get; set; }", "if (token == expected1) return;", "var x = token => user1;", "<input type=\"password\" name=\"password2\">",
            "passwordHash = Hash(password1)", "token: color.gray.500", "token: #ff00aa", "secret = \"client-secret\"", "cancellationToken: cts.Token1",
            "new Regex(@\"-----BEGIN [A-Z ]*PRIVATE KEY-----\")", "look for -----BEGIN PRIVATE KEY----- headers",
            ".sk-loading-spinner-container { color: red }", "disk-usage-report-generator-v2",
            // placeholders
            "OPENAI_API_KEY=sk-your-api-key-goes-here-1234", "ghp_xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx", "password=<your-password1>", "AKIA" + "IOSFODNN7EXAMPLE", "password: ********1",
            "postgres://postgres:postgres@localhost:5432/app", "https://user:${PASS}@host/", "mysql://root:PASSWORD@localhost",
            "http://localhost:3000/@scope/pkg", "ssh://git@github.com:22/a/b.git",
            // long, but not keys
            "Merge 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b into main", "sha256 e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            "The token hash is e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "id 5e1d2c3b-aaaa-4bbb-8ccc-1234567890ab",
            "\"integrity\": \"sha512-" + Random40 + Random40 + "==\"", "data:image/png;base64," + Random40 + Random40, "ssh-ed25519 " + "AAAAC3NzaC1lZDI1NTE5AAAAI" + Random40 + " me@pc",
            "https://docs.google.com/document/d/" + Random40 + "/edit", "C:/Users/Sam/source/repos/MyProject2/src/Components/Settings/AppearanceEditor3Tests",
            "ShouldReturnNullWhenTheUserHasNoSession2AndTheTokenIsMissing", "Task SKR-012 (tracked in SkreetOs's task queue).", "feature/2026-12-19-appearance-editor-liquid-glass-v2",
        })
            if (SecretFilter.Find(text) is SecretHit hit) wrong.Add("false alarm: " + text + " → " + hit.Message);
        Check(wrong.Count == 0, string.Join("\n  ", wrong));
    }

    static void Masking()
    {
        Check(SecretFilter.Find("password: hunter2").Masked == "••••••••", "Nothing of a short secret is shown");
        Check(SecretFilter.Find("password: hunter2").Masked == SecretFilter.Find("password: hunter2-longer").Masked, "The length isn't given away");
        var hit = SecretFilter.Find("x ghp_" + Random40[..36]);
        Check(hit.Masked == "ghp_••••••••" && hit.Index == 2 && hit.Length == 40, "A long key shows four characters: " + hit.Masked);
        Check(!hit.ToString().Contains(Random40[..8]), "Even printing the record is safe");
    }

    // Facts stay stricter than messages, and learn the new formats.
    static void Facts()
    {
        Check(SecretFilter.Check("password: string") != null && SecretFilter.Check("Merge 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b") != null, "Facts are still refused as before");
        Check(SecretFilter.Check("DB_PASSWORD=tr0ub4dor") != null && SecretFilter.Check("npm_" + Random40[..36]) != null, "What a message warns about is never a fact");
        Check(SecretFilter.Check("Use pnpm, not npm") == null, "Ordinary facts pass");
    }

    static void Instructions()
    {
        var alone = AgentRules.With(null);
        Check(alone.Contains("never ask for passwords") && alone.Contains("into a file"), "Agents are told without any facts");
        var both = AgentRules.With(ContextSelection.HeaderText + "\n\n### About me\n- Use pnpm\n");
        Check(both.EndsWith("- Use pnpm") && both.IndexOf(ContextSelection.HeaderText) == both.LastIndexOf(ContextSelection.HeaderText), "One heading, rule first, facts kept");
        Check(ContextStore.StripInjected(ContextStore.Prepend(alone, "hi")) == "hi", "Histories show only your prompt");
        foreach (var tool in new[] { "claude", "codex", "gemini" })
        {
            if (ChatRunner.Availability(tool) != null) continue;
            foreach (var unattended in new[] { false, true })
            {
                var turn = ChatRunner.PrepareTurn(new ChatSession { Tool = tool }, "hello", new TurnOptions { Unattended = unattended });
                Check((turn.Prompt + string.Join("\n", turn.StartInfo.ArgumentList)).Contains("never ask for passwords"), tool + " is told, unattended " + unattended);
            }
        }
        Check(Orchestrator.Rules.Contains("Never ask the person to paste a password"), "The orchestrator is told");
    }

    static void Dialog()
    {
        Exception failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = System.Windows.Application.Current;
                if (app != null && !app.Dispatcher.CheckAccess()) { app.Dispatcher.Invoke(Look); return; }
                Look();
            }
            catch (Exception ex) { failed = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failed != null) throw failed;

        static void Look()
        {
            var hit = SecretFilter.Find("password: hunter2");
            var window = SecretWarning.Build(hit, _ => System.Windows.Media.Brushes.Gray);
            var panel = (System.Windows.Controls.StackPanel)window.Content;
            var buttons = panel.Children.OfType<System.Windows.Controls.WrapPanel>().Single().Children.OfType<System.Windows.Controls.Button>().ToList();
            Check(buttons.Select(b => (string)b.Content).SequenceEqual(new[] { "Send anyway", "Edit" }), "Both choices");
            Check(buttons[1].IsDefault && buttons[1].IsCancel && !buttons[0].IsDefault, "Enter and Esc mean Edit");
            Check(!panel.Children.OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text.Contains("hunter2")), "The dialog shows it masked");
            window.Close();
        }
    }
}
