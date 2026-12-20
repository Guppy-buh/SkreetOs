using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    public static class AgentProfiles
    {
        static readonly Regex Slug = new(@"\A[a-z][a-z0-9-]{0,63}\z");
        public static string CodexHome(string home) =>
            Environment.GetEnvironmentVariable("CODEX_HOME") is string path && Path.IsPathFullyQualified(path)
                ? path : Path.Combine(home, ".codex");

        public static string Folder(string home, string tool) =>
            Path.Combine(tool == "codex" ? CodexHome(home) : Path.Combine(home, ".claude"), "agents");

        // Your own agent files in this profile's accounts (Accounts.cs).
        public static string Folder(string tool) => Path.Combine(tool == "codex" ? Accounts.Codex : Accounts.Claude, "agents");

        public static string Key(string tool, string name) => tool + "|" + name;

        public static bool IsNameValid(string name) => Slug.IsMatch(name) && name is not ("con" or "prn" or "aux" or "nul");

        public static string Serialize(string tool, string name, string description, string instructions, string model)
        {
            if (tool == "codex")
            {
                var modelLine = $"model = {ChatRunner.TomlString(model.Length > 0 ? model : ChatRunner.DefaultCodexModel)}\n" +
                    $"model_reasoning_effort = {ChatRunner.TomlString(ChatRunner.DefaultCodexEffort)}\n";
                return $"name = {ChatRunner.TomlString(name)}\ndescription = {ChatRunner.TomlString(description)}\n" +
                    modelLine + $"developer_instructions = {ChatRunner.TomlString(instructions)}\n";
            }
            var claudeModel = model.Length > 0 ? $"model: {model}\n" : "";
            return $"---\nname: {name}\ndescription: {ChatRunner.TomlString(description)}\n" +
                claudeModel + $"---\n\n{instructions}\n";
        }

        // Catalog metadata only. Skip multiline values and ignore nested tables.
        internal static Dictionary<string, string> CodexMetadata(string text)
        {
            var result = new Dictionary<string, string>();
            string block = null;
            foreach (var line in text.Split('\n').Select(l => l.Trim()))
            {
                if (block != null)
                {
                    if (line.Contains(block)) block = null;
                    continue;
                }
                if (line.StartsWith('[')) break;
                var match = Regex.Match(line, """^([a-z_]+)\s*=\s*(.*)$""");
                if (!match.Success) continue;
                var key = match.Groups[1].Value;
                var value = match.Groups[2].Value;
                if (value.StartsWith("\"\"\"") || value.StartsWith("'''"))
                {
                    var delimiter = value[..3];
                    var end = value.IndexOf(delimiter, 3, StringComparison.Ordinal);
                    if (end < 0) block = delimiter;
                    else if (key is "name" or "description" or "model") result[key] = value[3..end];
                    continue;
                }
                if (key is not ("name" or "description" or "model")) continue;
                var quoted = Regex.Match(value, """^(?:"(?:[^"\\]|\\.)*"|'[^']*')""").Value;
                if (quoted.Length == 0) continue;
                try
                {
                    result[key] = quoted[0] == '\'' ? quoted[1..^1] :
                        JsonSerializer.Deserialize<string>(quoted);
                }
                catch (JsonException) { /* Leave unsupported TOML escapes out of the catalog. */ }
            }
            return result;
        }
    }

    public sealed class AgentAutomation
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; }
        public string Tool { get; set; }
        public string Agent { get; set; }
        public string Folder { get; set; }
        public string Prompt { get; set; }
        public int IntervalMinutes { get; set; }
        public bool Enabled { get; set; }
        public DateTimeOffset NextRun { get; set; }
        public List<AgentAutomationRun> History { get; set; } = new();

        public string Provider => Tool == "codex" ? "Codex (GPT)" : "Claude Code";
        public string Schedule => IntervalMinutes == 0 ? "Manual" : $"Every {IntervalMinutes:N0} min";
        public string NextRunText => Enabled && IntervalMinutes > 0 ? NextRun.ToLocalTime().ToString("g") : "";
        public string Status => History.FirstOrDefault()?.Status ?? "Ready";
    }

    public sealed class AgentAutomationRun
    {
        public DateTimeOffset Started { get; set; }
        public DateTimeOffset? Finished { get; set; }
        public string Status { get; set; }
        public string Output { get; set; }
        public string SessionId { get; set; }
        public string StartedText => Started.ToLocalTime().ToString("g");
        public string FinishedText => Finished?.ToLocalTime().ToString("g") ?? "";
    }
}
