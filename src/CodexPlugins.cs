using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // One service (Gmail, Google Drive, …) with its status on each side: Claude (claude.ai connectors, as seen by
    // Claude Code) and ChatGPT (Codex apps). The same row drives both, so a plugin you have in one shows next to the other.
    internal record Plugin(string Name, string Description)
    {
        // The plugins SkreetOs always lists. Add more here only when the user asks for them.
        internal static readonly Plugin[] Catalog =
        {
            new("Sitetracker - Read Only", "Search project records and review related site details.") { CodexId = "asdk_app_6ac6ea5966e08191909842b925b7db32" },
            new("Smartsheet US", "Find sheets, review project timelines and update rows.") { CodexId = "asdk_app_6a1ed9b99f888191aac2020e4cb301ff" },
            new("Google Drive", "Find files and work with Docs, Sheets and Slides.") { CodexId = "connector_5f3c8c41a1e54ad7a76272c89e2554fa" },
            new("Gmail", "Find messages, summarize threads and draft replies.") { CodexId = "connector_2128aebfecb84f64a069897515042a44" },
            new("Dropbox", "Search folders, open documents and save files.") { CodexId = "asdk_app_69b31dc2110c8191b8b47dc98fe5a052" }
        };

        // The latest discovery: the catalog plus any other connection added on either side. Removed ones drop out.
        internal static Plugin[] Current { get; set; } = Catalog;

        const string NotAdded = "Not added", Connected = "Connected", Checking = "Checking…";
        const string ClaudeSettings = "https://claude.ai/settings/connectors";

        public string CodexId { get; init; }
        public string ClaudeStatus { get; init; } = Checking;
        public string ChatGptStatus { get; init; } = Checking;
        public string ClaudeUrl => ClaudeSettings;
        public string ChatGptUrl { get; init; } = "https://chatgpt.com/plugins";
        public string ClaudeAction => ClaudeStatus == Connected ? "Manage" : "Connect";
        public string ChatGptAction => ChatGptStatus == Connected || ChatGptStatus == "Disabled in Codex" ? "Manage" : "Connect";
        public bool ClaudeReady => ClaudeStatus == Connected;
        public bool ChatGptReady => ChatGptStatus == Connected;
        public string Prefix => "@" + Name + " ";

        public string StatusFor(string tool) => tool == "claude" ? ClaudeStatus : ChatGptStatus;

        internal static Plugin[] Shown(Plugin[] plugins) =>
            plugins.Where(p => p.ClaudeReady || p.ChatGptReady || Catalog.Any(c => c.CodexId == p.CodexId))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();

        internal static Plugin FromPrompt(string prompt) =>
            Current.Concat(Catalog).FirstOrDefault(p => prompt.StartsWith(p.Prefix, StringComparison.OrdinalIgnoreCase));

        // "@Gmail find…" → an instruction naming the right connector for that tool.
        public static bool Prepare(string tool, ref string prompt)
        {
            var plugin = FromPrompt(prompt);
            if (plugin == null) return false;
            var rest = prompt.Substring(plugin.Prefix.Length);
            if (tool == "claude")
            {
                var tools = "mcp__claude_ai_" + string.Concat(plugin.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_')) + "__";
                prompt = $"Use the claude.ai {plugin.Name} connector (its {tools}* tools) for this request. " +
                    "If the connector is unavailable, tell me how to connect it.\n\n" + rest;
                return true;
            }
            if (plugin.CodexId == null) return false;
            prompt = $"Use the [${plugin.Name}](app://{plugin.CodexId}) connector for this request. " +
                "If the connector is unavailable, tell me how to connect it.\n\n" + rest;
            return true;
        }

        // Asks both sides at once; one failing leaves the other's statuses intact.
        internal static async Task<(Plugin[] plugins, string problem)> Discover(string folder)
        {
            var claudeTask = DiscoverClaude();
            var codexTask = DiscoverCodex(folder);
            Dictionary<string, string> claude = null; List<JsonElement> codex = null;
            var problems = new List<string>();
            try { claude = await claudeTask; }
            catch (Exception ex) { problems.Add("Claude: " + (ex is OperationCanceledException ? "took too long to respond." : ex.Message)); }
            try { codex = await codexTask; }
            catch (Exception ex) { problems.Add("ChatGPT: " + (ex is OperationCanceledException ? "Codex took too long to respond." : ex.Message)); }
            var plugins = Merge(claude, codex);
            Current = plugins;
            return (plugins, problems.Count == 0 ? null : string.Join("  ", problems));
        }

        static Plugin[] Merge(Dictionary<string, string> claude, List<JsonElement> codex)
        {
            var rows = Catalog.ToList();
            bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

            // Other connections: connected ChatGPT apps, and every claude.ai connector added to the account.
            if (codex != null)
                foreach (var app in codex.Where(a => Util.Bool(a, "isAccessible") && Util.Bool(a, "isEnabled")))
                {
                    var id = Util.Str(app, "id"); var name = Util.Str(app, "name");
                    if (string.IsNullOrWhiteSpace(name) || rows.Any(r => r.CodexId == id || Same(r.Name, name))) continue;
                    rows.Add(new Plugin(name.Trim(), Util.Str(app, "description") ?? "") { CodexId = id });
                }
            if (claude != null)
                foreach (var name in claude.Keys.Where(n => !rows.Any(r => Same(r.Name, n))))
                {
                    var app = codex?.FirstOrDefault(a => Same(Util.Str(a, "name"), name)) ?? default;
                    rows.Add(new Plugin(name, "") { CodexId = app.ValueKind == JsonValueKind.Undefined ? null : Util.Str(app, "id") });
                }

            return rows.Select(r =>
            {
                var claudeStatus = claude == null ? "Unverified" :
                    claude.FirstOrDefault(c => Same(c.Key, r.Name)).Value ?? NotAdded;
                string chatGpt = "Unverified"; var url = r.ChatGptUrl;
                if (codex != null)
                {
                    var app = r.CodexId == null ? default : codex.FirstOrDefault(a => Util.Str(a, "id") == r.CodexId);
                    if (app.ValueKind == JsonValueKind.Undefined) chatGpt = NotAdded;
                    else
                    {
                        chatGpt = !Util.Bool(app, "isEnabled") ? "Disabled in Codex" : Util.Bool(app, "isAccessible") ? Connected : "Available";
                        var link = Util.Str(app, "installUrl");
                        if (Uri.TryCreate(link, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == "chatgpt.com") url = link;
                        if (string.IsNullOrEmpty(r.Description)) r = r with { Description = Util.Str(app, "description") ?? "" };
                    }
                }
                return r with { ClaudeStatus = claudeStatus, ChatGptStatus = chatGpt, ChatGptUrl = url };
            }).ToArray();
        }

        // `claude mcp list` prints "claude.ai Gmail: https://… - √ Connected" for each connector on the account.
        // Claude Code holds the claude.ai sign-in; SkreetOs only reads the list.
        static async Task<Dictionary<string, string>> DiscoverClaude()
        {
            var exe = ChatRunner.ClaudeExe() ?? throw new InvalidOperationException("Claude Code's CLI was not found.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var info = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                ArgumentList = { "mcp", "list" }
            };
            info.Environment["NO_COLOR"] = "1";
            CliLauncher.Prepare(info);   // npm's claude.cmd
            using var process = Process.Start(info);
            process.StandardInput.Close();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in output.Split('\n'))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith("claude.ai ", StringComparison.OrdinalIgnoreCase)) continue;
                    var colon = line.IndexOf(": ", StringComparison.Ordinal);
                    if (colon < 0) continue;
                    var name = line.Substring("claude.ai ".Length, colon - "claude.ai ".Length).Trim();
                    // A second account of the same connector gets a suffix ("Gmail bd676c9d"): it's still Gmail.
                    name = System.Text.RegularExpressions.Regex.Replace(name, @"\s[0-9a-f]{8}$", "");
                    var state = line.Substring(line.LastIndexOf(" - ", StringComparison.Ordinal) + 3);
                    var status = state.Contains("Needs auth", StringComparison.OrdinalIgnoreCase) ? "Needs sign-in" :
                        state.Contains("Connected", StringComparison.OrdinalIgnoreCase) ? Connected : "Not responding";
                    // Any connected account makes the connector connected.
                    if (!found.TryGetValue(name, out var had) || had != Connected) found[name] = status;
                }
                return found;
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }

        // Query the same CLI as Chat. Codex retains all account credentials and handles OAuth.
        static async Task<List<JsonElement>> DiscoverCodex(string folder)
        {
            if (ChatRunner.Availability("codex") is string issue) throw new InvalidOperationException(issue);
            // Codex's app server can take a while to start and list its apps.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var token = timeout.Token;
            var info = new ProcessStartInfo
            {
                WorkingDirectory = Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "app-server" }
            };
            CliLauncher.Use(info, "codex", ChatRunner.CodexScript, "The Codex CLI was not found.");
            if (!OperatingSystem.IsWindows()) CliLauncher.Prepare(info);
            using var process = Process.Start(info);
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            int serial = 0;
            async Task<JsonElement> Request(string method, object args)
            {
                var id = ++serial;
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = args }));
                while (await process.StandardOutput.ReadLineAsync(token) is string line)
                {
                    using var json = JsonDocument.Parse(line);
                    var root = json.RootElement;
                    if (Util.Num(root, "id") != id) continue;
                    if (Util.Has(root, "error", out var error))
                        throw new InvalidOperationException(Util.Str(error, "message") ?? "Codex app discovery failed.");
                    return root.GetProperty("result").Clone();
                }
                throw new IOException("Codex closed before returning its plugins.");
            }
            try
            {
                await Request("initialize", new { clientInfo = new { name = "skreetos", version = "1.0" },
                    capabilities = new { experimentalApi = true } });
                await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"initialized\"}");
                var account = await Request("account/read", new { refreshToken = false });
                if (!Util.Has(account, "account", out var user) || Util.Str(user, "type") != "chatgpt")
                    throw new InvalidOperationException("Sign in to Codex with ChatGPT.");
                var apps = new List<JsonElement>();
                string cursor = null;
                do
                {
                    var page = await Request("app/list", new { cursor, limit = 100, forceRefetch = cursor == null });
                    apps.AddRange(page.GetProperty("data").EnumerateArray());
                    cursor = Util.Str(page, "nextCursor");
                } while (!string.IsNullOrEmpty(cursor));
                return apps;
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }
    }
}
