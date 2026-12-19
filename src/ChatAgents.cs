using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    public partial class ChatPane
    {
        sealed record AgentOption(string Id, string Label, string Description);
        List<AgentDefinition> definitions = new();
        internal static string ClaudeAgentId(AgentDefinition d)
        {
            if (d.Where == "Claude Code (yours)") return d.Name;
            if (d.Where.StartsWith("Plugin: ", StringComparison.Ordinal))
                return d.Where.Substring(8).Split('@')[0] + ":" + d.Name;
            return null;
        }

        internal static string AgentId(AgentDefinition definition)
        {
            var id = definition.Where == "Codex"
                ? System.IO.Path.GetExtension(definition.FilePath).Equals(".toml", StringComparison.OrdinalIgnoreCase)
                    && definition.Name != "Subagent" ? definition.Name : null
                : ClaudeAgentId(definition);
            return ChatRunner.IsAgentId(id) ? id : null;
        }

        internal void StartWithAgent(string tool, string id, string starter)
        {
            SelectFramework(tool);
            Chat.AgentName = id;
            if (!string.IsNullOrEmpty(starter))
            {
                Input.Text = starter;
                Input.CaretIndex = starter.Length;
            }
            UpdateHeader();
        }
        public string AgentLabel => Chat.Tool == "codex" && Chat.AgentName == "Subagent"
            ? "Request subagent" : Chat.AgentName;

        public void UpdateAgents(List<AgentDefinition> current)
        {
            if (ReferenceEquals(definitions, current)) return;
            definitions = current ?? new List<AgentDefinition>();
        }

        // The agents offered in the + menu for this pane's framework.
        List<AgentOption> AgentOptions()
        {
            var options = new List<AgentOption> { new("", "Default", "Use the framework's usual behavior.") };
            if (Tool == "codex")
                options.Add(new("Subagent", "Request subagent",
                    "Ask Codex to delegate each prompt and summarize the result. Actual runs appear under Agents."));
            foreach (var d in definitions.OrderBy(x => x.Name))
            {
                if ((d.Where == "Codex") != (Tool == "codex")) continue;
                var id = AgentId(d);
                if (id == null || options.Any(x => x.Id == id)) continue;
                options.Add(new(id, id, id + "\n" + d.Description));
            }
            var selected = Chat.Tool == Tool ? Chat.AgentName ?? "" : "";
            if (!options.Any(x => x.Id == selected))
                options.Add(new(selected, selected, "Previously selected agent. Check that it is still installed."));
            return options;
        }
    }
}
