using System.Text.Json;
using SkreetOs;

// Settings → Maximum agents (src/AgentLimit.cs): Auto, explicit values, validation, the amber threshold and persistence.
static class AgentLimitTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Agent limit: " + message);
    }

    public static void Run()
    {
        const long GB = 1L << 30;
        // Auto: two per logical core and one per GB of RAM, kept between 4 and the old cap of 12.
        Check(AgentLimit.AutoFor(16, 64 * GB) == 12, "big machine is capped at 12");
        Check(AgentLimit.AutoFor(8, 16 * GB) == 12, "8 cores / 16 GB gets 12");
        Check(AgentLimit.AutoFor(4, 8 * GB) == 8, "4 cores / 8 GB gets 8");
        Check(AgentLimit.AutoFor(2, 32 * GB) == 4, "2 cores gets 4");
        Check(AgentLimit.AutoFor(1, 2 * GB) == 4, "never below 4");
        Check(AgentLimit.AutoFor(8, 0) == 12, "unknown memory doesn't limit");
        Check(AgentLimit.AutoHere is >= AgentLimit.AutoFloor and <= AgentLimit.AutoCap, "this PC's Auto is in range");

        // Validation: Auto (0) or 1..Highest; anything else reads as Auto.
        Check(AgentLimit.Normalize(0) == AgentLimit.Auto, "0 is Auto");
        Check(AgentLimit.Normalize(1) == 1 && AgentLimit.Normalize(AgentLimit.Highest) == AgentLimit.Highest, "range ends kept");
        Check(AgentLimit.Normalize(-3) == AgentLimit.Auto && AgentLimit.Normalize(AgentLimit.Highest + 1) == AgentLimit.Auto, "out of range is Auto");
        Check(AgentLimit.Resolve(0, 9) == 9 && AgentLimit.Resolve(5, 9) == 5 && AgentLimit.Resolve(99, 9) == 9, "Resolve");

        // Amber: at least 80% used, or at most one slot left; never when nothing is open.
        Check(!AgentLimit.IsNear(0, 12) && !AgentLimit.IsNear(9, 12), "9/12 is not near");
        Check(AgentLimit.IsNear(10, 12) && AgentLimit.IsNear(11, 12) && AgentLimit.IsNear(12, 12), "10/12 and up are near");
        Check(!AgentLimit.IsNear(2, 4) && AgentLimit.IsNear(3, 4), "one slot left of 4");
        Check(AgentLimit.IsNear(1, 1) && AgentLimit.IsNear(14, 8), "at or over the limit");
        Check(AgentLimit.BlockedMessage(12, 12).Contains("12 of 12") && AgentLimit.BlockedMessage(12, 12).Contains("Maximum agents"), "blocked message");

        // Persistence: MaxAgents round-trips through config JSON; older files without it, and bad values, mean Auto.
        var saved = JsonSerializer.Serialize(new AppConfig { MaxAgents = 6 });
        Check(JsonSerializer.Deserialize<AppConfig>(saved).MaxAgents == 6, "round-trips");
        Check(JsonSerializer.Deserialize<AppConfig>("{}").MaxAgents == AgentLimit.Auto, "older config is Auto");
        Check(AgentLimit.Normalize(JsonSerializer.Deserialize<AppConfig>("{\"MaxAgents\":500}").MaxAgents) == AgentLimit.Auto, "bad saved value is Auto");
    }
}
