using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // One installed plugin: Name and Version from its manifest, Source is where it came from (a marketplace or claude.ai).
    internal record ModelPlugin(string Name, string Source, string Version, bool Enabled, string Description)
    {
        public string State => Enabled ? "On" : "Off";
        public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    }

    // A connected model and the plugins installed in it. Note explains an empty or unreadable list.
    internal record ModelPluginGroup(string Tool, string ToolName, IReadOnlyList<ModelPlugin> Plugins, string Note)
    {
        public string Header => ToolName + " · " + (Plugins.Count == 1 ? "1 plugin" : $"{Plugins.Count} plugins");
        public bool HasNote => !string.IsNullOrEmpty(Note);
    }

    // The Plugins tab's "Installed plugins": every model turned on in Connections, with the plugins installed in it.
    // Read-only. Turning on another model in Connections adds its card on the next refresh.
    internal static class ModelPlugins
    {
        static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Models that have plugins, in the order they're shown. ECC is a toolkit, not a model, so it isn't listed.
        static readonly (string Id, string Name, Func<Task<List<ModelPlugin>>> Read)[] Readers =
        {
            ("claude", "Claude Code", ReadClaude),
            ("codex", "Codex", () => Task.Run(ReadCodex)),
            ("gemini", "Gemini CLI", () => Task.Run(ReadGemini)),
            ("opencode", "OpenCode", () => Task.Run(ReadOpenCode)),
        };

        internal static async Task<ModelPluginGroup[]> Read(AppConfig cfg)
        {
            var connected = Readers.Where(r => cfg.For(r.Id).Enabled).ToArray();
            var tasks = connected.Select(async r =>
            {
                try
                {
                    var list = await r.Read();
                    return new ModelPluginGroup(r.Id, r.Name, list.OrderByDescending(p => p.Enabled).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                        list.Count == 0 ? "No plugins installed." : null);
                }
                catch (Exception ex)
                {
                    return new ModelPluginGroup(r.Id, r.Name, Array.Empty<ModelPlugin>(),
                        "Couldn't read its plugins: " + (ex is OperationCanceledException ? "it took too long to answer." : ex.Message));
                }
            });
            return await Task.WhenAll(tasks);
        }

        // ---------------- Claude Code: `claude plugin list --json` (includes plugins synced from claude.ai) ----------------
        static async Task<List<ModelPlugin>> ReadClaude()
        {
            var exe = ChatRunner.ClaudeExe() ?? throw new InvalidOperationException("Claude Code's CLI was not found.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var info = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Home, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                ArgumentList = { "plugin", "list", "--json" }
            };
            info.Environment["NO_COLOR"] = "1";
            CliLauncher.Prepare(info);   // npm's claude.cmd
            using var process = Process.Start(info);
            process.StandardInput.Close();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            string output;
            try { output = await process.StandardOutput.ReadToEndAsync(timeout.Token); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }

            var list = new List<ModelPlugin>();
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var p in doc.RootElement.EnumerateArray())
            {
                var (name, market) = SplitId(Util.Str(p, "id"));
                if (name == "") continue;
                var manifest = Manifest(Util.Str(p, "installPath"), ".claude-plugin");
                var description = manifest.description;
                if (Util.Has(p, "mcpServers", out var mcp) && mcp.ValueKind == JsonValueKind.Object)
                {
                    var servers = mcp.EnumerateObject().Select(s => s.Name).ToList();
                    if (servers.Count > 0) description = Join(description, "MCP: " + string.Join(", ", servers));
                }
                var version = Util.Str(p, "version") ?? manifest.version ?? "";
                if (version.Equals("unknown", StringComparison.OrdinalIgnoreCase)) version = "";
                list.Add(new ModelPlugin(manifest.name ?? name,
                    market == "synced" || Util.Str(p, "scope") == "synced" ? "From claude.ai" :
                    market == "builtin" ? "Built in" : "Marketplace: " + market,
                    version, Util.Bool(p, "enabled"), description));
            }
            return list;
        }

        // ---------------- Codex: [plugins."name@market"] in config.toml; details from its plugin cache ----------------
        static readonly Regex TomlPlugin = new(@"^\s*\[plugins\.""([^""]+)""\]\s*$");
        static readonly Regex TomlEnabled = new(@"^\s*enabled\s*=\s*(true|false)\b");

        static List<ModelPlugin> ReadCodex()
        {
            var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") is string ch && Directory.Exists(ch) ? ch : Path.Combine(Home, ".codex");
            var config = Path.Combine(codexHome, "config.toml");
            var list = new List<ModelPlugin>();
            if (!File.Exists(config)) return list;

            string current = null; bool enabled = true;
            void Flush()
            {
                if (current == null) return;
                var (name, market) = SplitId(current);
                // The cache holds plugins/cache/<market>/<name>/<version>/.codex-plugin/plugin.json; use the newest version.
                var dir = Path.Combine(codexHome, "plugins", "cache", market, name);
                var newest = Directory.Exists(dir) ? Directory.GetDirectories(dir).OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault() : null;
                var manifest = Manifest(newest, ".codex-plugin");
                list.Add(new ModelPlugin(manifest.name ?? name, "Marketplace: " + market,
                    manifest.version ?? (newest != null ? Path.GetFileName(newest) : ""), enabled, manifest.description));
            }
            foreach (var line in Util.ReadShared(config).Split('\n'))
            {
                var m = TomlPlugin.Match(line);
                if (m.Success) { Flush(); current = m.Groups[1].Value; enabled = true; continue; }
                if (line.TrimStart().StartsWith("[")) { Flush(); current = null; continue; }
                var e = TomlEnabled.Match(line);
                if (current != null && e.Success) enabled = e.Groups[1].Value == "true";
            }
            Flush();
            return list;
        }

        // ---------------- Gemini CLI: ~/.gemini/extensions/<name>/gemini-extension.json ----------------
        static List<ModelPlugin> ReadGemini()
        {
            var list = new List<ModelPlugin>();
            var root = Path.Combine(Home, ".gemini", "extensions");
            if (!Directory.Exists(root)) return list;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var file = Path.Combine(dir, "gemini-extension.json");
                if (!File.Exists(file)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(Util.ReadShared(file));
                    var r = doc.RootElement;
                    list.Add(new ModelPlugin(Util.Str(r, "name") ?? Path.GetFileName(dir), "Extension",
                        Util.Str(r, "version") ?? "", true, Util.Str(r, "description")));
                }
                catch (JsonException) { list.Add(new ModelPlugin(Path.GetFileName(dir), "Extension", "", true, "Its manifest couldn't be read.")); }
            }
            return list;
        }

        // ---------------- OpenCode: "plugin" in ~/.config/opencode/opencode.json, plus files in its plugin folder ----------------
        static List<ModelPlugin> ReadOpenCode()
        {
            var list = new List<ModelPlugin>();
            var root = Path.Combine(Home, ".config", "opencode");
            foreach (var name in new[] { "opencode.json", "opencode.jsonc" })
            {
                var file = Path.Combine(root, name);
                if (!File.Exists(file)) continue;
                try
                {
                    var text = Regex.Replace(Util.ReadShared(file), @"^\s*//.*$", "", RegexOptions.Multiline);
                    using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    if (Util.Has(doc.RootElement, "plugin", out var plugins) && plugins.ValueKind == JsonValueKind.Array)
                        foreach (var p in plugins.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String))
                            list.Add(new ModelPlugin(p.GetString(), "npm package", "", true, null));
                }
                catch (JsonException) { }
            }
            foreach (var folder in new[] { "plugin", "plugins" })
            {
                var dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir).Where(f => f.EndsWith(".js") || f.EndsWith(".ts")))
                    list.Add(new ModelPlugin(Path.GetFileNameWithoutExtension(f), "Local file", "", true, f));
            }
            return list;
        }

        // ---------------- helpers ----------------
        static (string name, string market) SplitId(string id)
        {
            id ??= "";
            var at = id.LastIndexOf('@');
            return at > 0 ? (id.Substring(0, at), id.Substring(at + 1)) : (id, "");
        }

        // name, version and description from <dir>/<folder>/plugin.json; a Codex manifest may keep them under "interface".
        static (string name, string version, string description) Manifest(string dir, string folder)
        {
            if (string.IsNullOrEmpty(dir)) return default;
            var file = Path.Combine(dir, folder, "plugin.json");
            if (!File.Exists(file)) return default;
            try
            {
                using var doc = JsonDocument.Parse(Util.ReadShared(file));
                var r = doc.RootElement;
                string name = Util.Str(r, "name"), description = Util.Str(r, "description");
                if (Util.Has(r, "interface", out var ui) && ui.ValueKind == JsonValueKind.Object)
                {
                    name = Util.Str(ui, "displayName") ?? name;
                    description ??= Util.Str(ui, "shortDescription") ?? Util.Str(ui, "longDescription");
                }
                return (name, Util.Str(r, "version"), description);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return default; }
        }

        static string Join(string a, string b) => string.IsNullOrWhiteSpace(a) ? b : a + " · " + b;
    }
}
