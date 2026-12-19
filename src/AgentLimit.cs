using System;

namespace SkreetOs
{
    // How many agent (chat) panes can be open at once: Settings → App settings → Maximum agents (AppConfig.MaxAgents).
    // 0 means Auto: about one agent per GB of RAM and two per logical core, between 4 and the old fixed cap of 12.
    // An explicit number is 1 to Highest; pages of 6 panes (MainWindow.Panes.cs) handle any count.
    public static class AgentLimit
    {
        public const int Auto = 0;
        public const int Lowest = 1;
        public const int Highest = 24;
        public const int AutoFloor = 4;
        public const int AutoCap = 12;

        // A saved value that isn't Auto or 1..Highest (hand-edited, or from another build) is read as Auto.
        public static int Normalize(int setting) => setting >= Lowest && setting <= Highest ? setting : Auto;

        public static int AutoFor(int logicalCores, long memoryBytes)
        {
            long byCores = Math.Max(1, logicalCores) * 2L;
            long byMemory = memoryBytes > 0 ? memoryBytes / (1L << 30) : AutoCap;   // unknown memory: don't limit by it
            return (int)Math.Clamp(Math.Min(byCores, byMemory), AutoFloor, AutoCap);
        }

        static int? autoHere;
        public static int AutoHere => autoHere ??= AutoFor(Environment.ProcessorCount, MemoryBytes());

        static long MemoryBytes()
        {
            try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { return 0; }
        }

        public static int Resolve(int setting) => Resolve(setting, AutoHere);
        public static int Resolve(int setting, int autoValue) => Normalize(setting) == Auto ? autoValue : setting;

        // Amber in the status bar: at least 80% used, or one slot (or none) left. Never for zero open.
        public static bool IsNear(int open, int max) => open > 0 && (open >= max - 1 || open * 5 >= max * 4);

        public static string BlockedMessage(int open, int max) =>
            $"Agent limit reached ({open} of {max} open). Close a pane, or raise Maximum agents in Settings.";
    }
}
