using SkreetOs;

// TurnProbe (Alerts.cs): how the end of a Claude Code log reads. A subagent that handed its report back is finished,
// even though its log ends on that call's tool result and never has an end_turn.
static class TurnProbeTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    const string HandbackCall = "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"tool_use\",\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"SubagentHandback\",\"input\":{\"message\":\"done\"}}]}}";
    const string OtherCall = "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"tool_use\",\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"Bash\",\"input\":{}}]}}";
    const string Result = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_1\",\"content\":\"ok\"}]}}";
    const string Hook = "{\"type\":\"attachment\",\"attachment\":{\"type\":\"hook_success\"}}";
    const string Prompt = "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"do the thing\"}}";
    const string EndTurn = "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"hi\"}]}}";

    public static void Run(string temp)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, "turnprobe")).FullName;
        int n = 0;
        TurnState Probe(params string[] lines)
        {
            var path = Path.Combine(dir, $"log{n++}.jsonl");
            File.WriteAllText(path, string.Join("\n", lines) + "\n");
            return TurnProbe.Read(new SessionInfo { Source = "claude", FilePath = path });
        }
        Check(Probe(Prompt, HandbackCall, Hook, Result, Hook) == TurnState.Finished, "Handed-back subagent is finished");
        Check(Probe(Prompt, HandbackCall) == TurnState.Waiting, "Handback not answered yet: waiting on the tool");
        Check(Probe(Prompt, OtherCall, Hook, Result) == TurnState.Working, "Other tool result: the model answers next");
        Check(Probe(Prompt) == TurnState.Working, "Prompt: working");
        Check(Probe(Prompt, EndTurn) == TurnState.Finished, "end_turn: finished");
        Check(Probe(Result) == TurnState.Working, "Tool result alone: working");
    }
}
