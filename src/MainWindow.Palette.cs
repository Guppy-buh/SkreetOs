using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;

namespace SkreetOs
{
    // Ctrl+K command palette (after Kairos IDE's): commands, open panes and chats, found by fuzzy search.
    // Also the table density setting, which the palette can toggle.
    public partial class MainWindow
    {
        ChatPane paletteFocusPane;   // the pane that had the keyboard when the palette opened
        const int PaletteRecentChats = 8, PaletteChatCap = 50;

        void InitPalette()
        {
            Palette.Source = PaletteResults;
            CompactCheck.IsChecked = IsCompact;
            Themes.Current.Changed += (s, e) => CompactCheck.IsChecked = IsCompact;   // Appearance → Density may change it
        }

        void TogglePalette()
        {
            if (Palette.IsOpen) { Palette.Close(); return; }
            paletteFocusPane = panes.FirstOrDefault(p => p.IsKeyboardFocusWithin);
            Palette.Open();
        }

        // ---------------- table density ----------------
        // Appearance → Density (AppearanceSettings.Density); Themes.Apply sets GridRowHeight and saves.
        static bool IsCompact => Themes.Current.Settings.Density == "Compact";

        // Starts from an unsaved Appearance slider change, if any, and takes over its save, so that save can't put the
        // old density back.
        void SetCompactRows(bool on)
        {
            var s = (appearancePending ?? Themes.Current.Settings).Clone();
            appearancePending = null;
            appearanceSaveTimer?.Stop();
            s.Density = on ? "Compact" : "Comfortable";
            Themes.Current.Apply(s);
            CompactCheck.IsChecked = on;
        }

        void CompactRows_Click(object sender, RoutedEventArgs e) => SetCompactRows(CompactCheck.IsChecked == true);

        // ---------------- rows ----------------
        // Builds the palette rows for a query. Empty: commands, then panes, layouts, then the most recent chats.
        // Otherwise every word must fuzzy-match; groups are ordered by their best match.
        IList<PaletteItem> PaletteResults(string query)
        {
            var words = (query ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            var groups = new List<(string name, List<(PaletteItem item, int score)> rows)>
            {
                ("Commands", Ranked(PaletteCommands(), words)),
                ("Panes", Ranked(PalettePanes(), words)),
                ("Layout", Ranked(PaletteLayouts(paletteFocusPane), words)),   // MainWindow.Panes.cs
                ("Chats", PaletteChats(words))
            };

            var ordered = words.Length == 0 ? groups
                : groups.Select((g, i) => (g, i)).OrderByDescending(x => x.g.rows.Count == 0 ? int.MinValue : x.g.rows[0].score)
                        .ThenBy(x => x.i).Select(x => x.g).ToList();
            var result = new List<PaletteItem>();
            foreach (var g in ordered)
            {
                if (g.rows.Count == 0) continue;
                result.Add(new PaletteItem { IsHeader = true, Group = g.name });
                result.AddRange(g.rows.Select(r => r.item));
            }
            return result;
        }

        // Candidate rows with the text they are searched by: title first, then keywords (weighted lower).
        record PaletteEntry(PaletteItem Item, string Keywords);

        static List<(PaletteItem item, int score)> Ranked(IEnumerable<PaletteEntry> entries, string[] words)
        {
            if (words.Length == 0) return entries.Select(e => (e.Item, 0)).ToList();
            return entries.Select(e => (e.Item, score: Fuzzy.Match(words, e.Item.Title, e.Keywords)))
                .Where(x => x.score != null)
                .Select((x, i) => (x.Item, score: x.score.Value, i))
                .OrderByDescending(x => x.score).ThenBy(x => x.i)
                .Select(x => (x.Item, x.score)).ToList();
        }

        List<PaletteEntry> PaletteCommands()
        {
            var list = new List<PaletteEntry>();
            void Add(bool enabled, string title, string subtitle, string keywords, Action run)
            {
                if (enabled) list.Add(new PaletteEntry(new PaletteItem { Title = title, Subtitle = subtitle, Run = run }, keywords));
            }
            var app = (App)Application.Current;
            var target = panes.Contains(paletteFocusPane) ? paletteFocusPane : panes.FirstOrDefault();

            Add(Tabs.SelectedItem != ChatTab, "Go to Chat", null, "tab panes alerts", () => { CloseDrawer(); Tabs.SelectedItem = ChatTab; });
            // Task queue (MainWindow.Tasks.cs)
            Add(Tabs.SelectedItem != TasksTab, "Tasks", $"{Plural(openTasks.Count, "open task")} · the board", "go to tab tasks board queue kanban backlog qa", () => NavTasks_Click(null, null));
            Add(true, "Clean up finished tasks", "Suggests tasks to complete or archive; you confirm each one", "cleaner tidy done resolve archive worktree", OpenCleaner);
            if (notices.LastOrDefault(n => n.Undo != null) is TaskNotice undo)
                Add(true, $"Undo completing {undo.Undo.Key}", $"Back to {StatusName(undo.Undo.From)}", "undo reopen task resolved cancelled", () => UndoClose(undo));
            Add(Tabs.SelectedItem != ReviewTab, "Review", "What agents changed in their worktrees: diff, merge or discard", "go to tab review diff changes merge worktree git branch", () => OpenReview(null));
            // Orchestrator (MainWindow.Orchestrator.cs)
            Add(Tabs.SelectedItem != OrchestratorTab, "Orchestrator", $"One chat that files, launches and follows up on tasks · {Plural(needsYou.Count, "item")} need you", "go to orchestrator lead manager plan delegate needs you inbox", () => OpenOrchestrator());
            // The hub and other PCs (MainWindow.Others.cs): only the way there. Nothing of theirs can be done from here.
            Add(othersFeed is { Paired: true } && Tabs.SelectedItem != OthersTab, "Other computers", "The hub and the other PCs of this profile", "go to tab hub pc steam machine remote sync", () => NavOthers_Click(null, null));
            foreach (var p in panes.Where(p => p.PendingApprovals > 0).Take(3))
            {
                var pane = p;
                Add(true, "Approve " + pane.PaneName + "'s request", "Approve this request", "approve allow permission yes", () => pane.AnswerOldestApproval(ApprovalChoice.AllowOnce));
                Add(true, "Decline " + pane.PaneName + "'s request", "Reject this request", "deny refuse permission no", () => pane.AnswerOldestApproval(ApprovalChoice.Deny));
            }
            var needing = PanesNeedingYou();   // MainWindow.StatusBar.cs
            Add(true, "Next agent that needs you", (needing.Count == 0 ? "No chat pane needs you right now" : $"{Plural(needing.Count, "chat pane")} · {needing[0].Title}") + " (Ctrl+Shift+J)",
                "jump go to next agent pane needs you attention waiting permission approval error review", JumpToNextAgent);
            // Terminals (MainWindow.Terminals.cs)
            Add(true, TerminalShown ? "Hide terminal" : "Show terminal", "The terminal drawer under the chat panes (Ctrl+`)", "toggle terminal shell console powershell cmd drawer", ToggleTerminal);
            Add(true, "New terminal", $"In {DefaultTerminalFolder()} (Ctrl+Shift+`)", "open terminal shell console powershell pwsh cmd tab", () => OpenTerminal());
            if (target != null && Directory.Exists(target.CurrentFolder ?? ""))
                Add(true, "Open terminal in this pane's folder", target.CurrentFolder, "terminal here shell console project folder cd", () => OpenTerminal(target.CurrentFolder));
            if (activeTerm != null) Add(true, "Restart terminal", activeTerm.Title, "terminal restart shell reset", () => { activeTerm.Restart(); RenderTerminalTabs(); });
            Add(true, "New task…", "File a task and launch an agent on it, now or later (Ctrl+Shift+N)", "create add task queue launch agent schedule", () => OpenNewTask());
            foreach (var t in openTasks.Take(30))
            {
                var task = t;
                Add(true, $"{t.Key} · {t.Title}", $"Task · {StatusName(t.Status)} · {t.ProjectName}", "task " + t.Priority + " " + t.Summary, () => OpenTaskAgent(task));
            }
            Add(Tabs.SelectedItem != OverviewTab, "Go to Overview", null, "tab sessions recent active projects models", () => { CloseDrawer(); Tabs.SelectedItem = OverviewTab; });
            Add(Tabs.SelectedItem != AgentsTab || !DirectoryTab.IsSelected, "Agents & subagents", "Find or create agents, manage automations, review runs and browse skills", "go to agents directory settings subagents definitions runs schedules", () => { CloseDrawer(); AgentsSettings_Click(null, null); });
            Add(Tabs.SelectedItem != EccTab, "ECC", "Checks, tools and databases", "go to tab everything claude code", () => { CloseDrawer(); EccSettings_Click(null, null); });
            Add(Tabs.SelectedItem != PluginsTab, "Plugins", "Gmail, Google Drive and Dropbox", "go to tab settings apps connectors", OpenPlugins);
            Add(Tabs.SelectedItem != ConnectionsTab, "Connections", "Tools, app settings and alerts", "go to tab settings sources alerts startup", () => { CloseDrawer(); GoConnections_Click(null, null); });
            Add(Tabs.SelectedItem != UsageTab, "Usage", "Plan limits and tokens", "go to tab tokens limits plan", () => { CloseDrawer(); UsageSettings_Click(null, null); });
            // Context engine (MainWindow.Context.cs): the facts SkreetOs adds to chats.
            Add(Tabs.SelectedItem != ContextTab, "Open context", "Facts SkreetOs adds to your chats", "go to tab context facts memory about me project settings",
                () => { CloseDrawer(); ShowContextPage(null); });
            // Appearance (MainWindow.Appearance.cs)
            Add(Tabs.SelectedItem != AppearanceTab, "Appearance", "Light or dark, background, highlight and status colors",
                "go to tab settings theme light dark mode colors colour highlight accent background glass density terminal font line height cursor",
                () => { CloseDrawer(); ShowAppearancePage(); });
            Add(true, App.Config.Cat.Enabled ? "Hide the cat" : "Show the cat", "Its colors are under Settings → Appearance", "pixel cat pet kitty companion toggle",
                () => ChangeCat(c => c.Enabled = !c.Enabled));
            var factKey = ContextKeyFor(panes.Contains(paletteFocusPane) ? paletteFocusPane : null);
            Add(true, "Add a fact…", factKey == "user" ? "About me: added to every chat" : "For this pane's project: " + paletteFocusPane?.CurrentFolder,
                "context fact remember memory note preference rule save", () => { CloseDrawer(); ShowContextPage(factKey); });
            Add(panes.Count < MaxPanes, "New chat pane", $"{panes.Count} of {MaxPanes} agents open (Maximum agents in Settings)", "add open split", () =>
            {
                CloseDrawer();
                Tabs.SelectedItem = ChatTab;
                AddPane();
            });
            Add(target != null && !target.Busy, "New chat in " + target?.PaneName, "Starts a fresh chat in this pane", "reset clear conversation", () =>
            {
                if (!panes.Contains(target) || target.Busy) return;
                CloseDrawer();
                Tabs.SelectedItem = ChatTab;
                target.NewChat();
                ShowPane(target);
            });
            Add(true, App.Config.Voice.Enabled ? "Turn voice off" : "Turn voice on", "Read new chat messages aloud", "voice speech speak read aloud tts sound mute",
                () => SetVoiceEnabled(!App.Config.Voice.Enabled));
            Add(VoiceReader.Speaking, "Stop reading", "Skip the messages being read aloud", "voice speech quiet silence shut up stop skip", VoiceReader.StopAll);
            Add(alerts.Count > 0, "Clear alerts", alerts.Count == 1 ? "1 alert" : $"{alerts.Count} alerts", "dismiss notifications recent alerts", ClearAlerts);
            Add(true, "Refresh now", "Rescan every connected tool", "reload rescan update", ForceFullRefresh);
            Add(true, "Open settings folder", AppConfig.Dir, "config json", () => OpenConfig_Click(null, null));
            Add(true, "Toggle compact rows", IsCompact ? "Tables use compact rows now" : "Tables use comfortable rows now",
                "density table row height compact comfortable", () => SetCompactRows(!IsCompact));
            Add(true, "Restart SkreetOs", "Reopens the app with the same panes", "relaunch reload update", app.Restart);
            return list;
        }

        IEnumerable<PaletteEntry> PalettePanes()
        {
            foreach (var p in panes)
            {
                var pane = p;
                var status = Tones.Label(p.Tone); // same words as the pane headers and status bar
                yield return new PaletteEntry(new PaletteItem
                {
                    Title = p.PaneName == p.ToolName ? p.ToolName : p.PaneName + " · " + p.ToolName,
                    Subtitle = p.ChatTitle,
                    Shortcut = status,
                    Run = () =>
                    {
                        if (!panes.Contains(pane)) return;
                        CloseDrawer();
                        ShowPane(pane);
                    }
                }, "pane " + p.ChatTitle + " " + status);
            }
        }

        List<(PaletteItem item, int score)> PaletteChats(string[] words)
        {
            var sessions = last.Sessions;
            if (words.Length == 0)
                return sessions.Where(s => s.Kind == "chat").OrderByDescending(s => s.Updated).Take(PaletteRecentChats)
                    .Select(s => (ChatItem(s), 0)).ToList();
            return sessions.Where(s => s.Kind == "chat" || s.Kind == "subagent")
                .Select(s => (s, score: Fuzzy.Match(words, s.Title, s.ProjectShort + " " + s.SourceName + " " + (s.Kind == "subagent" ? "subagent " + s.AgentLabel : ""))))
                .Where(x => x.score != null)
                .OrderByDescending(x => x.score).ThenByDescending(x => x.s.Updated)
                .Take(PaletteChatCap)
                .Select(x => (ChatItem(x.s), x.score.Value)).ToList();
        }

        PaletteItem ChatItem(SessionInfo s)
        {
            bool subagent = s.Kind == "subagent";
            bool continuable = !subagent && (s.Source == "claude" || s.Source == "codex");
            var where = string.Join(" · ", new[] { s.SourceName, s.ProjectShort }.Where(x => !string.IsNullOrEmpty(x)));
            var title = Util.OneLine(s.Title, 90);
            return new PaletteItem
            {
                Title = title == "" ? "Untitled chat" : title,
                Subtitle = subagent ? "Subagent" + (where == "" ? "" : " · " + where)
                         : continuable ? where : where + (where == "" ? "" : " · ") + "view only",
                Shortcut = s.UpdatedText,
                Run = () => OpenChatFromPalette(s)
            };
        }

        // Same as clicking the chat in the attention popup or an alert: focus the pane that has it, otherwise open it
        // in a new pane (a chat active elsewhere continues as a copy). Subagents and chats SkreetOs can't
        // continue open in the transcript drawer.
        void OpenChatFromPalette(SessionInfo s)
        {
            if (s.Kind == "subagent" || !(s.Source == "claude" || s.Source == "codex")) { SelectSession(s); return; }
            CloseDrawer();
            Tabs.SelectedItem = ChatTab;
            var open = panes.FirstOrDefault(p => p.Chat.SessionId == s.Id);
            if (open != null) ShowPane(open);
            else AddPane(s);
        }
    }

    // Fuzzy matching for the palette: the query's letters must appear in order (case-insensitive).
    // A whole-substring hit beats a scattered one; contiguous runs, word starts and a match at the very start score higher.
    static class Fuzzy
    {
        // Every word must match the title or the keywords (keyword hits count for less). Null when any word fails.
        public static int? Match(string[] words, string title, string keywords)
        {
            int total = 0;
            foreach (var w in words)
            {
                var inTitle = Score(w, title);
                var inKeywords = Score(w, keywords);
                int? best = inTitle;
                if (inKeywords != null && (best == null || inKeywords.Value * 2 / 3 > best)) best = inKeywords.Value * 2 / 3;
                if (best == null) return null;
                total += best.Value;
            }
            return total;
        }

        public static int? Score(string query, string text)
        {
            if (string.IsNullOrEmpty(query)) return 0;
            if (string.IsNullOrEmpty(text) || query.Length > text.Length) return null;

            int at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                int s = 100 + 12 * query.Length - Math.Min(at, 30);
                if (at == 0) s += 60;
                else if (WordStart(text, at)) s += 40;
                if (query.Length == text.Length) s += 20;
                return s;
            }

            // Scattered: try each place the first letter appears (up to 16) and keep the best.
            var q = query.ToLowerInvariant();
            int? best = null;
            int start = Find(text, q[0], 0);
            for (int tries = 0; start >= 0 && tries < 16; tries++, start = Find(text, q[0], start + 1))
            {
                var s = From(q, text, start);
                if (s == null) break; // a later start can't match if this one couldn't
                if (best == null || s > best) best = s;
            }
            return best;
        }

        static int? From(string q, string text, int start)
        {
            int score = start == 0 ? 10 : 0, run = 0, prev = -1;
            for (int i = 0; i < q.Length; i++)
            {
                int at = i == 0 ? start : Find(text, q[i], prev + 1);
                if (at < 0) return null;
                run = prev >= 0 && at == prev + 1 ? run + 1 : 1;
                score += 1 + Math.Min(run - 1, 3) * 3;
                if (WordStart(text, at)) score += 8;
                if (prev >= 0) score -= Math.Min(at - prev - 1, 4);
                prev = at;
            }
            return score;
        }

        static int Find(string text, char lower, int from)
        {
            for (int i = from; i < text.Length; i++)
                if (char.ToLowerInvariant(text[i]) == lower) return i;
            return -1;
        }

        static bool WordStart(string s, int i) =>
            i == 0 || !char.IsLetterOrDigit(s[i - 1]) || (char.IsUpper(s[i]) && char.IsLower(s[i - 1]));
    }
}
