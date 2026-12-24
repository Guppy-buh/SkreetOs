using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
#if !SKREETOS_WEB
using Microsoft.Win32;
#endif

namespace SkreetOs
{
    public class SourceConfig
    {
        public bool Enabled { get; set; }
        public string Path { get; set; } = "";
    }

    public class PaneState
    {
        public string AgentName { get; set; }
        public string Tool { get; set; }
        public string SessionId { get; set; }
        public string ChatId { get; set; } // the chat's lasting id (Store.Chats.cs); stays when the CLI starts a new session
        public string Folder { get; set; }
        public string Permission { get; set; }
        public string Model { get; set; }   // null = the CLI's own default
        public string Effort { get; set; }  // null = the CLI's own default
        public List<string> ExtraDirs { get; set; }  // more folders the agent may use (--add-dir)
        public string Name { get; set; }    // your own name for the pane (Rename); null = named after its model
        public long? TaskId { get; set; }   // the task queue item this pane's agent works on (Store.Tasks.cs); null = none
        public long? AgentId { get; set; }  // that agent's row in the history database
        public double? Scale { get; set; }  // the pane's Ctrl+wheel size (ChatPane.Scale.cs); null = 100%
        public bool Muted { get; set; }     // the voice skips this pane (ChatPane.Voice.cs)

        // Reuse a matching Work pane without replacing saved sessions.
        internal static List<PaneState> Startup(IEnumerable<PaneState> saved, Profile profile, int limit)
        {
            var panes = saved.Take(limit).ToList();
            if (profile != Profile.Work) return panes;
            var provider = Providers.Get(Providers.DefaultChat(profile));
            int match = panes.FindIndex(p => p.Tool == provider.Id
                && (p.Model ?? provider.FixedDefaultModel) == provider.FixedDefaultModel
                && (p.Effort ?? provider.FixedDefaultEffort) == provider.FixedDefaultEffort
                && (p.Permission ?? provider.DefaultPermission) == provider.DefaultPermission);
            if (match > 0)
            {
                var first = panes[match];
                panes.RemoveAt(match);
                panes.Insert(0, first);
            }
            else if (match < 0 && panes.Count < limit)
                panes.Insert(0, new PaneState { Tool = provider.Id });
            return panes;
        }
    }

    // What "New task" last used for one framework, so the next launch starts from it.
    public class LaunchPrefs
    {
        public string Model { get; set; }
        public string Effort { get; set; }
        public string Permission { get; set; }
    }

    public class TaskSettings
    {
        public string Provider { get; set; } = "claude";    // the framework "New task" launches with
        public string Folder { get; set; }                  // the project folder it last used
        public List<string> Projects { get; set; } = new();   // folders made with the phone's Add project (ProjectFolders.cs)
        public string ProjectsFolder { get; set; }          // where those go; null = ~/projects
        public bool LaunchNow { get; set; } = true;
        public bool Worktree { get; set; }                  // "Work in its own git worktree" for a new task on the hub, as last picked. Here it follows the folder (NewTaskWorktree.cs)
        public bool RailPinned { get; set; }                // the task queue stays out instead of hiding (MainWindow.TitleBar.cs)
        public Dictionary<string, LaunchPrefs> Launch { get; set; } = new();
        public Dictionary<string, string> CleanerSkipped { get; set; } = new();   // task key → how it was when you clicked Keep (MainWindow.TaskCare.cs)
        public int Defaults { get; set; }                   // which version of the profile's New task defaults was applied (PRO-5026)

        // Each profile's New task defaults, applied once; after that, whatever you choose stays.
        // Personal: Claude Code, Opus 5.5, medium effort, Auto. Work: Codex, GPT-6.3 Astra, medium effort, Can edit in folder.
        // Raise a profile's version to apply its changed defaults once more; the other profile's choices aren't touched.
        internal static int DefaultsVersion(Profile p) => p == Profile.Work ? 1 : 2;   // Personal 2: Opus 5.5 (PRO-5032)
        internal void ApplyProfileDefaults(Profile p)
        {
            if (Defaults >= DefaultsVersion(p)) return;
            Launch ??= new();
            if (p == Profile.Work)
            {
                Provider = "codex";
                Launch["codex"] = new LaunchPrefs { Model = ChatRunner.DefaultCodexModel, Effort = ChatRunner.DefaultCodexEffort, Permission = "workspace-write" };
            }
            else
            {
                Provider = "claude";
                Launch["claude"] = new LaunchPrefs { Model = ChatRunner.DefaultClaudeModel, Effort = ChatRunner.DefaultClaudeEffort, Permission = "auto" };
            }
            Defaults = DefaultsVersion(p);
        }

        public LaunchPrefs For(string provider)
        {
            if (!Launch.TryGetValue(provider ?? "", out var p)) { p = new LaunchPrefs(); Launch[provider ?? ""] = p; }
            return p;
        }
    }

    // Task worktree cleanup (WorktreeArchive.cs, the Review page): every worktree is archived before it's removed.
    public class WorktreeSettings
    {
        public bool AutoClean { get; set; } = true;   // archive and remove the worktrees of resolved and cancelled tasks
        public int ArchiveRetentionDays { get; set; } = WorktreeArchive.DefaultRetentionDays;   // 0 = keep archives forever
    }

    // The orchestrator chat (MainWindow.Orchestrator.cs).
    public class OrchestratorSettings
    {
        public string Provider { get; set; } = "auto";   // auto, claude, codex or gemini
        public bool Watch { get; set; }                  // react to agents finishing, asking or failing (costs a few model turns an hour)
    }

    // The terminal drawer under the chat panes (MainWindow.Terminals.cs).
    public class TerminalSettings
    {
        public bool Open { get; set; }                       // the drawer is showing
        public double Height { get; set; } = 280;            // its height in pixels
        public string Shell { get; set; }                    // command line new terminals start; null = Shells.Default()
        public double FontSize { get; set; } = 13;
        public string FontFamily { get; set; }               // an installed fixed-width font; null = Cascadia Mono, else Consolas
        public double LineHeight { get; set; } = 1.0;        // times the font's own line height, 1.0–2.0
        public string Cursor { get; set; } = "Block";        // Block, Underline or Bar, until a program asks for its own shape
        public bool CursorBlink { get; set; } = true;        // false = never blinks
        public List<string> Folders { get; set; } = new();   // the open terminals' folders, reopened next launch

        [System.Text.Json.Serialization.JsonIgnore]
        public double LineHeightValue => double.IsFinite(LineHeight) ? Math.Clamp(LineHeight, 1.0, 2.0) : 1.0;
        [System.Text.Json.Serialization.JsonIgnore]
        public CursorShape CursorValue => Enum.TryParse<CursorShape>(Cursor ?? "", true, out var c) && Enum.IsDefined(c) ? c : CursorShape.Block;

        // The font, line height and cursor back to their defaults (Appearance → Reset to defaults).
        public void ResetLook()
        {
            var d = new TerminalSettings();
            FontFamily = d.FontFamily; LineHeight = d.LineHeight; Cursor = d.Cursor; CursorBlink = d.CursorBlink;
        }
    }

    public class AlertSettings
    {
        public bool Desktop { get; set; } = true;        // Windows notifications when the dashboard isn't in front
        public bool Sound { get; set; } = true;
        public bool ChatsElsewhere { get; set; } = true; // chats in terminals, IDEs and the desktop apps
        public bool NewChats { get; set; } = true;
        public bool Subagents { get; set; } = true;
        public bool Waiting { get; set; } = true;        // a chat stopped mid-turn (likely waiting for permission)
    }

    // Reading new chat pane messages aloud (VoiceReader.cs).
    public class VoiceSettings
    {
        public bool Enabled { get; set; } = true;
        public string Voice { get; set; }                // the Id of one of NeuralVoices.All; null = the first
        public int Rate { get; set; }                    // -10 (slow) to 10 (fast)
        public int Volume { get; set; } = 100;           // 0 to 100
        public bool SayPaneName { get; set; } = true;    // say the pane's name when a different pane starts talking
    }

    // The phone web app's server (Remote\RemoteServer.cs). Only SkreetOs for Linux and the hub run it (linux/app/Program.cs):
    // Windows has no phone access of its own, so there these settings are kept but unused.
    public class RemoteSettings
    {
        public bool Enabled { get; set; }
        public string Listen { get; set; } = "tailscale";   // RemoteNetwork.Modes: tailscale, local or all
        public int Port { get; set; } = RemoteNetwork.DefaultPort;
        public List<RemoteDevice> Devices { get; set; } = new();   // paired phones (token hashes only)
    }

    public class HelperSettings
    {
        public bool LiveStatus { get; set; } = true;     // a one-phrase status for each prompt, in the pane's header
        public List<string> Order { get; set; }          // provider ids, tried first to last (Settings → Context → Helper models)
        public List<string> Off { get; set; }            // the ones helpers never use
        public string Provider { get; set; }             // older files: the one to try first; Normalize moves it into Order

        // Known ids only, once each, with any missing ones added at the end.
        public void Normalize()
        {
            var first = Order ?? new List<string> { Provider };
            Order = first.Concat(HelperModels.Ids).Where(HelperModels.Ids.Contains).Distinct().ToList();
            Off = (Off ?? new List<string>()).Where(HelperModels.Ids.Contains).Distinct().ToList();
            Provider = null;
        }

        // The lists are replaced, never changed in place: a helper call may be reading them on another thread.
        public void Move(string id, int by)
        {
            var order = Order.ToList();
            int from = order.IndexOf(id), to = from + by;
            if (from < 0 || to < 0 || to >= order.Count) return;
            order.RemoveAt(from);
            order.Insert(to, id);
            Order = order;
        }

        public bool IsOn(string id) => !Off.Contains(id);
        public void Turn(string id, bool on) => Off = on ? Off.Where(x => x != id).ToList() : Off.Append(id).Distinct().ToList();
    }

#if !SKREETOS_WEB
    // Settings → Appearance (Themes.cs). Strings so config.json stays readable; Normalized() fixes anything invalid.
    public class AppearanceSettings
    {
        public const string DefaultCustomBase = "#121214", DefaultCustomHighlight = "#8B7CF6";
        public string Mode { get; set; } = "Dark";               // System, Light or Dark (AppearanceMode)
        public string Background { get; set; } = "neutral";      // a Themes.Backgrounds id
        public string Highlight { get; set; } = "purple";        // a Themes.Highlights id, or "custom" (CustomHighlight)
        public string CustomHighlight { get; set; } = DefaultCustomHighlight;   // the Custom highlight's colour
        public string AccentStyle { get; set; } = "Vibrant";     // status tone colours: Muted, Pastel, NoColor or Vibrant
        public double GlassOpacity { get; set; } = 0.55;         // Liquid Glass surface opacity, 0.2–1.0
        public bool ReduceTransparency { get; set; }             // Liquid Glass falls back to opaque Neutral
        public string CustomBase { get; set; } = DefaultCustomBase;  // the Custom background's base colour
        public double CornerScale { get; set; } = 1.0;           // 0.5–1.5, scales RadiusSm / Radius / RadiusCard
        public string Density { get; set; } = "Comfortable";     // Comfortable or Compact (table row height)

        [System.Text.Json.Serialization.JsonIgnore]
        public AppearanceMode ModeValue => Enum.TryParse<AppearanceMode>(Mode ?? "", true, out var m) ? m : AppearanceMode.Dark;
        [System.Text.Json.Serialization.JsonIgnore]
        public SkreetOs.AccentStyle AccentStyleValue =>
            Enum.TryParse<SkreetOs.AccentStyle>(AccentStyle ?? "", true, out var a) ? a : SkreetOs.AccentStyle.Vibrant;

        public AppearanceSettings Clone() => (AppearanceSettings)MemberwiseClone();

        // A copy with every field valid: known ids, clamped numbers, a parseable custom colour.
        public AppearanceSettings Normalized()
        {
            var n = Clone();
            n.Mode = ModeValue.ToString();
            n.AccentStyle = AccentStyleValue.ToString();
            n.Background = (Background ?? "").Trim().ToLowerInvariant();
            if (!System.Linq.Enumerable.Any(Themes.BackgroundList, b => b.Id == n.Background)) n.Background = "neutral";
            n.Highlight = (Highlight ?? "").Trim().ToLowerInvariant();
            if (n.Highlight != Themes.CustomHighlightId && !System.Linq.Enumerable.Any(Themes.HighlightList, h => h.Id == n.Highlight)) n.Highlight = "purple";
            n.CustomHighlight = Themes.TryParse(CustomHighlight, out var hl) ? $"#{hl.R:X2}{hl.G:X2}{hl.B:X2}" : DefaultCustomHighlight;
            n.GlassOpacity = double.IsFinite(GlassOpacity) ? Math.Clamp(GlassOpacity, 0.2, 1.0) : 0.55;
            n.CornerScale = double.IsFinite(CornerScale) ? Math.Clamp(CornerScale, 0.5, 1.5) : 1.0;
            n.CustomBase = Themes.TryParse(CustomBase, out var c) ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : DefaultCustomBase;
            n.Density = string.Equals(Density, "Compact", StringComparison.OrdinalIgnoreCase) ? "Compact" : "Comfortable";
            return n;
        }
    }

    // The pixel cat (Cat\, Settings → Appearance → Cat). Strings like AppearanceSettings; Normalized() fixes anything invalid.
    public class CatSettings
    {
        public static readonly string[] Patterns = { "solid", "tabby", "tuxedo", "calico", "socks", "points" };
        public static readonly string[] Activities = { "calm", "normal", "playful" };
        public bool Enabled { get; set; } = true;
        public string Activity { get; set; } = "normal";
        public string Pattern { get; set; } = "tabby";
        public string Base { get; set; } = "#F2A65A";
        public string Markings { get; set; } = "#C9702B";
        public string Eyes { get; set; } = "#7BD88F";
        public string Nose { get; set; } = "#F29CA3";   // nose and inner ears

        public CatSettings Clone() => (CatSettings)MemberwiseClone();

        public CatSettings Normalized()
        {
            static string Pick(string[] known, string value, string fallback)
            {
                value = (value ?? "").Trim().ToLowerInvariant();
                return Array.IndexOf(known, value) >= 0 ? value : fallback;
            }
            var n = Clone();
            var d = new CatSettings();
            n.Activity = Pick(Activities, Activity, d.Activity);
            n.Pattern = Pick(Patterns, Pattern, d.Pattern);
            n.Base = MainWindow.ParseHex(Base) ?? d.Base;
            n.Markings = MainWindow.ParseHex(Markings) ?? d.Markings;
            n.Eyes = MainWindow.ParseHex(Eyes) ?? d.Eyes;
            n.Nose = MainWindow.ParseHex(Nose) ?? d.Nose;
            return n;
        }
    }

#endif

    public class AppConfig
    {
        public string ProfileId { get; set; }   // whose settings these are, "personal" or "work" (Profiles.cs); null = from before profiles
        public string Theme { get; set; } = "SkreetOs";
        public AlertSettings Alerts { get; set; } = new AlertSettings();
        public VoiceSettings Voice { get; set; } = new VoiceSettings();
        public bool StartWithWindows { get; set; } = true;
        public bool DailyBackup { get; set; }   // keep one daily copy of skreetos.db (DbBackup.cs, MainWindow.Backup.cs)
        public bool CompactRows { get; set; }   // tables use compact rows (25px) instead of comfortable (31px)
        public string OverviewChartMetric { get; set; } = "sessions";   // Overview activity chart: sessions, messages or tokens
        public bool FirstRunDone { get; set; }
        public string EccScriptPath { get; set; } = "";
        public string ChatFolder { get; set; } = "";        public Dictionary<string, SourceConfig> Sources { get; set; } = new Dictionary<string, SourceConfig>();
        public List<PaneState> Panes { get; set; } = new List<PaneState>();   // chat panes open when the app last closed
        public List<string> RecentClaudeAgents { get; set; } = new();
        public List<string> RecentAgents { get; set; } = new();
        public Dictionary<string, string[]> AgentStarters { get; set; } = new();
        public List<AgentAutomation> AgentAutomations { get; set; } = new();
        public int MaxAgents { get; set; } = AgentLimit.Auto;   // most chat panes open at once; 0 = Auto (AgentLimit.cs)
        public string PaneLayout { get; set; } = "auto";   // Chat tab layout: auto, single, row, grid, columns, main (MainWindow.Panes.cs)
        // Chats you've opened: "source|id" -> the session's Updated ticks at the time. A newer update makes it unread
        // ("ready for review") again. Entries older than 30 days are dropped on save.
        public Dictionary<string, long> Viewed { get; set; } = new Dictionary<string, long>();
        // Context engine (Settings → Context, ContextStore.cs): suggest facts from your own prompts (you approve each one),
        // and add your saved facts to every chat a pane starts.
        public bool ContextSuggest { get; set; } = true;
        public bool ContextInject { get; set; } = true;
        // Helper models (HelperModels.cs): small no-tool calls for chores such as a live status phrase per prompt.
        public HelperSettings Helpers { get; set; } = new HelperSettings();
        // Task queue (MainWindow.Tasks.cs, NewTaskSheet.xaml): the rail, and what "New task" launches with.
        public TaskSettings Tasks { get; set; } = new TaskSettings();
        // Task worktrees: auto-clean and how long their archives are kept (WorktreeArchive.cs).
        public WorktreeSettings Worktrees { get; set; } = new WorktreeSettings();
        // Other computers whose group under the task rail is folded away, by their id (MainWindow.Others.cs).
        public List<string> OthersFolded { get; set; } = new();
        // Built-in terminals (Terminal/, MainWindow.Terminals.cs).
        public TerminalSettings Terminal { get; set; } = new TerminalSettings();
        // The orchestrator chat (Orchestrator.cs, MainWindow.Orchestrator.cs).
        public OrchestratorSettings Orchestrator { get; set; } = new OrchestratorSettings();
        // Using SkreetOs from a phone over Tailscale (Remote\RemoteServer.cs). Linux and the hub only.
        public RemoteSettings Remote { get; set; } = new RemoteSettings();
        // The hub this PC is paired with: a copy of what the database says, for reading (Store.Pairing.cs). Null = none.
        public SyncBinding Sync { get; set; }
#if !SKREETOS_WEB
        // Appearance (Themes.cs): mode, background, highlight, glass, corners, density. Null in older files: Load fills it.
        public AppearanceSettings Appearance { get; set; }
        public CatSettings Cat { get; set; } = new CatSettings();   // the pixel cat (Cat\CatLayer.cs)
#endif

        public static string Dir => Platform.DataDir;
        public static string FilePath { get => filePath ?? System.IO.Path.Combine(Platform.ConfigDir, "config.json"); internal set => filePath = value; }   // tests use their own
        static string filePath;
        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions { WriteIndented = true };

        public SourceConfig For(string id)
        {
            if (!Sources.TryGetValue(id, out var c)) { c = new SourceConfig(); Sources[id] = c; }
            return c;
        }

        internal static void ImportPreviousSettings()
        {
            if (Profiles.Required() != Profile.Personal || File.Exists(FilePath)) return;   // settings from before profiles are Personal
            var previous = Path.Combine(Platform.Home, ".agent-dashboard", "config.json");
            if (!File.Exists(previous)) return;
            Directory.CreateDirectory(Dir);
            File.Copy(previous, FilePath);
        }

        public static AppConfig Load()
        {
            _ = Profiles.Current;
            string text = null;
            try { if (File.Exists(FilePath)) text = File.ReadAllText(FilePath); } catch { }
            if (text == null) return WithDefaults(new AppConfig());
            AppConfig read = null;
            try { read = JsonSerializer.Deserialize<AppConfig>(text) ?? new AppConfig(); }
            catch { }
            if (read != null) { Profiles.CheckConfig(read.ProfileId, FilePath); return WithDefaults(read); }
            // Unreadable: keep a copy (config.json.bak), then try again without Appearance, so one bad appearance value
            // (hand-edited, or from a newer build) costs only the appearance and not every other setting.
            try { File.Copy(FilePath, FilePath + ".bak", true); } catch { }
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(text) is System.Text.Json.Nodes.JsonObject o && o.Remove("Appearance"))
                {
                    read = o.Deserialize<AppConfig>() ?? new AppConfig();
                    Profiles.CheckConfig(read.ProfileId, FilePath);
                    return WithDefaults(read);
                }
            }
            catch (Exception ex) when (ex is not ProfileException) { /* corrupt file: start fresh */ }
            return WithDefaults(new AppConfig());
        }

        // Older config files have no Appearance yet: start from the defaults, keeping the old compact-rows choice.
        static AppConfig WithDefaults(AppConfig c)
        {
            c.ProfileId = Profiles.Id(Profiles.Current);
#if !SKREETOS_WEB
            c.Appearance ??= new AppearanceSettings { Density = c.CompactRows ? "Compact" : "Comfortable" };
#endif
            c.MaxAgents = AgentLimit.Normalize(c.MaxAgents);
            c.Voice ??= new VoiceSettings();
#if !SKREETOS_WEB
            c.Cat = (c.Cat ?? new CatSettings()).Normalized();
#endif
            c.Helpers ??= new HelperSettings();
            c.Helpers.Normalize();
            c.Tasks ??= new TaskSettings();
            c.Tasks.ApplyProfileDefaults(Profiles.Current);
            c.Worktrees ??= new WorktreeSettings();
            c.Remote ??= new RemoteSettings();
            c.Remote.Listen = RemoteNetwork.Mode(c.Remote.Listen);
            c.Remote.Port = RemoteNetwork.Port(c.Remote.Port);
            c.Remote.Devices ??= new();
            if (c.Worktrees.ArchiveRetentionDays < 0) c.Worktrees.ArchiveRetentionDays = WorktreeArchive.DefaultRetentionDays;
            return c;
        }

        public void Save()
        {
            ProfileId ??= Profiles.Id(Profiles.Required());
            if (Profiles.Parse(ProfileId) != Profiles.Required()) throw new ProfileException("These settings belong to the other profile, so they weren't saved.");
            if (Viewed != null)
            {
                var cutoff = DateTime.UtcNow.AddDays(-30).Ticks;
                foreach (var key in new List<string>(Viewed.Keys))
                    if (Viewed[key] < cutoff) Viewed.Remove(key);
            }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath));
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
            File.Move(tmp, FilePath, true);
        }
    }

#if !SKREETOS_WEB
    public static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "SkreetOs";

        public static void Apply(bool on)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) key.SetValue(Name, "\"" + Environment.ProcessPath + "\" --maximized");
            else if (key.GetValue(Name) != null) key.DeleteValue(Name);
            var previous = Path.Combine(AppContext.BaseDirectory, "AgentDashboard.exe");
            if (key.GetValue("AgentDashboard") is string command &&
                command.Equals("\"" + previous + "\" --minimized", StringComparison.OrdinalIgnoreCase))
                key.DeleteValue("AgentDashboard", false);
        }

        public static bool IsOn()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(Name) is string s && s.Contains(Environment.ProcessPath ?? "\u0000", StringComparison.OrdinalIgnoreCase);
        }
    }
#endif
}
