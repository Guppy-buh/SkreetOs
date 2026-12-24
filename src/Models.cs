using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SkreetOs
{
    public class ToolCall
    {
        public string Name { get; set; }
        public string Input { get; set; }
    }

    public class ChatMessage
    {
        public string ProjectFolder { get; set; }
        public string Role { get; set; }
        public string Text { get; set; }
        public List<ToolCall> Tools { get; set; } = new List<ToolCall>();
        public DateTime? Ts { get; set; }
        public string Model { get; set; }
        public string Speaker { get; set; }

        public bool IsNote { get; set; }   // from SkreetOs about the chat, not part of it
        // What a copy on the hub gets instead of Text (Sync/SyncChats.cs), for text that holds what a tool returned: that never leaves this
        // computer. "" = nothing. Null: Text itself may go.
        public string CopyAs { get; set; }
        public const string ResultStays = "(What a command or helper returned isn't copied.)";

        public DateTime? PhoneUtc { get; set; }   // you wrote it on your phone, then
        public string PcName { get; set; }        // not on the phone but on this PC, at PhoneUtc (only on a hub)
        public DateTime? WrittenUtc => PcName != null ? PhoneUtc ?? Ts : Ts;   // it may have waited behind a turn

        public bool IsUser => Role == "user";
        public bool HasText => !string.IsNullOrWhiteSpace(Text);
        public bool HasTools => Tools.Count > 0;
        public bool IsShellOutput => Tools.Exists(t => t.Name == "shell" || t.Name?.StartsWith("shell (exit ", StringComparison.Ordinal) == true);
        // "claude-opus-5-5  Fri 18 Dec, 00:14": the model (else who replied, when the model isn't known) and when.
        public string Header =>
            (IsUser ? PhoneUtc != null ? "You, from " + (PcName ?? "your phone") : "You" : string.IsNullOrEmpty(Model) ? Speaker : Model) +
            (Ts.HasValue ? "  " + Ts.Value.ToLocalTime().ToString("ddd d MMM, HH:mm") : "") +
            // One that waited, for this computer or for a turn, also says when you wrote it.
            (PhoneUtc is DateTime wrote && Ts.HasValue && Ts.Value - wrote > TimeSpan.FromMinutes(1) ? ", written " + wrote.ToLocalTime().ToString("ddd d MMM, HH:mm") : "");
        public string ToolsText => string.Join("\n", Tools.Select(t => "› " + t.Name + (string.IsNullOrEmpty(t.Input) ? "" : ":  " + t.Input)));
    }

    public class SessionInfo
    {
        public string Source { get; set; }
        public string SourceName { get; set; }
        public string FilePath { get; set; }
        public string Id { get; set; }
        public string Kind { get; set; } = "chat";
        public string ParentId { get; set; }
        public string AgentType { get; set; }
        public string AgentNickname { get; set; }
        public string AgentLabel => string.IsNullOrWhiteSpace(AgentNickname) ? AgentType : $"{AgentType} · {AgentNickname}";
        public string Title { get; set; }
        public string Project { get; set; }
        public string Branch { get; set; }
        public string Model { get; set; }
        public DateTime? Started { get; set; }
        public DateTime Updated { get; set; }
        public int Messages { get; set; }
        public long Tokens { get; set; }
        public long ContextTokens { get; set; }   // tokens in the context window at the latest model call
        public long ContextWindow { get; set; }   // window size, when the log reports it (Codex)
        public string Origin { get; set; }

        public bool Active => (DateTime.UtcNow - Updated.ToUniversalTime()).TotalMinutes < 2;
        public string ActiveText => Active ? "●" : "";

        // Status tone, set on each refresh by SessionWatcher (Claude Code and Codex sessions only; null = not tracked).
        // Sessions open in a chat pane take the pane's tone instead.
        public AgentTone? Tone { get; set; }
        public DateTime? ToneSinceUtc { get; set; }
        // The tables show a dot only for the tones worth a glance: working, needs you, ready for review.
        // Sources without tone tracking (Gemini, OpenCode) still get the old "active in the last 2 minutes" dot, shown as Working.
        public AgentTone? DotTone => Tone ?? (Active ? AgentTone.Working : (AgentTone?)null);
        public string ToneDot => DotTone is AgentTone.Working or AgentTone.NeedsYou or AgentTone.Review ? "●" : "";
        public string ToneTip => Tone is AgentTone t ? Tones.Label(t) : Active ? "Active in the last 2 minutes" : null;
        // Overview's "Live now" table: a status pill (label only; the time is in its tooltip, so a frozen age never shows).
        public string PillText => DotTone is AgentTone t ? Tones.Label(t) : "";
        public string PillTip => Tone is AgentTone t
            ? Tones.Label(t) + (ToneSinceUtc is DateTime since ? " since " + since.ToLocalTime().ToString("HH:mm") : "")
            : ToneTip;
        // Key for AppConfig.Viewed.
        public string ViewKey => Source + "|" + Id;
        public string KindText => Kind == "subagent" ? "Subagent" + (string.IsNullOrEmpty(AgentLabel) ? "" : " (" + AgentLabel + ")") : "Chat";
        // Whether a chat pane can go on with it. OpenCode only knows what's in its database: given a chat from its older files,
        // it would start an empty one under the same id.
        public bool CanContinue => Kind != "subagent" && (Source is "claude" or "codex" || Source == "opencode" && (FilePath ?? "").EndsWith(".db", StringComparison.OrdinalIgnoreCase));
        public string ProjectShort
        {
            get
            {
                if (string.IsNullOrEmpty(Project)) return "";
                var t = Project.TrimEnd('\\', '/');
                var name = Path.GetFileName(t);
                return string.IsNullOrEmpty(name) ? t : name;
            }
        }
        public string UpdatedText => Util.Ago(Updated);
        public string TokensText => Util.Tokens(Tokens);
        public string MetaText
        {
            get
            {
                var parts = new List<string> { SourceName, KindText };
                if (!string.IsNullOrEmpty(Model)) parts.Add(Model);
                if (!string.IsNullOrEmpty(Project)) parts.Add(Project + (string.IsNullOrEmpty(Branch) ? "" : " (" + Branch + ")"));
                parts.Add(Messages + " messages");
                if (Tokens > 0) parts.Add(Util.Tokens(Tokens) + " tokens");
                if (Started.HasValue) parts.Add("started " + Started.Value.ToLocalTime().ToString("g"));
                parts.Add("updated " + Util.Ago(Updated));
                return string.Join("   ·   ", parts);
            }
        }
    }

    public class SourceStatus
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Vendor { get; set; }
        public string Note { get; set; }
        public bool Enabled { get; set; }
        public bool Detected { get; set; }
        public string Path { get; set; }
        public int Chats { get; set; }
        public int Subagents { get; set; }
        public int ActiveCount { get; set; }
        public long Tokens { get; set; }
        public DateTime? LastActivity { get; set; }
        public string Error { get; set; }

        public string StatusLine => Enabled ? (Detected ? "Connected" : "Connected, but no data found") : (Detected ? "Found on this PC · not connected" : "Not found on this PC");
        public string StatsLine => Enabled && Detected
            ? $"{Chats} chats · {Subagents} subagent runs · {ActiveCount} active now\n{Util.Tokens(Tokens)} tokens · last activity {(LastActivity.HasValue ? Util.Ago(LastActivity.Value) : "never")}"
            : Note;
        public string ButtonText => Enabled ? "Disconnect" : "Connect";
        public string Badge => Enabled ? (Detected ? "●" : "◐") : "○";
    }

    public class AgentDefinition
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string Model { get; set; }
        public string Where { get; set; }
        public string FilePath { get; set; }
    }

    public class EccTable
    {
        public string Name { get; set; }
        public int Count { get; set; }
        public System.Data.DataTable Rows { get; set; }
    }

    public class EccDatabase
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public bool Exists { get; set; }
        public string Error { get; set; }
        public List<EccTable> Tables { get; set; } = new List<EccTable>();
    }

    // ---------- Overview tab ----------
    public class StatTile
    {
        public string Label { get; set; }
        public string Value { get; set; }
        public string Sub { get; set; }
        public AgentTone? Tone { get; set; }   // colours the value (the "Live now" tile: its most urgent status)
        public bool HasTone => Tone != null;
    }

    // One day of the Overview's activity chart. Sessions count on the day they were last active.
    public class ActivityDay
    {
        public DateTime Date { get; set; }   // local calendar day
        public int Sessions { get; set; }
        public long Messages { get; set; }
        public long Tokens { get; set; }
        public List<(string Tool, int Sessions)> ByTool { get; set; } = new List<(string, int)>();

        public double Value(string metric) => metric == "messages" ? Messages : metric == "tokens" ? Tokens : Sessions;
    }

    public class ToolOverview
    {
        public string Name { get; set; }
        public string Vendor { get; set; }
        public string StatusLine { get; set; }
        public bool IsActive { get; set; }
        public List<StatTile> Stats { get; set; } = new List<StatTile>();       // big numbers across the card
        public List<ToolDetail> Setup { get; set; } = new List<ToolDetail>();   // from the tool's own config files
        public List<ToolDetail> Usage { get; set; } = new List<ToolDetail>();   // from its session history
    }

    public class GroupRow
    {
        public string Name { get; set; }
        public int Sessions { get; set; }
        public long Messages { get; set; }
        public string TokensText { get; set; }
        public string Tools { get; set; }
        public string LastText { get; set; }
        // share bar (of tokens with a recorded name)
        public double Share { get; set; }
        public string ShareText => Share >= 0.995 ? "100%" : Share < 0.01 && Share > 0 ? "<1%" : $"{Share * 100:0}%";
#if !SKREETOS_WEB
        public System.Windows.GridLength ShareStar => new System.Windows.GridLength(Share > 0 ? Math.Max(Share, 0.004) : 0, System.Windows.GridUnitType.Star);
        public System.Windows.GridLength RestStar => new System.Windows.GridLength(Math.Max(1 - Share, 0), System.Windows.GridUnitType.Star);
#endif
        public string Detail => $"{Tools} · {Sessions} session{(Sessions == 1 ? "" : "s")} · {Messages:N0} msgs · {TokensText} tokens · {LastText}";
        public string Tip => $"{Name}\n{Detail}\n{ShareText} of tokens attributed to named groups\nClick to show these sessions";
    }

    public static class OverviewBuilder
    {
        public static List<StatTile> Tiles(ScanResult r)
        {
            var now = DateTime.UtcNow;
            var s = r.Sessions;
            int today = s.Count(x => x.Updated.ToLocalTime().Date == DateTime.Now.Date);
            int week = s.Count(x => (now - x.Updated.ToUniversalTime()).TotalDays < 7);
            var live = Live(s);
            var liveParts = live.GroupBy(x => LiveBucket(x)).OrderBy(g => Tones.Rank(g.Key))
                                .Select(g => g.Key == AgentTone.Error ? $"{g.Count()} error{(g.Count() == 1 ? "" : "s")}"
                                           : g.Key == AgentTone.NeedsYou ? $"{g.Count()} need{(g.Count() == 1 ? "s" : "")} you"
                                           : g.Key == AgentTone.Review ? $"{g.Count()} ready for review"
                                           : $"{g.Count()} working").ToList();
            return new List<StatTile>
            {
                new StatTile
                {
                    Label = "Live now", Value = live.Count.ToString(),
                    Sub = liveParts.Count > 0 ? string.Join(" · ", liveParts) : "nothing running",
                    Tone = live.Count > 0 ? LiveBucket(live[0]) : null
                },
                new StatTile { Label = "Chats", Value = s.Count(x => x.Kind == "chat").ToString(), Sub = $"{today} today · {week} this week" },
                new StatTile { Label = "Subagents", Value = s.Count(x => x.Kind == "subagent").ToString(), Sub = s.Where(x => x.Kind == "subagent").Select(x => x.AgentType).Distinct().Count() + " agent types" },
                new StatTile { Label = "Messages", Value = s.Sum(x => (long)x.Messages).ToString("N0"), Sub = "all sessions" },
                new StatTile { Label = "Tokens", Value = Util.Tokens(s.Sum(x => x.Tokens)), Sub = Util.Tokens(s.Where(x => (now - x.Updated.ToUniversalTime()).TotalDays < 7).Sum(x => x.Tokens)) + " this week" },
                new StatTile { Label = "Projects", Value = s.Select(x => x.ProjectShort).Where(x => x != "").Distinct().Count().ToString(), Sub = "distinct folders" },
            };
        }

        // ---------- live sessions and status buckets (after Kairos's attention-first queue) ----------
        // A session's tone as the Overview shows it: its tracked tone, or Working for an untracked source active in the
        // last 2 minutes (SessionInfo.DotTone); Idle when it has neither.
        public static AgentTone LiveBucket(SessionInfo s) => s.DotTone ?? AgentTone.Idle;

        static bool IsLive(SessionInfo s) =>
            s.DotTone is AgentTone t && (t == AgentTone.Working || Tones.CallsForYou(t));

        // Working, needing you or ready for review: most urgent first, then the most recently updated.
        public static List<SessionInfo> Live(IEnumerable<SessionInfo> sessions) =>
            sessions.Where(IsLive).OrderBy(x => Tones.Rank(LiveBucket(x))).ThenByDescending(x => x.Updated).ToList();

        // The session table's status chips: "working", "needs" (needs you or an error), "review", or "idle" (everything else).
        public static string StatusBucket(SessionInfo s) => s.DotTone switch
        {
            AgentTone.Working => "working",
            AgentTone.NeedsYou or AgentTone.Error => "needs",
            AgentTone.Review => "review",
            _ => "idle"
        };

        // The last `days` local calendar days, oldest first, ending today. Each session counts once, on the day of its
        // last activity (the logs give a session's total, not a per-day split).
        public static List<ActivityDay> Activity(IEnumerable<SessionInfo> sessions, int days)
        {
            var today = DateTime.Now.Date;
            var first = today.AddDays(-(days - 1));
            var list = Enumerable.Range(0, days).Select(i => new ActivityDay { Date = first.AddDays(i) }).ToList();
            var tools = new Dictionary<DateTime, Dictionary<string, int>>();
            foreach (var s in sessions)
            {
                var day = s.Updated.ToLocalTime().Date;
                if (day < first || day > today) continue;
                var d = list[(int)(day - first).TotalDays];
                d.Sessions++;
                d.Messages += s.Messages;
                d.Tokens += s.Tokens;
                if (!tools.TryGetValue(day, out var byTool)) tools[day] = byTool = new Dictionary<string, int>();
                var name = string.IsNullOrEmpty(s.SourceName) ? "Other" : s.SourceName;
                byTool[name] = byTool.TryGetValue(name, out var n) ? n + 1 : 1;
            }
            foreach (var d in list)
                if (tools.TryGetValue(d.Date, out var byTool))
                    d.ByTool = byTool.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value)).ToList();
            return list;
        }

        public static List<ToolOverview> Tools(ScanResult r)
        {
            var list = new List<ToolOverview>();
            foreach (var st in r.Statuses.Where(x => x.Enabled && x.Id != "ecc")) // ECC has its own tab
            {
                var mine = r.Sessions.Where(x => x.Source == st.Id).ToList();
                var models =mine.Where(x => !string.IsNullOrEmpty(x.Model)).GroupBy(x => x.Model).OrderByDescending(g => g.Count()).Take(3)
                                 .Select(g => $"{g.Key} ({g.Count()})").ToList();
                var projects = mine.Where(x => x.ProjectShort != "").GroupBy(x => x.ProjectShort).OrderByDescending(g => g.Count()).ToList();
                var last = mine.FirstOrDefault(x => x.Kind == "chat") ?? mine.FirstOrDefault();
                var now = DateTime.UtcNow;
                var today = mine.Where(x => x.Updated.ToLocalTime().Date == DateTime.Now.Date).ToList();
                var week = mine.Where(x => (now - x.Updated.ToUniversalTime()).TotalDays < 7).ToList();
                var agentTypes = mine.Where(x => x.Kind == "subagent" && !string.IsNullOrEmpty(x.AgentType)).GroupBy(x => x.AgentType)
                                     .OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ({g.Count()})").Take(4).ToList();
                var first = mine.Select(x => x.Started ?? x.Updated).DefaultIfEmpty().Min();

                var usage = new List<ToolDetail>();
                void U(string label, string value) { if (!string.IsNullOrWhiteSpace(value)) usage.Add(new ToolDetail { Label = label, Value = value }); }
                U("Today", $"{today.Count} sessions · {Util.Tokens(today.Sum(x => x.Tokens))} tokens");
                U("This week", $"{week.Count} sessions · {Util.Tokens(week.Sum(x => x.Tokens))} tokens");
                // Kairos's "average per agent": what one chat typically costs with this tool.
                var chats = mine.Where(x => x.Kind == "chat").ToList();
                U("Average chat", chats.Count > 0 ? $"{chats.Average(x => x.Messages):0} messages · {Util.Tokens((long)chats.Average(x => x.Tokens))} tokens" : null);
                U("Models used", models.Count > 0 ? string.Join(", ", models) : null);
                U("Projects", projects.Count > 0 ? $"{projects.Count} · most used: {projects[0].Key} ({projects[0].Count()})" : null);
                U("Subagents", agentTypes.Count > 0 ? string.Join(", ", agentTypes) : null);
                U("Latest", last != null ? $"{Util.OneLine(last.Title, 70)} · {last.UpdatedText}" : null);
                U("History since", first != default ? first.ToLocalTime().ToString("d MMM yyyy") : null);
                U("Data folder", st.Path);

                list.Add(new ToolOverview
                {
                    Name = st.Name, Vendor = st.Vendor,
                    IsActive = st.ActiveCount > 0,
                    StatusLine = !st.Detected ? "No data found yet" : (st.ActiveCount > 0 ? $"● {st.ActiveCount} active now" : "Idle"),
                    Stats = new List<StatTile>
                    {
                        new StatTile { Label = "Chats", Value = st.Chats.ToString("N0") },
                        new StatTile { Label = "Subagent runs", Value = st.Subagents.ToString("N0") },
                        new StatTile { Label = "Messages", Value = mine.Sum(x => (long)x.Messages).ToString("N0") },
                        new StatTile { Label = "Tokens", Value = Util.Tokens(st.Tokens) },
                    },
                    // "CLI default" alone says little; add the model it actually ran with most recently.
                    Setup = ToolInfo.For(st.Id).Select(d => d.Label == "Default model" && d.Value == "CLI default" && mine.FirstOrDefault(x => !string.IsNullOrEmpty(x.Model)) is SessionInfo recent
                        ? new ToolDetail { Label = d.Label, Value = recent.Model + " (CLI default)" } : d).ToList(),
                    Usage = usage
                });
            }
            return list;
        }

        static GroupRow Row(IGrouping<string, SessionInfo> g, long totalTokens) => new GroupRow
        {
            Name = g.Key, Sessions = g.Count(), Messages = g.Sum(x => (long)x.Messages),
            TokensText = Util.Tokens(g.Sum(x => x.Tokens)),
            Share = totalTokens > 0 ? (double)g.Sum(x => x.Tokens) / totalTokens : 0,
            Tools = string.Join(", ", g.Select(x => x.SourceName).Distinct()),
            LastText = Util.Ago(g.Max(x => x.Updated))
        };

        // Rank by token share, then session count.
        static List<GroupRow> Ranked(IEnumerable<IGrouping<string, SessionInfo>> groups, long total, int take)
        {
            return groups.Select(g => Row(g, total)).OrderByDescending(x => x.Share).ThenByDescending(x => x.Sessions).Take(take).ToList();
        }

        public static List<GroupRow> Projects(ScanResult r, int take = 8)
        {
            var withProject = r.Sessions.Where(x => x.ProjectShort != "").ToList();
            return Ranked(withProject.GroupBy(x => x.ProjectShort), withProject.Sum(x => x.Tokens), take);
        }

        public static List<GroupRow> Models(ScanResult r, int take = 10)
        {
            var withModel = r.Sessions.Where(x => !string.IsNullOrEmpty(x.Model)).ToList();
            return Ranked(withModel.GroupBy(x => x.Model), withModel.Sum(x => x.Tokens), take);
        }
    }

    public class ScanResult
    {
        public DateTime At { get; set; }
        public List<SessionInfo> Sessions { get; set; } = new List<SessionInfo>();
        public List<SourceStatus> Statuses { get; set; } = new List<SourceStatus>();
    }
}
