using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    public class ToolDetail
    {
        public string Label { get; set; }
        public string Value { get; set; }
    }

    // Setup details read from each tool's local files (version, default model, sign-in type, plugins, MCP servers).
    // Never reads or shows account names, emails or keys. Cached for a minute since these files rarely change.
    public static class ToolInfo
    {
        static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static readonly Dictionary<string, (DateTime At, List<ToolDetail> Items)> cache = new Dictionary<string, (DateTime, List<ToolDetail>)>();

        public static List<ToolDetail> For(string tool)
        {
            lock (cache)
            {
                if (cache.TryGetValue(tool, out var c) && (DateTime.UtcNow - c.At).TotalSeconds < 60) return c.Items;
                List<ToolDetail> items;
                try { items = tool == "claude" ? Claude() : tool == "codex" ? Codex() : new List<ToolDetail>(); }
                catch { items = new List<ToolDetail>(); }
                cache[tool] = (DateTime.UtcNow, items);
                return items;
            }
        }

        static void Add(List<ToolDetail> list, string label, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) list.Add(new ToolDetail { Label = label, Value = value });
        }

        static JsonDocument ReadJson(string path)
        {
            try { return File.Exists(path) ? JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) : null; }
            catch { return null; }
        }

        static List<ToolDetail> Claude()
        {
            var list = new List<ToolDetail>();
            var exe = ChatRunner.ClaudeExe();
            if (exe != null)
            {
                var v = FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "";
                if (v.EndsWith(".0") && v.Count(ch => ch == '.') == 3) v = v.Substring(0, v.Length - 2);
                Add(list, "CLI version", v);
            }

            using (var s = ReadJson(Path.Combine(Home, ".claude", "settings.json")))
            {
                var r = s?.RootElement;
                if (r?.ValueKind == JsonValueKind.Object)
                {
                    Add(list, "Default model", Util.Str(r.Value, "model") ?? "CLI default");
                    if (r.Value.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Object)
                        Add(list, "Permission mode", Util.Str(perms, "defaultMode"));
                    if (r.Value.TryGetProperty("enabledPlugins", out var pl) && pl.ValueKind == JsonValueKind.Object)
                    {
                        var on = pl.EnumerateObject().Count(p => p.Value.ValueKind == JsonValueKind.True);
                        if (on > 0) Add(list, "Plugins", on + " enabled");
                    }
                    Add(list, "Updates", Util.Str(r.Value, "autoUpdatesChannel"));
                }
            }

            using (var cj = ReadJson(Path.Combine(Home, ".claude.json")))
            {
                var r = cj?.RootElement;
                if (r?.ValueKind == JsonValueKind.Object)
                {
                    Add(list, "Sign-in", r.Value.TryGetProperty("oauthAccount", out var oa) && oa.ValueKind == JsonValueKind.Object
                        ? "Claude subscription" : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") != null ? "API key" : null);
                    if (r.Value.TryGetProperty("mcpServers", out var mcp) && mcp.ValueKind == JsonValueKind.Object)
                    {
                        var names = mcp.EnumerateObject().Select(p => p.Name).ToList();
                        if (names.Count > 0) Add(list, "MCP servers", names.Count + " · " + string.Join(", ", names.Take(4)) + (names.Count > 4 ? "…" : ""));
                    }
                }
            }
            return list;
        }

        static List<ToolDetail> Codex()
        {
            var list = new List<ToolDetail>();
            var script = ChatRunner.CodexScript();
            if (script != null)
                using (var pkg = ReadJson(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(script)), "package.json")))
                    if (pkg?.RootElement.ValueKind == JsonValueKind.Object) Add(list, "CLI version", Util.Str(pkg.RootElement, "version"));

            var toml = Path.Combine(Home, ".codex", "config.toml");
            if (File.Exists(toml))
            {
                var top = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var plugins = 0; var mcp = new List<string>();
                bool inTop = true;
                foreach (var raw in File.ReadLines(toml))
                {
                    var t = raw.Trim();
                    if (t.StartsWith("["))
                    {
                        inTop = false;
                        if (t.StartsWith("[plugins.")) plugins++;
                        var m = Regex.Match(t, @"^\[mcp_servers\.([^.\]]+)\]$");
                        if (m.Success) mcp.Add(m.Groups[1].Value.Trim('"', '\''));
                        continue;
                    }
                    if (!inTop) continue;
                    var kv = Regex.Match(t, "^([A-Za-z_]+)\\s*=\\s*[\"']?([^\"'#]+)[\"']?");
                    if (kv.Success) top[kv.Groups[1].Value] = kv.Groups[2].Value.Trim();
                }
                Add(list, "Default model", top.TryGetValue("model", out var model) ? model : "CLI default");
                if (top.TryGetValue("model_reasoning_effort", out var effort)) Add(list, "Reasoning", effort + (top.TryGetValue("model_reasoning_summary", out var sum) ? " · " + sum + " summaries" : ""));
                Add(list, "Sandbox", top.TryGetValue("sandbox_mode", out var sb) ? sb : null);
                Add(list, "Approvals", top.TryGetValue("approval_policy", out var ap) ? ap : null);
                if (plugins > 0) Add(list, "Plugins", plugins + " configured");
                if (mcp.Count > 0) Add(list, "MCP servers", mcp.Count + " · " + string.Join(", ", mcp.Take(4)) + (mcp.Count > 4 ? "…" : ""));
            }

            using (var auth = ReadJson(Path.Combine(Home, ".codex", "auth.json")))
            {
                var mode = auth?.RootElement.ValueKind == JsonValueKind.Object ? Util.Str(auth.RootElement, "auth_mode") : null;
                Add(list, "Sign-in", mode == null ? null : mode.Equals("chatgpt", StringComparison.OrdinalIgnoreCase) ? "ChatGPT account" : mode.Contains("key", StringComparison.OrdinalIgnoreCase) ? "API key" : mode);
            }
            return list;
        }
    }
}
