using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SkreetOs
{
    // A file attached to the next message, or an extra folder the agent may use (kept for the whole chat).
    public class Chip
    {
        public string Path { get; init; }
        public bool IsFolder { get; init; }
        public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\')) is var n && n != "" ? n : Path;
        public string Glyph => IsFolder ? "\uE8B7" : ChatPane.IsImage(Path) ? "\uEB9F" : "\uE8A5";
    }

    // One chat window inside the Chat tab. Each pane has its own framework, chat, model, effort,
    // permissions and folder, and runs its own CLI process, so several can work at once.
    public partial class ChatPane : UserControl
    {
        public int Number { get; }
        // The pane's name everywhere it's shown (header, Ongoing list, alerts, palette, status bar, queue window):
        // your own name when you've renamed it, else the name after its model.
        public string PaneName => CustomName ?? ModelName;

        // Your own name for the pane (Rename… / F2 on the header); null = named after its model. Saved as PaneState.Name.
        public string CustomName { get; private set; }

        // The default name, after the model: the one picked here, else the one the CLI last replied with,
        // else the one most recently used with this tool (what "Default" resolves to), else the tool name.
        internal string ModelName
        {
            get
            {
                var m = Model ?? (Tool == "codex" ? defaultModel : null)
                     ?? Chat?.Messages.LastOrDefault(x => !x.IsUser && !string.IsNullOrEmpty(x.Model))?.Model
                     ?? defaultModel;
                return string.IsNullOrEmpty(m) ? ToolName : DisplayModel(m);
            }
        }

        // "claude-opus-5-5" -> "Opus 5.5", "sonnet" -> "Sonnet", "claude-sonnet-4-5-20250929" -> "Sonnet 4.5"; others unchanged.
        static string PrettyModel(string m)
        {
            var s = m.Trim();
            var bracket = s.IndexOf('[');
            if (bracket > 0) s = s.Substring(0, bracket);
            var parts = s.Split('-').ToList();
            if (parts.Count > 0 && parts[0].Equals("claude", StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
            else if (parts.Count != 1) return m.Trim();
            if (parts.Count > 0 && parts[^1].Length == 8 && parts[^1].All(char.IsDigit)) parts.RemoveAt(parts.Count - 1);
            if (parts.Count == 0 || !parts[0].All(char.IsLetter)) return m.Trim();
            var family = char.ToUpper(parts[0][0]) + parts[0].Substring(1).ToLower();
            var version = string.Join(".", parts.Skip(1));
            return version == "" ? family : family + " " + version;
        }

        // Codex models use the display name from Codex's own model list; Claude ids are prettified.
        static string DisplayModel(string m)
        {
            var c = CodexModels().FirstOrDefault(x => x.Slug.Equals(m, StringComparison.OrdinalIgnoreCase));
            return c?.Display ?? (m == ChatRunner.DefaultCodexModel ? "GPT-6.3 Astra" : PrettyModel(m));
        }

        public ChatSession Chat { get; private set; }
        public bool Busy { get; private set; }
        public bool HasDraft => Input.Text.Length != 0;
        public bool Unread { get; private set; }
        public bool Failed { get; private set; }
        public string State { get; private set; } = "New";

        // The pane's status tone (StatusTone.cs). Needs you only while a permission question is live (the hook's
        // PermissionRequest / permission_prompt): a turn that ended with refusals reads as finished (ready for review),
        // not as needing you. A failed turn stays red until the next turn, as before.
        public AgentTone Tone => Busy && tracker?.State == RunState.WaitingApproval ? AgentTone.NeedsYou
                               : Busy ? AgentTone.Working
                               : Failed ? AgentTone.Error
                               : Unread ? AgentTone.Review
                               : AgentTone.Idle;

        // When the current tone began: the turn's start while working, the refusal while it needs you,
        // the turn's end afterwards (null for a new or just-loaded chat).
        public DateTime? ToneSinceUtc => Tone switch
        {
            AgentTone.NeedsYou => tracker?.SinceUtc,
            AgentTone.Working => Chat.TurnStarted ?? busySince,
            _ => finishedAt
        };

        public string PillText => Tones.Pill(Tone, ToneSinceUtc);

        // Set when the CLI reports a refused permission; cleared when the next turn starts, the chat changes,
        // the turn is stopped, or you click or type in the pane.
        bool needsYou;
        // What Claude asked permission for in this pane's latest turn (read by the alert), and calls you then approved.
        internal List<(string Rule, string What)> LastDenials { get; private set; } = new();
        List<string> approvedNext = new();
        DateTime? busySince, finishedAt;

        public event Action<ChatPane, string, string> Alert;   // pane, kind (done/error/permission), text
        public event Action<ChatPane> CloseRequested;
        public event Action<ChatPane> AddPaneRequested;
        public event Action<ChatPane> Changed;                 // state, title or session changed
        public event Action<ChatPane> TurnFinished;

        Process process;
        bool forkNext;                 // the next turn continues a copy (the chat is active elsewhere)
        string chatFolder;             // Claude keeps chats per folder; a new folder means a new chat
        List<SessionInfo> sessions = new List<SessionInfo>();
        string choicesSig = "";
        string defaultModel;           // the model the CLI uses when none is picked (shown instead of "Default")
        string pendingSessionId;       // chat to reopen once it shows up in the scanned history (restored panes)

        // Pane settings (what the old Settings panel held).
        string tool = Providers.DefaultChat(Profiles.Current);
        string modelPick;              // null = the CLI's default
        string effort;                 // null = the CLI's default
        string perm;
        string folder;
        readonly ObservableCollection<Chip> chips = new();
        readonly HashSet<string> grantDirs = new(StringComparer.OrdinalIgnoreCase); // folders of files attached in this chat (Claude needs access)

        static string DefaultPerm(string tool) => Providers.Or(tool).DefaultPermission;

        public ChatPane(int number, string startFolder)
        {
            InitializeComponent();
            Number = number;
            _ = new ChatScroll(Messages);
            folder = Directory.Exists(startFolder ?? "") ? startFolder : Platform.StartFolder;
            Chips.ItemsSource = chips;
            chips.CollectionChanged += (_, _) => Chips.Visibility = chips.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Chat = new ChatSession { Tool = Tool };
            Messages.ItemsSource = Chat.Messages;
            Input.TextChanged += (_, _) => UpdateSlash();
            Input.LostKeyboardFocus += (_, e) => { if (!IsInSlashPopup(e.NewFocus as DependencyObject)) CloseSlash(); };
            FillFrameworkChoices();
            GotKeyboardFocus += (s, e) => { if (!CommandPalette.RestoringFocus) MarkRead(); };
            PreviewMouseDown += (s, e) => MarkRead();
            PreviewKeyDown += (s, e) => MarkRead();
            UpdateVoiceButton();   // ChatPane.Voice.cs
            InitScale();   // Ctrl+wheel size (ChatPane.Scale.cs)
            // F2 anywhere in the pane renames it (like renaming a file).
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None && !renaming) { BeginRename(); e.Handled = true; }
            };
            TitleEdit.PreviewKeyDown += TitleEdit_KeyDown;
            // Clicking away saves: focus moving elsewhere (not into the box's own right-click menu), or a click
            // anywhere else in the pane, even on something that doesn't take focus.
            TitleEdit.LostKeyboardFocus += (s, e) =>
            {
                if (e.NewFocus is MenuItem || e.NewFocus is ContextMenu) return;
                EndRename(save: true);
            };
            PreviewMouseDown += (s, e) =>
            {
                // Only clicks on the pane itself: a menu's popup isn't part of it.
                if (renaming && !TitleEdit.IsMouseOver && e.OriginalSource is Visual v && IsAncestorOf(v)) EndRename(save: true);
            };
        }

        // ---------------- rename ----------------
        // The header's title becomes a text box holding the pane's name. Enter or clicking away saves,
        // Esc cancels, and an empty name (or the default one) goes back to naming the pane after its model.
        bool renaming;

        static string CleanName(string name)
        {
            var n = Util.OneLine(name ?? "", 60).Trim();
            return n == "" ? null : n;
        }

        public void BeginRename()
        {
            if (renaming) return;
            renaming = true;
            TitleEdit.Text = PaneName;
            TitleText.Visibility = Visibility.Collapsed;
            TitleEdit.Visibility = Visibility.Visible;
            if (TitleEdit.Focus()) TitleEdit.SelectAll();
            else
                // Not focusable until it's laid out: try again once it is, or give up and show the title again.
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!renaming) return;
                    if (TitleEdit.Focus()) TitleEdit.SelectAll();
                    else EndRename(save: false);
                }));
        }

        void EndRename(bool save)
        {
            if (!renaming) return;
            renaming = false; // first, so hiding the box (which moves focus) doesn't end it twice
            bool hadFocus = TitleEdit.IsKeyboardFocusWithin;
            if (save)
            {
                var name = CleanName(TitleEdit.Text);
                if (name == ModelName) name = null;
                CustomName = name;
            }
            TitleEdit.Visibility = Visibility.Collapsed;
            TitleText.Visibility = Visibility.Visible;
            UpdateHeader();
            if (hadFocus) Input.Focus(); // Enter or Esc: back to typing; clicking away keeps the new focus
        }

        public void ResetName()
        {
            if (renaming) EndRename(save: false);
            if (CustomName == null) return;
            CustomName = null;
            UpdateHeader();
        }

        void TitleEdit_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { EndRename(save: true); e.Handled = true; }
            else if (e.Key == Key.Escape) { EndRename(save: false); e.Handled = true; }
        }

        void HeaderMenu_Opened(object sender, RoutedEventArgs e) =>
            ResetNameItem.Visibility = CustomName != null ? Visibility.Visible : Visibility.Collapsed;

        // From the header's right-click menu. Wait for the menu to close and hand focus back before the box takes it.
        void Rename_Click(object sender, RoutedEventArgs e) =>
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(BeginRename));

        void ResetName_Click(object sender, RoutedEventArgs e) => ResetName();

        public string Tool => tool;
        internal ChatProvider Provider => Providers.Or(Tool);
        public string ToolName => Provider.Name;
        string Folder => (folder ?? "").Trim();
        string Permission => perm;
        // Claude in Auto mode: its own safety check decides permission requests, so by the time an alert could be
        // answered it has usually already gone ahead. The alerts menu leaves these out (MainWindow.AddAlert).
        public bool DecidesPermissionsItself => Tool == "claude" && perm == "auto";
        string Model => string.IsNullOrWhiteSpace(modelPick) ? null : modelPick.Trim();
        string DefaultEffort => Provider.FixedDefaultEffort ?? ConfiguredValue(Tool, "effort");
        (string Id, string Label, string Short)[] Perms => Provider.Permissions;
        string PermShort => Perms.FirstOrDefault(p => p.Id == perm).Short ?? perm;

        // The CLI's own default: its settings file first, else the model this tool used most recently.
        string ResolveDefaultModel()
        {
            if (Provider.FixedDefaultModel != null) return Provider.FixedDefaultModel;
            var recent = sessions.Where(s => s.Source == Tool && !string.IsNullOrEmpty(s.Model)).OrderByDescending(s => s.Updated).FirstOrDefault()?.Model;
            var cfg = ConfiguredValue(Tool, "model");
            // An alias like "opus" in settings: show the full id it last resolved to, if known.
            if (cfg != null && !cfg.Contains('-') && recent != null && recent.Contains(cfg, StringComparison.OrdinalIgnoreCase)) cfg = recent;
            var m = cfg ?? recent;
            return string.IsNullOrWhiteSpace(m) ? null : m.Trim();
        }

        // Reads a top-level key from Claude's settings.json or Codex's config.toml.
        // key: "model" or "effort" (Claude "effortLevel", Codex "model_reasoning_effort").
        static string ConfiguredValue(string tool, string key)
        {
            try
            {
                if (tool == "claude")
                {
                    var p = Path.Combine(Accounts.Claude, "settings.json");
                    if (!File.Exists(p)) return null;
                    using var d = JsonDocument.Parse(File.ReadAllText(p));
                    return d.RootElement.ValueKind == JsonValueKind.Object ? Util.Str(d.RootElement, key == "effort" ? "effortLevel" : key) : null;
                }
                if (tool == "opencode" && key == "model")
                    foreach (var name in new[] { "opencode.json", "opencode.jsonc" })
                    {
                        var p = Path.Combine(Accounts.OpenCodeConfig, name);
                        if (!File.Exists(p)) continue;
                        using var d = JsonDocument.Parse(File.ReadAllText(p), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                        if (Util.Str(d.RootElement, "model") is string m) return m;
                    }
            }
            catch { }
            return null;
        }

        // ---------------- Codex model list (from Codex's own cache) ----------------
        sealed record CodexModel(string Slug, string Display, bool Listed, string[] Efforts, string Description);
        static List<CodexModel> codexModels = new();
        static DateTime codexModelsStamp;

        static List<CodexModel> CodexModels()
        {
            var p = Path.Combine(Accounts.Codex, "models_cache.json");
            try
            {
                var stamp = File.Exists(p) ? File.GetLastWriteTimeUtc(p) : default;
                if (stamp == codexModelsStamp) return codexModels;
                codexModelsStamp = stamp;
                var list = new List<CodexModel>();
                if (stamp != default)
                {
                    using var d = JsonDocument.Parse(Util.ReadShared(p));
                    if (Util.Has(d.RootElement, "models", out var models) && models.ValueKind == JsonValueKind.Array)
                        foreach (var m in models.EnumerateArray())
                        {
                            var slug = Util.Str(m, "slug");
                            if (string.IsNullOrEmpty(slug)) continue;
                            var efforts = Util.Has(m, "supported_reasoning_levels", out var lv) && lv.ValueKind == JsonValueKind.Array
                                ? lv.EnumerateArray().Select(x => Util.Str(x, "effort")).Where(x => !string.IsNullOrEmpty(x)).ToArray()
                                : Array.Empty<string>();
                            list.Add(new CodexModel(slug, Util.Str(m, "display_name") ?? slug, Util.Str(m, "visibility") != "hide", efforts, Util.Str(m, "description") ?? ""));
                        }
                }
                codexModels = list;
            }
            catch { }
            return codexModels;
        }

        // ---------------- saved state ----------------
        public PaneState GetState() => new PaneState
        {
            Tool = Tool, SessionId = Chat.SessionId ?? pendingSessionId, Folder = Folder, Permission = Permission, Model = Model,
            ChatId = ChatUid, AgentName = Chat.AgentName, Effort = effort, Name = CustomName,
            ExtraDirs = chips.Where(c => c.IsFolder).Select(c => c.Path).ToList(),
            TaskId = TaskId, AgentId = TaskAgentId,
            Scale = Math.Abs(TextScale - 1) < 0.001 ? null : TextScale,
            Muted = VoiceMuted
        };

        public void ApplyState(PaneState s)
        {
            if (s == null) return;
            if (Providers.IsChat(s.Tool)) SelectFramework(s.Tool);
            if (!string.IsNullOrEmpty(s.Permission) && s.Tool == Tool) perm = Provider.SavedPermission(s.Permission);
            if (!string.IsNullOrWhiteSpace(s.Model)) modelPick = s.Model;
            if (!string.IsNullOrWhiteSpace(s.Effort)) effort = s.Effort;
            if (TaskWorktrees.KeepsFolder(s.Folder)) folder = s.Folder;
            foreach (var d in s.ExtraDirs ?? new List<string>()) if (Directory.Exists(d)) AddChip(d, true);
            if (s.ChatId != null || s.SessionId != null) SwitchChat(SkreetStore.ChatUidOf(s));   // neither: a new pane, or a chat it already shows
            pendingSessionId = s.SessionId;
            Chat.AgentName = s.AgentName;
            CustomName = CleanName(s.Name);
            TaskId = s.TaskId; TaskAgentId = s.AgentId;
            if (s.Scale is double scale) SetScale(scale, hint: false);
            VoiceMuted = s.Muted; UpdateVoiceButton();
            TryOpenPending();
            UpdateHeader();
        }

        void TryOpenPending()
        {
            if (pendingSessionId == null || Busy) return;
            var s = sessions.FirstOrDefault(x => x.Id == pendingSessionId && x.Source == Tool);
            if (s == null) return;
            pendingSessionId = null;
            OpenSession(s, own: true);
        }
        public string ChatTitle => Chat.Messages.FirstOrDefault(m => m.IsUser) is ChatMessage first ? Util.OneLine(first.Text, 60) : "New chat";

        // The pane's title: the most recent prompt sent, without the attached-files list SkreetOs adds.
        public string LastPrompt
        {
            get
            {
                var last = Chat.Messages.LastOrDefault(m => m.IsUser && !string.IsNullOrWhiteSpace(m.Text));
                if (last == null) return "New chat";
                var text = last.Text;
                var cut = text.IndexOf("\n\nAttached files:", StringComparison.Ordinal);
                if (cut > 0) text = text.Substring(0, cut);
                return Util.OneLine(text, 80);
            }
        }

        public string CurrentFolder => Folder;

        // Why nothing can be sent from here, or null. The task's worktree counts, also when this pane is in another folder: it may have
        // ended up in the project folder when the worktree went.
        internal string FolderProblem => TaskWorktrees.Problem(TaskId, Folder) ?? (Directory.Exists(Folder) ? null : "Its folder doesn't exist any more.");

        public void SelectFramework(string newTool)
        {
            if (Busy || newTool == Tool || !Providers.IsChat(newTool)) return;
            tool = newTool;
            NewChat();
            FillFrameworkChoices();
        }

        public void FocusInput() { Input.Focus(); MarkRead(); BringIntoView(); }
        public void SetCanAddPane(bool on) => AddPaneBtn.IsEnabled = on;

        // ---------------- choices ----------------
        void FillFrameworkChoices()
        {
            perm = DefaultPerm(Tool);
            modelPick = null;
            effort = null;
            defaultModel = null;
            choicesSig = "";
            slashCache = null;
            UpdateChoices(sessions);
            UpdateHeader();
        }

        // Called on every dashboard refresh with the latest sessions.
        public void UpdateChoices(List<SessionInfo> all)
        {
            sessions = all ?? new List<SessionInfo>();
            TryOpenPending();
            UpdateUsage();
            var newDefault = ResolveDefaultModel();
            var sig = Tool + Chat.SessionId + newDefault;
            if (sig == choicesSig) return;
            choicesSig = sig;
            defaultModel = newDefault;
            UpdateHeader();
        }

        void SetFolder(string path)
        {
            if (Busy || !Directory.Exists(path ?? "")) return;
            folder = path;
            UpdateHeader();
        }

        void Close_Click(object sender, RoutedEventArgs e)
        {
            if (Busy && MessageBox.Show(Window.GetWindow(this), PaneName + " is still working. Stop it and close the pane?", "SkreetOs",
                                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            Stop();
            paneClosed = true;   // ChatPane.Context.cs: late fact suggestions for this pane are dropped
            CloseRequested?.Invoke(this);
        }

        void AddPane_Click(object sender, RoutedEventArgs e) => AddPaneRequested?.Invoke(this);
        void NewChat_Click(object sender, RoutedEventArgs e) { NewChat(); FocusInput(); }

        // ---------------- menus ----------------
        static MenuItem Item(string header, Action click = null, bool check = false, bool enabled = true, string gesture = null, string tip = null)
        {
            // A TextBlock header keeps underscores in names from turning into access keys.
            var m = new MenuItem { Header = new TextBlock { Text = header }, IsChecked = check, IsEnabled = enabled, InputGestureText = gesture ?? "" };
            if (tip != null) m.ToolTip = tip;
            if (click != null) m.Click += (_, _) => click();
            return m;
        }

        static MenuItem Heading(string text) => new MenuItem
        {
            Header = new TextBlock { Text = text, FontSize = 11, Foreground = (Brush)Application.Current.FindResource("Muted") },
            IsHitTestVisible = false, Focusable = false
        };

        static void Show(FrameworkElement target, ContextMenu menu, PlacementMode placement = PlacementMode.Top)
        {
            // A context menu inherits its font from the button that opens it; icon buttons use the icon font.
            menu.FontFamily = new FontFamily("Segoe UI");
            menu.FontSize = 13;
            menu.PlacementTarget = target;
            menu.Placement = placement;
            menu.IsOpen = true;
        }

        void Plus_Click(object sender, RoutedEventArgs e)
        {
            var m = new ContextMenu { MinWidth = 230 };
            m.Items.Add(Item("Add files or photos", AttachFiles, gesture: "Ctrl+U",
                tip: Provider.AttachesImages ? "Images are attached to the prompt; other files are passed by path." : Provider.Speaker + " reads the files (images included) from their paths."));
            m.Items.Add(Item("Add folder", AddFolder, tip: "Give the agent access to another folder for this chat."));
            if (Provider.HasPlugins)
            {
                var plugins = Item("Plugins");
                // Plugins connected for this pane's model (before the first check, the usual ones, still marked "Checking…").
                foreach (var plugin in Plugin.Current.Where(p => p.StatusFor(Tool) is "Connected" or "Checking…"))
                    plugins.Items.Add(Item(plugin.Name, () => InsertPlugin(plugin), gesture: plugin.StatusFor(Tool), tip: plugin.Description));
                plugins.Items.Add(new Separator());
                plugins.Items.Add(Item("Manage plugins…", () => (Window.GetWindow(this) as MainWindow)?.OpenPlugins()));
                m.Items.Add(plugins);
            }
            m.Items.Add(Item("Paste image from clipboard", PasteImage, enabled: Clipboard.ContainsImage(), gesture: "Ctrl+V"));
            m.Items.Add(new Separator());
            m.Items.Add(Item("Slash commands", () => { Input.Focus(); if (!Input.Text.StartsWith(SlashPrefix)) { Input.Text = SlashPrefix + Input.Text; } Input.CaretIndex = 1; UpdateSlash(); },
                gesture: SlashPrefix, tip: Tool == "claude" ? "Your skills and commands (/name)" : Tool == "codex" ? "Your Codex skills ($name)" : "Type the CLI's own commands (/name)"));

            if (Provider.HasAgents)
            {
                var agents = Item("Agent", enabled: !Busy, gesture: AgentLabel ?? "Default");
                foreach (var a in AgentOptions())
                    agents.Items.Add(Item(a.Label, () => { Chat.AgentName = a.Id == "" ? null : a.Id; UpdateHeader(); },
                        check: (Chat.AgentName ?? "") == a.Id, tip: a.Description));
                m.Items.Add(agents);
            }

            var perms = Item("Permission mode", enabled: !Busy, gesture: PermShort);
            foreach (var p in Perms)
                perms.Items.Add(Item(p.Label, () => { perm = p.Id; UpdateHeader(); }, check: perm == p.Id));
            m.Items.Add(perms);
            Show(PlusBtn, m);
        }

        void Folder_Click(object sender, RoutedEventArgs e)
        {
            var m = new ContextMenu { MinWidth = 240 };
            m.Items.Add(Item("Start from scratch", StartFromScratch, enabled: !Busy, tip: "Make a new empty project folder and start a new chat in it"));
            m.Items.Add(Item("Open a folder…", BrowseFolder, enabled: !Busy));
            m.Items.Add(Item("Show in File Explorer", () => { try { Process.Start("explorer.exe", "\"" + Folder + "\""); } catch { } }, enabled: Directory.Exists(Folder)));
            m.Items.Add(new Separator());
            m.Items.Add(Item(Path.GetFileName(Folder.TrimEnd('\\')) is var f && f != "" ? f : Folder, check: true, tip: Folder));
            var recent = sessions.Where(s => !string.IsNullOrEmpty(s.Project)).GroupBy(s => s.Project, StringComparer.OrdinalIgnoreCase)
                                 .OrderByDescending(g => g.Max(s => s.Updated))
                                 .Where(g => Directory.Exists(g.Key) && !string.Equals(g.Key.TrimEnd('\\'), Folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                                 .Take(30).ToList();
            foreach (var g in recent.Take(8))
                m.Items.Add(Item(g.First().ProjectShort, () => SetFolder(g.Key), enabled: !Busy, tip: g.Key));
            if (recent.Count > 8)
            {
                var more = Item("Folders");
                foreach (var g in recent.Skip(8)) more.Items.Add(Item(g.First().ProjectShort, () => SetFolder(g.Key), enabled: !Busy, tip: g.Key));
                m.Items.Add(more);
            }
            Show(FolderBtn, m);
        }

        void StartFromScratch()
        {
            try
            {
                var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SkreetOs Projects");
                var dir = Path.Combine(root, "New project " + DateTime.Now.ToString("yyyy-MM-dd HHmmss"));
                Directory.CreateDirectory(dir);
                SetFolder(dir);
                NewChat();
                FocusInput();
            }
            catch (Exception ex) { StatusText.Text = "Could not make a folder: " + ex.Message; }
        }

        void BrowseFolder()
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Folder, Description = "Folder the agent works in" };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) SetFolder(dlg.SelectedPath);
        }

        void Model_Click(object sender, RoutedEventArgs e)
        {
            var m = new ContextMenu { MinWidth = 250 };
            m.Items.Add(Heading("Framework"));
            foreach (var p in Providers.All)
            {
                var missing = p.Id != Tool ? p.Availability() : null;
                m.Items.Add(Item(p.MenuName + (missing != null ? " (not installed)" : ""), () => SelectFramework(p.Id),
                    check: Tool == p.Id, enabled: !Busy, tip: missing));
            }
            m.Items.Add(new Separator());
            m.Items.Add(Heading("Model"));
            var current = Model;
            m.Items.Add(Item("Default" + (defaultModel != null ? " · " + DisplayModel(defaultModel) : ""), () => PickModel(null),
                check: current == null, enabled: !Busy, tip: Provider.FixedDefaultModel != null ? "SkreetOs default" : "The model set in " + ToolName));

            var seen = sessions.Where(s => s.Source == Tool && !string.IsNullOrEmpty(s.Model)).Select(s => s.Model)
                               .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            IEnumerable<(string Id, string Label, string Tip)> main, more;
            if (Tool != "codex")
            {
                var quick = Provider.QuickModels;
                main = quick.Select(x => (x, Tool == "claude" ? PrettyModel(x) : x, (string)null));
                more = seen.Where(x => !quick.Contains(x, StringComparer.OrdinalIgnoreCase)).Select(x => (x, x, (string)null));
            }
            else
            {
                var cm = CodexModels();
                main = cm.Where(x => x.Listed).Select(x => (x.Slug, x.Display, x.Description));
                more = cm.Where(x => !x.Listed).Select(x => (x.Slug, x.Display, x.Description))
                         .Concat(seen.Where(s => !cm.Any(x => x.Slug.Equals(s, StringComparison.OrdinalIgnoreCase))).Select(x => (x, x, (string)null)));
            }
            foreach (var (id, label, tip) in main)
                m.Items.Add(Item(label, () => PickModel(id), check: string.Equals(current, id, StringComparison.OrdinalIgnoreCase), enabled: !Busy, tip: tip));
            m.Items.Add(new Separator());

            var efforts = EffortChoices();
            if (efforts.Length > 0)
            {
                var defaultEffort = DefaultEffort;
                var eff = Item("Effort", enabled: !Busy, gesture: Cap(effort ?? defaultEffort ?? "Default"));
                eff.Items.Add(Item("Default" + (defaultEffort != null ? " · " + Cap(defaultEffort) : ""), () => { effort = null; UpdateHeader(); }, check: effort == null));
                foreach (var x in efforts) eff.Items.Add(Item(Cap(x), () => { effort = x; UpdateHeader(); }, check: effort == x));
                m.Items.Add(eff);
            }

            var moreItem = Item("More models", enabled: !Busy);
            foreach (var (id, label, tip) in more)
                moreItem.Items.Add(Item(label, () => PickModel(id), check: string.Equals(current, id, StringComparison.OrdinalIgnoreCase), tip: tip ?? id));
            if (Tool == "opencode") AddOpenCodeModels(m, moreItem, current);
            if (moreItem.Items.Count > 0) moreItem.Items.Add(new Separator());
            var box = new TextBox { Width = 180, Text = current ?? "", ToolTip = "Type a model name and press Enter" };
            var typed = new MenuItem { Header = box, StaysOpenOnClick = true };
            box.KeyDown += (_, k) =>
            {
                if (k.Key != Key.Enter) return;
                k.Handled = true;
                PickModel(box.Text.Trim() == "" ? null : box.Text.Trim());
                m.IsOpen = false;
            };
            moreItem.Items.Add(Heading("Type a model name"));
            moreItem.Items.Add(typed);
            m.Items.Add(moreItem);
            Show(ModelBtn, m);
        }

        // OpenCode's own model list, one submenu per provider connected in it (OpenRouter alone has hundreds).
        void AddOpenCodeModels(ContextMenu menu, MenuItem more, string current)
        {
            void Fill(int at)
            {
                foreach (var provider in OpenCodeProvider.KnownModels.GroupBy(x => x.Split('/')[0]).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var sub = Item(provider.Key, tip: provider.Count() + " models");
                    foreach (var id in provider)
                        sub.Items.Add(Item(id.Substring(provider.Key.Length + 1), () => PickModel(id), check: string.Equals(current, id, StringComparison.Ordinal), tip: id));
                    more.Items.Insert(at++, sub);
                }
                if (OpenCodeProvider.KnownModels.Count == 0) more.Items.Insert(at, Item("OpenCode didn't list its models. Type one below.", enabled: false));
            }
            var start = more.Items.Count;
            var asked = OpenCodeProvider.Models();
            if (asked.IsCompleted || OpenCodeProvider.KnownModels.Count > 0) { Fill(start); return; }
            var waiting = Item("Asking OpenCode for its models…", enabled: false);
            more.Items.Add(waiting);
            asked.ContinueWith(_ => Dispatcher.BeginInvoke(() =>
            {
                if (!menu.IsOpen) return;
                more.Items.Remove(waiting);
                Fill(start);
            }), TaskScheduler.Default);
        }

        string[] EffortChoices()
        {
            if (Tool != "codex") return Provider.Efforts;
            var id = Model ?? defaultModel;
            var cm = CodexModels().FirstOrDefault(x => x.Slug.Equals(id ?? "", StringComparison.OrdinalIgnoreCase));
            return cm?.Efforts.Length > 0 ? cm.Efforts : Provider.Efforts;
        }

        static string Cap(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0]) + s.Substring(1);

        void PickModel(string id)
        {
            modelPick = id;
            // An effort the new model doesn't offer falls back to the default.
            if (effort != null && !EffortChoices().Contains(effort)) effort = null;
            UpdateHeader();
        }

        void History_Click(object sender, RoutedEventArgs e)
        {
            var m = new ContextMenu { MinWidth = 300, MaxHeight = 520 };
            m.Items.Add(Item("＋ New chat", () => { NewChat(); FocusInput(); }, enabled: !Busy));
            m.Items.Add(new Separator());
            var mine = sessions.Where(s => s.Source == Tool && s.Kind == "chat").Take(40).ToList();
            if (Chat.SessionId != null && !mine.Any(s => s.Id == Chat.SessionId))
                m.Items.Add(Item("This chat · " + ChatTitle, check: true));
            foreach (var s in mine)
                m.Items.Add(Item((s.Active ? "● " : "") + Util.OneLine(s.Title, 54), () => OpenSession(s),
                    check: s.Id == Chat.SessionId, enabled: !Busy, gesture: s.UpdatedText, tip: s.Title + "\n" + s.Project));
            if (mine.Count == 0) m.Items.Add(Item("No earlier " + ToolName + " chats", enabled: false));
            Show(HistoryBtn, m, PlacementMode.Bottom);
        }

        // ---------------- attachments ----------------
        internal static bool IsImage(string p) =>
            new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" }.Contains(Path.GetExtension(p ?? "").ToLowerInvariant());

        void AddChip(string path, bool isFolder)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            path = Path.GetFullPath(path);
            if (chips.Any(c => c.IsFolder == isFolder && string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase))) return;
            chips.Add(new Chip { Path = path, IsFolder = isFolder });
        }

        void AddPaths(IEnumerable<string> paths)
        {
            foreach (var p in paths)
            {
                if (Directory.Exists(p)) AddChip(p, true);
                else if (File.Exists(p)) AddChip(p, false);
            }
        }

        void RemoveChip_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is Chip c) chips.Remove(c);
        }

        void AttachFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true, Title = "Add files or photos",
                Filter = "All files|*.*|Images|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp",
                InitialDirectory = Directory.Exists(Folder) ? Folder : null
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true) AddPaths(dlg.FileNames);
            Input.Focus();
        }

        void AddFolder()
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Folder, Description = "Another folder the agent may use in this chat" };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) AddChip(dlg.SelectedPath, true);
            Input.Focus();
        }

        // Saves a clipboard image as a PNG in the temp folder and attaches it.
        void PasteImage()
        {
            try
            {
                var img = Clipboard.GetImage();
                if (img == null) return;
                var dir = Path.Combine(Platform.TempDir, "pasted");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "image-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
                using (var fs = File.Create(file))
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(img));
                    enc.Save(fs);
                }
                AddChip(file, false);
            }
            catch (Exception ex) { StatusText.Text = "Could not paste the image: " + ex.Message; }
        }

        void Input_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        void Input_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            AddPaths(files);
            e.Handled = true;
        }

        // ---------------- slash commands ----------------
        sealed record SlashCommand(string Name, string Description, string Where);
        List<SlashCommand> slashCache;
        DateTime slashCacheTime;
        List<AgentDefinition> skillDefs = new();
        Popup slashPopup;
        ListBox slashList;

        string SlashPrefix => Provider.SlashPrefix;

        public void UpdateSkills(List<AgentDefinition> current)
        {
            if (ReferenceEquals(skillDefs, current)) return;
            skillDefs = current ?? new List<AgentDefinition>();
            slashCache = null;
        }

        // Claude: your skills and commands, plugin ones as plugin:name. Codex: your Codex skills ($name).
        List<SlashCommand> SlashCommands()
        {
            if (slashCache != null && DateTime.UtcNow - slashCacheTime < TimeSpan.FromMinutes(1)) return slashCache;
            var list = new List<SlashCommand>();
            static string PluginName(string where) => where.StartsWith("Plugin: ", StringComparison.Ordinal) ? where.Substring(8).Split('@')[0].Split(' ')[0] : null;
            foreach (var s in skillDefs)
            {
                if (Tool == "codex") { if (s.Where == "Codex") list.Add(new(s.Name, s.Description, "Codex skill")); continue; }
                if (Tool != "claude") continue;   // other CLIs: no skill list yet
                if (s.Where == "Claude Code (yours)") list.Add(new(s.Name, s.Description, "Your skill"));
                else if (PluginName(s.Where) is string pl) list.Add(new(pl + ":" + s.Name, s.Description, pl));
            }
            if (Tool == "claude")
            {
                try
                {
                    foreach (var (dir, where, _) in InstalledPlugins.Claude(Accounts.Claude, "commands"))
                        foreach (var f in Util.Files(dir, "*.md", 2))
                        {
                            var rel = Path.GetRelativePath(dir, f);
                            var name = Path.ChangeExtension(rel, null).Replace('\\', ':');
                            if (PluginName(where) is string pl) name = pl + ":" + name;
                            string desc = "";
                            try { var fm = Scanner.FrontMatter(Util.ReadShared(f)); fm.TryGetValue("description", out desc); } catch { }
                            list.Add(new(name, Util.OneLine(desc ?? "", 160), where == "Claude Code (yours)" ? "Your command" : PluginName(where) ?? where));
                        }
                }
                catch { }
            }
            slashCache = list.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                             .OrderBy(x => x.Name.Contains(':')).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            slashCacheTime = DateTime.UtcNow;
            return slashCache;
        }

        bool IsInSlashPopup(DependencyObject d)
        {
            for (; d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
                if (slashPopup != null && d == slashPopup.Child) return true;
            return false;
        }

        void CloseSlash() { if (slashPopup != null) slashPopup.IsOpen = false; }

        // While the draft is "/word" (or "$word" for Codex) with no space yet, show matching commands above the box.
        void UpdateSlash()
        {
            var t = Input.Text;
            if (t.Length == 0 || t[0] != SlashPrefix[0] || t.Contains(' ') || t.Contains('\n')) { CloseSlash(); return; }
            var q = t.Substring(1);
            var all = SlashCommands();
            var matches = all.Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                             .OrderBy(c => !c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase)).ThenBy(c => c.Name.Contains(':'))
                             .Take(60).ToList();
            if (slashPopup == null)
            {
                slashList = new ListBox
                {
                    MaxHeight = 300, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                    Foreground = (Brush)FindResource("Text"), Focusable = false
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(slashList, ScrollBarVisibility.Disabled);
                slashList.PreviewMouseLeftButtonUp += (_, _) => { if (slashList.SelectedItem is ListBoxItem li) InsertSlash((SlashCommand)li.Tag); };
                slashPopup = new Popup
                {
                    PlacementTarget = Input, Placement = PlacementMode.Top, StaysOpen = true, AllowsTransparency = true,
                    Child = new Border
                    {
                        Background = (Brush)FindResource("Overlay"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Child = slashList
                    }
                };
            }
            slashList.Items.Clear();
            if (matches.Count == 0)
                slashList.Items.Add(new ListBoxItem
                {
                    Content = all.Count == 0 ? (Tool == "claude" ? "No skills or commands installed" : Tool == "codex" ? "No Codex skills installed" : "SkreetOs doesn't list " + ToolName + "'s commands") : "No match",
                    IsEnabled = false
                });
            foreach (var c in matches)
            {
                var row = new DockPanel();
                var where = new TextBlock { Text = c.Where, FontSize = 11, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(where, Dock.Right);
                row.Children.Add(where);
                var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
                text.Inlines.Add(new System.Windows.Documents.Run(SlashPrefix + c.Name) { FontWeight = FontWeights.SemiBold });
                if (!string.IsNullOrEmpty(c.Description))
                    text.Inlines.Add(new System.Windows.Documents.Run("  " + c.Description) { Foreground = (Brush)FindResource("Muted"), FontSize = 12 });
                row.Children.Add(text);
                slashList.Items.Add(new ListBoxItem { Content = row, Tag = c, ToolTip = c.Description, Padding = new Thickness(6, 3, 6, 3) });
            }
            if (matches.Count > 0) slashList.SelectedIndex = 0;
            slashPopup.Width = Math.Max(260, Input.ActualWidth);
            slashPopup.IsOpen = true;
        }

        void InsertSlash(SlashCommand c)
        {
            Input.Text = SlashPrefix + c.Name + " ";
            Input.CaretIndex = Input.Text.Length;
            CloseSlash();
            Input.Focus();
        }

        // Up/Down/Enter/Tab/Escape while the slash list is open. Returns true if the key was used.
        bool SlashKey(Key key)
        {
            if (slashPopup?.IsOpen != true || slashList.Items.Count == 0) return false;
            var n = slashList.Items.Count;
            switch (key)
            {
                case Key.Down: slashList.SelectedIndex = (slashList.SelectedIndex + 1) % n; slashList.ScrollIntoView(slashList.SelectedItem); return true;
                case Key.Up: slashList.SelectedIndex = (slashList.SelectedIndex - 1 + n) % n; slashList.ScrollIntoView(slashList.SelectedItem); return true;
                case Key.Escape: CloseSlash(); return true;
                case Key.Tab:
                case Key.Enter:
                    if (slashList.SelectedItem is ListBoxItem { Tag: SlashCommand c }) { InsertSlash(c); return true; }
                    return false;
            }
            return false;
        }

        // ---------------- chats ----------------
        public void NewChat()
        {
            if (Busy) return;
            pendingSessionId = null;
            VoiceReader.Stop(this);
            Chat = new ChatSession { Tool = Tool, AgentName = Chat.Tool == Tool ? Chat.AgentName : null };
            Messages.ItemsSource = Chat.Messages;
            forkNext = false; chatFolder = null; Failed = false;
            needsYou = false; finishedAt = null; StatusPhrase = null;
            TaskId = TaskAgentId = null;   // a fresh chat isn't the task's agent any more
            SwitchChat(SkreetStore.NewUid());
            grantDirs.Clear();
            SetState("New", "New chat. Each message runs the " + ToolName + " CLI with your normal subscription login.");
            choicesSig = "";
            UpdateChoices(sessions);
        }

        // Shows an earlier chat and continues it on the next message.
        // own = this pane's own chat from before a restart, so it is never treated as "active elsewhere".
        public async void OpenSession(SessionInfo s, bool own = false)
        {
            if (Busy || s == null) return;
            pendingSessionId = null;
            if (!own) TaskId = TaskAgentId = null;   // another chat picked from history isn't the task's agent
            if (s.Source != Tool && Providers.IsChat(s.Source))
            {
                tool = s.Source;
                FillFrameworkChoices();
            }
            VoiceReader.Stop(this);
            Chat = new ChatSession { Tool = s.Source, SessionId = s.Id, AgentName = Chat.Tool == s.Source ? Chat.AgentName : null };
            Messages.ItemsSource = Chat.Messages;
            grantDirs.Clear();
            if (TaskWorktrees.KeepsFolder(s.Project)) folder = s.Project;
            chatFolder = Folder;
            // A chat that is open somewhere else right now is continued as a copy, so the two never write over each other.
            forkNext = s.Active && !own;
            if (!own) SwitchChat(forkNext ? SkreetStore.NewUid() : SkreetStore.ChatUidOf(new PaneState { Tool = s.Source, SessionId = s.Id }));
            Failed = false;
            needsYou = false; finishedAt = null; StatusPhrase = null;
            SetState("Loading", "Loading " + Util.OneLine(s.Title, 60) + "…");
            try
            {
                var src = Scanner.ById(s.Source);
                var root = Scanner.RootOf(App.Config, src);
                var msgs = await Task.Run(() => src.Get(root, s));
                if (Chat.SessionId != s.Id) return;
                foreach (var m in msgs.Where(m => m.HasText || m.HasTools))
                {
                    m.ProjectFolder = s.Project;
                    Chat.Messages.Add(m);
                }
            }
            catch (Exception ex) { Chat.Messages.Add(Note("Could not read this chat: " + ex.Message)); }
            SetState("Idle", forkNext
                ? "This chat is active elsewhere. Sending here continues a copy, so the original is left alone."
                : "Earlier chat loaded. Sending continues it.");
            choicesSig = "";
            UpdateChoices(sessions);
        }

        static ChatMessage Note(string text) => new ChatMessage { Role = "assistant", Speaker = "SkreetOs", IsNote = true, Text = text, Ts = DateTime.UtcNow };

        // Phone: when you wrote it there. From: the command it came with, when that went through the hub.
        sealed record QueuedMessage(string Text, DateTime? Phone = null, PhoneCommand From = null);
        readonly LinkedList<QueuedMessage> queued = new();
        public int QueuedCount => queued.Count;
        bool stopping, interrupting;
        string originalId;

        void UpdateQueue()
        {
            QueueBar.Visibility = queued.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            QueueBar.IsEnabled = !stopping;
            QueueText.Text = queued.Count == 0 ? "" : $"{queued.Count} queued · {Util.OneLine(queued.First.Value.Text, 100)}";
            QueueText.ToolTip = string.Join("\n", queued.Select((q, i) => $"{i + 1}. {(q.Phone != null ? "From your phone: " : "")}{Util.OneLine(q.Text, 120)}"));
            Changed?.Invoke(this);
        }

        void Recall_Click(object sender, RoutedEventArgs e) => RecallQueued("It was taken out of the queue there and put back in that chat's message box.");

        void RecallQueued(string why = "The turn it waited for was stopped or failed there.")
        {
            DropEnded();
            if (queued.Count == 0) return;
            var drafts = string.Join("\n\n", queued.Select(q => q.Text));
            foreach (var q in queued) q.From?.NotSent(why);
            Input.Text = drafts + (Input.Text.Length == 0 ? "" : "\n\n" + Input.Text);
            Input.CaretIndex = Input.Text.Length;
            queued.Clear();
            UpdateQueue();
        }

        // Messages from the phone whose time ran out, or that may not be sent from there any more.
        internal void DropEnded()
        {
            var over = queued.Where(q => q.From?.Over == true).ToList();
            foreach (var q in over) queued.Remove(q);
            if (over.Count > 0) UpdateQueue();
        }

        // The next one that may still go out, or null.
        QueuedMessage NextQueued()
        {
            QueuedMessage next = null;
            while (next == null && queued.First is { } first)
            {
                queued.RemoveFirst();
                if (first.Value.From?.Begin() != false) next = first.Value;
            }
            UpdateQueue();
            return next;
        }

        void Input_KeyDown(object sender, KeyEventArgs e)
        {
            if (SlashKey(e.Key)) { e.Handled = true; return; }
            var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (ctrl && e.Key == Key.U) { e.Handled = true; AttachFiles(); return; }
            if (ctrl && e.Key == Key.V)
            {
                if (Clipboard.ContainsImage()) { e.Handled = true; PasteImage(); return; }
                if (Clipboard.ContainsFileDropList()) { e.Handled = true; AddPaths(Clipboard.GetFileDropList().Cast<string>()); return; }
                return;
            }
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
            e.Handled = true;
            if (Busy && ctrl) Interrupt_Click(sender, e);
            else Send(Input.Text, typed: true);
        }

        void Send_Click(object sender, RoutedEventArgs e) => Send(Input.Text, typed: true);
        void Stop_Click(object sender, RoutedEventArgs e) => Stop();

        public void Stop()
        {
            interrupting = false;
            RecallQueued();
            if (Busy && !stopping) RequestStop();
        }

        bool CanResume => !string.IsNullOrEmpty(Chat.SessionId) && (!forkNext || Chat.SessionId != originalId);

        void Interrupt_Click(object sender, RoutedEventArgs e)
        {
            if (!Busy || stopping || !SecretWarning.MaySend(Input)) return;
            if (!Busy || stopping) { StatusText.Text = "The turn ended meanwhile. Press Enter to send."; return; }   // while you were asked
            var prompt = WithAttachments(Input.Text.Trim(), null);
            if (prompt == "") { StatusText.Text = "Type the replacement prompt first."; Input.Focus(); return; }
            if (!CanResume) { StatusText.Text = "Session starting. Queue now or interrupt once connected."; return; }
            if (!RequestStop()) return;
            interrupting = true;
            CaptureFacts(Input.Text);   // your own words only (ChatPane.Context.cs)
            queued.AddFirst(new QueuedMessage(prompt));
            Input.Clear();
            UpdateQueue();
        }

        bool RequestStop()
        {
            try
            {
                stopping = true;
                if (process != null && !process.HasExited) process.Kill(true);
                SetActivity(null, null);
                StatusText.Text = "Stopping…";
                InterruptBtn.IsEnabled = SendBtn.IsEnabled = false;
                return true;
            }
            catch (Exception ex)
            {
                stopping = false;
                StatusText.Text = "Could not stop: " + ex.Message;
                return false;
            }
        }

        // Adds the attached files to the prompt and clears them. Images go to Codex as real attachments
        // when images != null; everything else is passed by path (Claude reads files, images included, itself).
        string WithAttachments(string prompt, List<string> images)
        {
            var files = chips.Where(c => !c.IsFolder).Select(c => c.Path).ToList();
            if (files.Count == 0) return prompt;
            foreach (var f in files.ToList())
            {
                var c = chips.First(x => !x.IsFolder && x.Path == f);
                chips.Remove(c);
                if (Path.GetDirectoryName(f) is string d) grantDirs.Add(d);
                if (images != null && Provider.AttachesImages && IsImage(f)) { images.Add(f); files.Remove(f); }
            }
            if (files.Count == 0) return prompt == "" ? "See the attached image(s)." : prompt;
            var list = string.Join("\n", files.Select(f => "- " + f));
            return (prompt == "" ? "Look at these files." : prompt) + "\n\nAttached files:\n" + list;
        }

        // typed: the text is what you typed in this pane, so it may be read for fact suggestions (ChatPane.Context.cs).
        // It's checked for keys and passwords first (SecretWarning.cs); the phone's messages are checked in RemoteServer.
        public async void Send(string text, bool typed = false)
        {
            if (typed)
            {
                var asked = Input.Text;
                if (!SecretWarning.MaySend(Input)) return;
                // A turn that failed while you were asked puts its queued messages back in the box: sending now would lose them.
                if (stopping || Input.Text != asked) { StatusText.Text = "Not sent: the turn ended while you were asked. Check the message, then press Enter."; return; }
            }
            await SendAsync(text, typed);
        }

        List<string> TakeApproved() { var a = approvedNext; approvedNext = new(); return a; }

        // An alert's Allow: resumes this Claude chat with exactly the refused calls allowed, for that one turn.
        // Your unsent draft stays in the box. Returns false when it can't run now (busy, or not a Claude chat).
        internal bool Approve(List<(string Rule, string What)> asks)
        {
            if (Busy || stopping || Tool != "claude" || Chat.SessionId == null || asks.Count == 0) return false;
            approvedNext = asks.Select(a => a.Rule).ToList();
            var draft = Input.Text;
            _ = SendAsync("I approve this: " + string.Join("; ", asks.Select(a => a.What)) +
                ". Go ahead and do it now, then continue where you left off.");
            Input.Text = draft; Input.CaretIndex = draft.Length;
            if (!Busy) { approvedNext = new(); return false; }
            return true;
        }

        // A message from the phone through the hub (MainWindow.Sync.cs): sent, or queued while a turn runs. What you were writing here,
        // attached files included, stays as it is. sent: files that came with it, attached like your own.
        // phone: when it was written there. from: the command it came with. Returns why it couldn't be sent, or null; then from says how it goes on.
        internal string SendRemote(string text, IReadOnlyList<string> sent, DateTime? phone = null, PhoneCommand from = null)
        {
            if (stopping) return PaneName + " is stopping. Try again in a moment.";
            if (!Busy && ChatRunner.Availability(Tool) is string problem) return problem;
            if (!Busy && FolderProblem is string gone) return gone;
            if (!Busy && from?.Begin() == false) return null;   // too late, and it has said so
            var (draft, caret) = (Input.Text, Input.CaretIndex);
            var files = chips.Where(c => !c.IsFolder).ToList();
            foreach (var f in files) chips.Remove(f);
            foreach (var f in sent) AddChip(f, false);
            _ = SendAsync(text, false, phone, from);   // takes the prompt and files before its first await, so the draft can go straight back
            if (!Busy) from?.NotSent("It couldn't be sent there.");
            foreach (var f in files) chips.Add(f);
            Input.Text = draft; Input.CaretIndex = caret;
            return null;
        }

        public Task SendAsync(string text, bool typed = false) => SendAsync(text, typed, null, null);

        async Task SendAsync(string text, bool typed, DateTime? phone, PhoneCommand from)
        {
            var images = new List<string>();
            var raw = (text ?? "").Trim();
            if (stopping || (raw == "" && !chips.Any(c => !c.IsFolder))) return;
            CloseSlash();
            if (Busy)
            {
                if (typed) CaptureFacts(raw);
                queued.AddLast(new QueuedMessage(WithAttachments(raw, null), phone, from));
                Input.Clear();
                UpdateQueue();
                return;
            }
            if (ChatRunner.Availability(Tool) is string problem) { StatusText.Text = problem; return; }
            if (FolderProblem is string gone) { StatusText.Text = gone; return; }
            var prompt = WithAttachments(raw, images);
            if (typed) CaptureFacts(raw);

            // Claude, Gemini and OpenCode keep a chat in its folder, so continuing a chat from another folder isn't possible.
            if (Provider.ChatsPerFolder && Chat.SessionId != null && chatFolder != null &&
                !string.Equals(chatFolder.TrimEnd('\\'), Folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                Chat.SessionId = null; forkNext = false;
                AddLive(Chat, Note("The folder changed, so this message starts a new " + Provider.Speaker + " chat in " + Folder + "."));
            }
            chatFolder = Folder;
            pendingSessionId = null;
            App.Config.ChatFolder = Folder;

            Busy = true; Failed = false;
            busySince = DateTime.UtcNow;
            Input.Text = "";
            SetBusyUi(true);
            var chat = Chat;
            bool stoppedByUser = false;
            var opts = new TurnOptions
            {
                Folder = Folder, Permission = Permission, Model = Model, Effort = effort, Fork = forkNext, Images = images,
                Context = ContextForTurn(),   // your saved facts for this folder and task, after the checks (ChatPane.Context.cs)
                AllowTools = TakeApproved(),
                AddDirs = chips.Where(c => c.IsFolder).Select(c => c.Path)
                               .Concat(Provider.NeedsFileFolders ? grantDirs : Enumerable.Empty<string>())
                               .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            };
            int code = -1;
            try
            {
                while (true)
                {
                    originalId = chat.SessionId;
                    chat.Messages.Add(new ChatMessage { Role = "user", Text = prompt + (opts.Images.Count > 0 ? "\n\n" + string.Join("\n", opts.Images.Select(i => "🖼 " + Path.GetFileName(i))) : ""), Ts = DateTime.UtcNow, PhoneUtc = phone });
                    needsYou = false; // a new turn (first or queued) supersedes an earlier refusal
                    SetState("Working", ToolName + " is starting…");
                    SetActivity("Current request · waiting for activity", chat.Messages.Last().Text);
                    var run = BeginRun(chat, prompt);
                    opts.HookToken = hookToken;
                    code = await ChatRunner.RunTurn(chat, prompt, opts,
                        m => Dispatcher.Invoke(() => { m.ProjectFolder = opts.Folder; AddLive(chat, m); }),
                        (label, detail) => Dispatcher.Invoke(() =>
                        {
                            if (!stopping && chat == Chat) SetActivity(label, detail);
                        }),
                        a => Dispatcher.Invoke(() =>
                        {
                            // A tool you allowed live this turn isn't asked about again (another hook may have refused
                            // its first try, which Claude still lists as a denial).
                            var denials = UnansweredDenials(chat.Denials);
                            if (denials.Count == 0) return;
                            // Only while this chat is still the pane's: a refusal from a chat you've left isn't this pane's state.
                            if (chat == Chat) { needsYou = true; UpdateHeader(); }
                            LastDenials = denials;
                            Alert?.Invoke(this, "permission", denials.Count == chat.Denials.Count ? a
                                : "Claude wants permission to: " + string.Join(" · ", denials.Select(x => x.What)));
                        }),
                        p => { process = p; from?.Sent(); }, wasStopped: () => stopping,
                        onLine: () => Dispatcher.BeginInvoke(() => ObserveStream(run)));
                    EndRun(run, code, stopping);   // stopped or interrupted: cancelled, not failed
                    process = null;
                    opts.Images = new List<string>(); // images belong to the first prompt only
                    if (CanResume) opts.Fork = forkNext = false;
                    if (chat != Chat || queued.Count == 0 || !CanResume || (!interrupting && (code != 0 || stopping))) break;
                    if (!Directory.Exists(opts.Folder) || NextQueued() is not QueuedMessage next) break;
                    // The previous CLI has exited. Only now may the next one resume its session.
                    if (interrupting) AddLive(chat, Note("Interrupted. Sending your next prompt."));
                    interrupting = stopping = false;
                    InterruptBtn.IsEnabled = SendBtn.IsEnabled = true;
                    (prompt, phone, from) = next;
                    if (Provider.NeedsFileFolders)
                        opts.AddDirs = opts.AddDirs.Concat(grantDirs).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    code = -1;
                }
            }
            catch (Exception ex) { AddLive(chat, Note("Could not run the CLI: " + ex.Message)); }
            finally
            {
                process = null;
                from?.NotSent("Its agent couldn't be started there.");   // says nothing once one was
                stoppedByUser = stopping && !interrupting;
                EndRun(tracker, code, stoppedByUser);   // a turn that threw still ends its run
                Busy = stopping = interrupting = false;
                SetActivity(null, null);
                SetBusyUi(false);
            }

            if (queued.Count > 0)
            {
                RecallQueued();
                AddLive(chat, Note("Unsent prompts returned to the editor for review."));
            }
            var reply = chat.Messages.LastOrDefault(m => !m.IsUser && m.HasText);
            finishedAt = DateTime.UtcNow;
            if (stoppedByUser)
            {
                needsYou = false; // you stopped it, so you've dealt with it
                SetState("Stopped", "Stopped. You can continue in this pane.");
            }
            else if (code == 0)
            {
                Unread = !IsKeyboardFocusWithin;
                SetState("Done", "Done. Follow-ups continue this chat.");
                Alert?.Invoke(this, "done", "Replied: " + Util.OneLine(reply?.Text ?? "(no text)", 120));
            }
            else
            {
                Failed = true; Unread = !IsKeyboardFocusWithin;
                SetState("Stopped", $"Stopped (exit code {code}).");
                Alert?.Invoke(this, "error", "Stopped with exit code " + code + (reply != null ? ": " + Util.OneLine(reply.Text, 100) : ""));
            }
            choicesSig = "";
            TurnFinished?.Invoke(this);
        }

        void SetBusyUi(bool busy)
        {
            SendBtn.ToolTip = busy ? "Queue: send after the current turn (Enter)" : "Send (Enter)";
            SendBtn.Content = busy ? "\uE8CB" : "\uE724";
            InterruptBtn.Visibility = StopBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            InterruptBtn.IsEnabled = SendBtn.IsEnabled = true;
            StopBtn.IsEnabled = busy;
            FolderBtn.IsEnabled = ModelBtn.IsEnabled = HistoryBtn.IsEnabled = NewChatBtn.IsEnabled = !busy;
        }

        // ---------------- display ----------------
        void SetActivity(string label, string detail)
        {
            CommandBar.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
            if (detail == null) { CommandText.Clear(); return; }
            StatusText.Text = "";
            CommandLabel.Text = ToolName + " · " + label;
            if (CommandText.Text == detail) return;
            CommandText.Text = detail;
            CommandText.ScrollToHome();
        }

        void PaneSizeChanged(object sender, SizeChangedEventArgs e)
        {
            CommandText.MaxHeight = Math.Clamp(e.NewSize.Height * 0.30, 58, 320);
        }

        void SetState(string state, string status)
        {
            State = state;
            StatusText.Text = status;
            UpdateHeader();
        }

        // You're reading it on your phone. A refusal still waits for you here.
        internal void ReadOnPhone()
        {
            if (!Unread || Busy) return;
            Unread = false;
            UpdateHeader();
        }

        void MarkRead()
        {
            if (!Unread && !needsYou) return;
            Unread = false; needsYou = false;
            UpdateHeader();
        }

        // Called every second by MainWindow's status clock so the pill's age keeps ticking.
        public void RefreshPill()
        {
            var tone = Tone;
            PillLabel.Text = Tones.Pill(tone, ToneSinceUtc);
            PillLabel.Foreground = Tones.Brush(tone);
            Pill.Background = Tones.Brush(tone, soft: true);
            System.Windows.Automation.AutomationProperties.SetName(Pill, "Status: " + Tones.Label(tone));   // no age: it changes every second
            Pill.ToolTip = tone switch
            {
                AgentTone.NeedsYou => (RunDetail ?? "Asking for permission") + "\n",
                AgentTone.Review => "New reply. Click the pane to mark it read.\n",
                AgentTone.Error => "The last turn stopped with an error.\n",
                _ => ""
            } + "Click here for actions";
        }

        public void UpdateHeader()
        {
            var f = Folder.TrimEnd('\\');
            FolderText.Text = Path.GetFileName(f) is var name && name != "" ? name : f;
            FolderBtn.ToolTip = "Working folder: " + Folder + "\nClick to change it";
            ModelText.Text = DisplayModel(Model ?? defaultModel ?? "Default");
            var eff = effort ?? DefaultEffort;
            EffortText.Text = Cap(eff ?? "");
            ModelBtn.ToolTip = $"{ToolName} · {Model ?? defaultModel ?? "default model"}{(eff != null ? " · " + eff + " effort" : "")}\nClick to change framework, model or effort";
            PlusBtn.ToolTip = $"Add files, folders, slash commands, agent and permission mode\nPermission mode: {Perms.FirstOrDefault(p => p.Id == perm).Label}";
            // After the model's name: the helper model's status for the latest prompt (ChatPane.Runs.cs), else the prompt itself.
            TitleText.Text = (Chat.AgentName == null ? "" : AgentLabel + " · ") + PaneName + (Chat.Messages.Any(m => m.IsUser) ? " — " + (StatusPhrase ?? LastPrompt) : "");
            TitleText.ToolTip = Chat.Messages.Any(m => m.IsUser) ? "Last prompt: " + LastPrompt : null;

            RefreshPill();
            var tone = Tone;
            bool marked = tone == AgentTone.Working || Tones.CallsForYou(tone);
            Frame.BorderBrush = marked ? Tones.Brush(tone) : (Brush)FindResource("SurfaceLine");
            Frame.BorderThickness = new Thickness(marked ? 2 : 1);

            var parts = new List<string>();
            if (Chat.SessionId != null) parts.Add((forkNext ? "copy of " : "") + Chat.SessionId.Substring(0, Math.Min(8, Chat.SessionId.Length)));
            if (Chat.TokensIn + Chat.TokensOut > 0) parts.Add($"{Util.Tokens(Chat.TokensIn)} in / {Util.Tokens(Chat.TokensOut)} out");
            if (Chat.CostUsd > 0) parts.Add($"≈ ${Chat.CostUsd:0.00}");
            InfoText.Text = string.Join(" · ", parts);
            UpdateUsage();
            Changed?.Invoke(this);
        }

        // The ring in the input toolbar: how full this chat's context window is at its latest model call.
        // (Plan limits are shared by every chat, so they live in the main window's bottom status bar.)
        void UpdateUsage()
        {
            var info = Chat.SessionId == null ? null : sessions.FirstOrDefault(s => s.Id == Chat.SessionId && s.Source == Chat.Tool);
            long used = Chat.Tool is "claude" or "opencode" && Chat.ContextTokens > 0 ? Chat.ContextTokens : info?.ContextTokens ?? 0;
            var model = Chat.Messages.LastOrDefault(x => !x.IsUser && !string.IsNullOrEmpty(x.Model))?.Model ?? info?.Model ?? Model ?? defaultModel ?? "";
            long window = info?.ContextWindow > 0 ? info.ContextWindow : Providers.Or(Chat.Tool).ContextWindow(model, used);
            double frac = Math.Clamp(used / (double)window, 0, 1);

            UsageArc.Stroke = UsageColor(frac, "Accent");
            UsageArc.Data = Arc(frac, 6.75, 8, 8);
            var estimate = info?.ContextWindow > 0 ? "" : " (estimated capacity)";
            var description = used > 0
                ? $"Context usage: {frac:P0} · {used:N0} of {window:N0} tokens{estimate}"
                : "Context usage unavailable until the session reports token counts";
            UsageRing.ToolTip = description;
            System.Windows.Automation.AutomationProperties.SetName(UsageRing, description);
        }

        Brush UsageColor(double fraction, string normal) => (Brush)FindResource(fraction >= 0.9 ? "Danger" : fraction >= 0.7 ? "Warning" : normal);

        // Clockwise arc from 12 o'clock covering frac of a circle.
        static Geometry Arc(double frac, double r, double cx, double cy)
        {
            if (frac <= 0) return Geometry.Empty;
            if (frac >= 0.999) return new EllipseGeometry(new Point(cx, cy), r, r);
            var angle = frac * 2 * Math.PI;
            var end = new Point(cx + r * Math.Sin(angle), cy - r * Math.Cos(angle));
            var fig = new PathFigure { StartPoint = new Point(cx, cy - r), IsClosed = false };
            fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, frac > 0.5, SweepDirection.Clockwise, true));
            var g = new PathGeometry(); g.Figures.Add(fig); g.Freeze();
            return g;
        }
    }
}
