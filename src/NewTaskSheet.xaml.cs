using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SkreetOs
{
    public partial class NewTaskSheet : UserControl
    {
        public NewTaskSheet()
        {
            InitializeComponent();
            ready = true;
            foreach (var r in SkreetStore.Repeats)
                RepeatBox.Items.Add(new ComboBoxItem { Content = r == "none" ? "Once" : char.ToUpper(r[0]) + r.Substring(1), Tag = r });
            RepeatBox.SelectedIndex = 0;
        }

        // Queues what the sheet asks for (MainWindow.Tasks.cs) and returns at once; the sheet closes when it returns
        // true. The draft goes with it, to be restored if the launch fails.
        public Func<NewTaskRequest, NewTaskDraft, bool> Submitted { get; set; }

        // What was typed, kept per sheet context until a launch succeeds (NewTaskDrafts.cs).
        NewTaskDraftStore drafts;
        public NewTaskDraftStore Drafts => drafts ??= new NewTaskDraftStore(App.Snapshot ? null : NewTaskDraftStore.DefaultPath);
        long? draftJobId;        // the failed launch job the open sheet was restored from, if any
        string opened;           // everything as it opened, to tell whether you changed any of it
        string prefilled;        // the prompt the sheet opened with when no draft was restored

        public bool IsOpen => Visibility == Visibility.Visible;

        IInputElement previousFocus;
        bool ready;              // false while the XAML loads (its controls raise Checked/SelectionChanged as they appear)
        TaskItem forTask;        // "Start an agent" on this task, or null for a new task
        WorktreeArchive.Summary archive;   // forTask's archived worktree, if it has one to restore
        TaskItem routed;         // an open task the prompt names
        string provider;

        // FilterChip is the window's style, so chips are made once the sheet is in the window.
        RadioButton Chip(string group, string label, string tag, bool on, string tip) =>
            new RadioButton { Style = (Style)FindResource("FilterChip"), GroupName = group + GetHashCode(), Content = label, Tag = tag, IsChecked = on, ToolTip = tip, Margin = new Thickness(0, 0, 4, 4) };

        // Opens the sheet: for a new task, or to start another agent on an existing one. Without a prompt of its own,
        // it brings back what was left in it last time (restore: a specific draft, e.g. a failed launch's).
        public void Open(TaskItem task = null, string prompt = null, NewTaskDraft restore = null)
        {
            previousFocus = Keyboard.FocusedElement;
            if (PriorityChips.Children.Count == 0)
                foreach (var (label, id) in new[] { ("Automatic", (string)null), ("Critical", "critical"), ("High", "high"), ("Medium", "medium"), ("Low", "low") })
                    PriorityChips.Children.Add(Chip("Priority", label, id, id == null,
                        id == null ? "A helper model picks it from the prompt (Medium if helpers are off)" : null));
            forTask = task;
            routed = null;
            var cfg = App.Config.Tasks;
            Heading.Text = task == null ? "New task" : "Start an agent on " + task.Key;
            SubHeading.Text = task == null ? "Describe the work. Leave the title empty and a helper model names it."
                                           : task.Title + " · " + task.ProjectName;
            DetailsRow.Visibility = PriorityRow.Visibility = task == null ? Visibility.Visible : Visibility.Collapsed;
            LaunchCheck.Visibility = task == null ? Visibility.Visible : Visibility.Collapsed;
            LaunchCheck.IsChecked = task != null || cfg.LaunchNow;
            OpenWorktree();
            OpenWaits();   // NewTaskWaits.cs
            // A task whose worktree was archived can have it back (ticked: without it the agent starts over).
            archive = task != null && (task.Worktree == null || TaskWorktrees.IsMissing(task)) ? WorktreeArchive.Find(task.Key, task.ProjectFolder) : null;
            RestoreCheck.Visibility = archive != null ? Visibility.Visible : Visibility.Collapsed;
            RestoreText.Text = archive != null ? $"Restore its archived worktree ({archive.Contents})" : "";
            RestoreCheck.IsChecked = archive != null;
            PromptBox.Text = prompt ?? task?.Prompt ?? "";
            TitleBox.Text = "";
            FolderBox.Text = task?.ProjectFolder ?? (Directory.Exists(cfg.Folder ?? "") ? cfg.Folder : App.Config.ChatFolder) ?? "";
            foreach (RadioButton c in PriorityChips.Children) c.IsChecked = c.Tag == null;
            WhenBox.SelectedIndex = 0;
            DateBox.SelectedDate = DateTime.Today;
            TimeBox.Text = DateTime.Now.AddHours(1).ToString("HH:00", CultureInfo.InvariantCulture);
            RepeatBox.SelectedIndex = 0;
            Advanced.IsExpanded = false;
            FillProviders(Providers.IsChat(cfg.Provider) ? cfg.Provider : "claude");
            HubWorktree.IsChecked = cfg.Worktree;
            var draft = restore ?? (prompt == null ? (task == null ? unsaved : null) ?? Drafts.Get(task?.Id) : null);
            draftJobId = draft?.JobId;
            prefilled = draft == null ? PromptBox.Text : null;
            if (draft != null) ApplyDraft(draft);
            ShowProblem(null);
            opened = JsonSerializer.Serialize(CaptureDraft());
            if (task == null && (restore != null || prompt != null)) kept = null;   // it didn't open with the draft
            OpenWhere();   // always This PC to begin with
            UpdateRoute();
            UpdateLaunch();
            Visibility = Visibility.Visible;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsOpen) return;
                PromptBox.Focus();
                PromptBox.CaretIndex = PromptBox.Text.Length;
            }), DispatcherPriority.Input);
        }

        // Dismissed (Esc, Cancel, a click outside): what was typed is kept as the draft for next time. A sheet left as it
        // opened (an existing task's prompt, untouched) or emptied clears its draft.
        public void Close() => Close(keepDraft: true);

        void Close(bool keepDraft)
        {
            if (!IsOpen) return;
            if (keepDraft)
            {
                var d = CaptureDraft();
                if (prefilled != null && d.Prompt == prefilled && string.IsNullOrWhiteSpace(d.Title)) d.Prompt = "";
                KeepDraft(d);   // OthersTaskSheet.cs
            }
            else if (forTask == null) unsaved = null;   // done with it
            BeginAnimation(OpacityProperty, null);
            Visibility = Visibility.Collapsed;
            var target = previousFocus;
            previousFocus = null;
            // Only to something still on screen: not a button inside the task rail or sidebar that has since slid shut.
            FocusRestore.Restore(target, Window.GetWindow(this));
        }

        // ---------------- drafts ----------------
        NewTaskDraft CaptureDraft() => new NewTaskDraft
        {
            Prompt = PromptBox.Text ?? "", Title = TitleBox.Text ?? "", Folder = FolderBox.Text ?? "",
            Priority = PriorityChips.Children.OfType<RadioButton>().FirstOrDefault(c => c.IsChecked == true)?.Tag as string,
            Launch = LaunchCheck.IsChecked == true, OwnWorktree = ownWorktree,
            SkipRestore = archive != null && RestoreCheck.IsChecked != true,
            Provider = provider, Model = PickedModel(),
            Effort = (EffortBox.SelectedItem as ComboBoxItem)?.Tag as string,
            Permission = (PermissionBox.SelectedItem as ComboBoxItem)?.Tag as string,
            Later = WhenBox.SelectedIndex == 1, Day = DateBox.SelectedDate, Time = TimeBox.Text,
            Repeat = (RepeatBox.SelectedItem as ComboBoxItem)?.Tag as string,
            Advanced = Advanced.IsExpanded, WaitsOn = waitsOn.Count > 0 ? waitsOn.ToList() : null, ForTaskId = forTask?.Id, JobId = draftJobId
        };

        void ApplyDraft(NewTaskDraft d)
        {
            PromptBox.Text = d.Prompt ?? "";
            if (archive != null && d.SkipRestore) RestoreCheck.IsChecked = false;
            if (forTask == null)
            {
                TitleBox.Text = d.Title ?? "";
                if (!string.IsNullOrWhiteSpace(d.Folder)) FolderBox.Text = d.Folder;
                foreach (RadioButton c in PriorityChips.Children) c.IsChecked = (string)c.Tag == d.Priority;
                LaunchCheck.IsChecked = d.Launch;
                waitsOn = d.WaitsOn?.ToList() ?? new();
            }
            ownWorktree = d.OwnWorktree;
            if (d.Provider != null && Providers.Get(d.Provider)?.Availability() == null)
            {
                FillProviders(d.Provider);
                var model = ModelBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == d.Model);
                if (model != null) ModelBox.SelectedItem = model;
                else if (!string.IsNullOrWhiteSpace(d.Model)) ModelBox.Text = d.Model;
                else ModelBox.SelectedIndex = 0;
                EffortBox.SelectedItem = EffortBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == d.Effort) ?? EffortBox.Items[0];
                if (PermissionBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == d.Permission) is ComboBoxItem perm) PermissionBox.SelectedItem = perm;
            }
            WhenBox.SelectedIndex = d.Later ? 1 : 0;
            if (d.Day is DateTime day) DateBox.SelectedDate = day < DateTime.Today ? DateTime.Today : day;
            if (!string.IsNullOrWhiteSpace(d.Time)) TimeBox.Text = d.Time;
            if (RepeatBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == d.Repeat) is ComboBoxItem rep) RepeatBox.SelectedItem = rep;
            Advanced.IsExpanded = d.Advanced;
        }

        // ---------------- framework, model, effort, permissions ----------------
        void FillProviders(string pick)
        {
            ProviderChips.Children.Clear();
            var firstReady = Providers.All.FirstOrDefault(p => p.Availability() == null)?.Id;
            if (Providers.Get(pick)?.Availability() != null && firstReady != null) pick = firstReady;
            foreach (var p in Providers.All)
            {
                var problem = p.Availability();
                var chip = Chip("Provider", p.Name + (problem != null ? " (not installed)" : ""), p.Id, p.Id == pick, problem ?? p.MenuName);
                chip.IsEnabled = problem == null;
                chip.Checked += (s, e) => { if (s is RadioButton b && b.Tag is string id) PickProvider(id); };
                ProviderChips.Children.Add(chip);
            }
            PickProvider(pick);
        }

        void PickProvider(string id)
        {
            provider = id;
            var p = Providers.Or(id);
            var saved = App.Config.Tasks.For(p.Id);

            ModelBox.Items.Clear();
            ModelBox.Items.Add(new ComboBoxItem { Content = "Default", Tag = null });
            foreach (var m in p.QuickModels.Prepend(p.FixedDefaultModel).Where(m => !string.IsNullOrEmpty(m)).Distinct())
                ModelBox.Items.Add(new ComboBoxItem { Content = m, Tag = m });
            var savedModel = ModelBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == saved.Model);
            if (savedModel != null) ModelBox.SelectedItem = savedModel;
            else if (!string.IsNullOrWhiteSpace(saved.Model)) ModelBox.Text = saved.Model;
            else ModelBox.SelectedIndex = 0;
            if (id == "opencode") _ = AddOpenCodeModels();

            EffortBox.Items.Clear();
            EffortBox.Items.Add(new ComboBoxItem { Content = "Default", Tag = null });
            foreach (var e in p.Efforts) EffortBox.Items.Add(new ComboBoxItem { Content = e, Tag = e });
            EffortBox.SelectedItem = EffortBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == saved.Effort) ?? EffortBox.Items[0];
            EffortPanel.Visibility = p.Efforts.Length > 0 ? Visibility.Visible : Visibility.Hidden;

            PermissionBox.Items.Clear();
            foreach (var (pid, label, _) in p.Permissions) PermissionBox.Items.Add(new ComboBoxItem { Content = label, Tag = pid });
            var want = p.SavedPermission(saved.Permission);
            PermissionBox.SelectedItem = PermissionBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == want);
        }

        // OpenCode's own list, once it has answered. What you picked or typed meanwhile stays.
        async Task AddOpenCodeModels()
        {
            var models = await OpenCodeProvider.Models();
            if (provider != "opencode") return;
            var have = ModelBox.Items.Cast<ComboBoxItem>().Select(i => (string)i.Tag).ToHashSet();
            foreach (var m in models.Where(m => !have.Contains(m))) ModelBox.Items.Add(new ComboBoxItem { Content = m, Tag = m });
        }

        string PickedModel()
        {
            if (ModelBox.SelectedItem is ComboBoxItem i && (string)i.Content == ModelBox.Text) return i.Tag as string;
            var typed = (ModelBox.Text ?? "").Trim();
            return typed == "" || typed == "Default" ? null : typed;
        }

        // ---------------- prompt routing ----------------
        void PromptBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            PromptHint.Visibility = PromptBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateRoute();
        }

        void TitleBox_TextChanged(object sender, TextChangedEventArgs e) =>
            TitleHint.Visibility = TitleBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        // A prompt that names an open task ("Continue AGE-012 …") is offered to that task instead of a new one.
        void UpdateRoute()
        {
            if (!ready) return;
            TaskItem found = null;
            if (forTask == null && !OnHub) SkreetStore.Try(s => found = s.TaskNamedIn(PromptBox.Text));
            if (found?.Id != routed?.Id) RouteCheck.IsChecked = true;
            routed = found;
            RouteNote.Visibility = found != null ? Visibility.Visible : Visibility.Collapsed;
            if (found != null) RouteText.Text = $"Add this to {found.Key} · {found.Title} (starts another agent on it)";
            UpdateLaunch();
        }

        bool Routing => routed != null && RouteCheck.IsChecked == true;

        void Route_Changed(object sender, RoutedEventArgs e) => UpdateLaunch();
        void Launch_Changed(object sender, RoutedEventArgs e) => UpdateLaunch();
        void Restore_Changed(object sender, RoutedEventArgs e)
        {
            if (!ready) return;
            if (RestoreCheck.IsChecked == true) ProjectCheck.IsChecked = false;
            UpdateWorktree();
        }
        void When_Changed(object sender, SelectionChangedEventArgs e) => UpdateLaunch();

        void UpdateLaunch()
        {
            if (!ready) return;
            bool launch = LaunchCheck.IsChecked == true || forTask != null || Routing;
            LaunchPanel.Visibility = launch ? Visibility.Visible : Visibility.Collapsed;
            bool later = WhenBox.SelectedIndex == 1;
            LaterDate.Visibility = LaterTime.Visibility = RepeatPanel.Visibility = later ? Visibility.Visible : Visibility.Collapsed;
            DetailsRow.IsEnabled = PriorityRow.IsEnabled = WaitsRow.IsEnabled = !Routing;
            UpdateWaits();
            UpdateWorktree();   // NewTaskWorktree.cs
            if (UpdateHub()) return;
            SubmitBtn.Content = forTask != null || Routing ? (later ? "Schedule agent" : "Start agent")
                              : !launch ? "Create task" : later ? "Create and schedule" : "Create and launch";
        }

        // ---------------- submit ----------------
        void Submit_Click(object sender, RoutedEventArgs e) => Submit();

        void Submit()
        {
            if (OnHub) { SubmitToHub(); return; }
            var prompt = (PromptBox.Text ?? "").Trim();
            if (prompt == "") { ShowProblem("Write what the task is about."); PromptBox.Focus(); return; }
            var target = forTask ?? (Routing ? routed : null);
            var folder = target?.ProjectFolder ?? (FolderBox.Text ?? "").Trim().Trim('"');
            if (!Directory.Exists(folder)) { ShowProblem("Pick a project folder that exists."); FolderBox.Focus(); return; }
            bool launch = LaunchCheck.IsChecked == true || target != null;
            if (MissingWorktree(target) is string gone) { ShowProblem(gone); return; }
            if (launch && !KnowsWorktree()) { ShowProblem("Still checking whether that folder can have a worktree. Try again in a moment."); return; }
            if (!launch) KnowsWorktree();   // for its first agent, later
            DateTime? start = null;
            if (launch && WhenBox.SelectedIndex == 1)
            {
                if (DateBox.SelectedDate is not DateTime day ||
                    !TimeSpan.TryParseExact((TimeBox.Text ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var time) || time >= TimeSpan.FromDays(1))
                { ShowProblem("Give a start day and a time like 14:30."); TimeBox.Focus(); return; }
                var local = DateTime.SpecifyKind(day.Date + time, DateTimeKind.Local);
                var repeat = (RepeatBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
                if (local < DateTime.Now.AddMinutes(-1) && repeat == "none") { ShowProblem("That time has already passed."); TimeBox.Focus(); return; }
                start = local.ToUniversalTime();
            }
            if (launch && Providers.Get(provider)?.Availability() is string missing) { ShowProblem(missing); return; }
            if (forHub && target == null) TitleBox.Text = Util.OneLine(TitleBox.Text ?? "", int.MaxValue);   // looked at as the hub would have got it (MayKeep)
            if (!SecretWarning.MaySend(PromptBox) || target == null && !SecretWarning.MaySend(TitleBox)) return;
            // Also when the hub was picked for a moment: what counts is what the sheet shows now. And a list that can't be read isn't an empty one.
            List<long> waits;
            try { waits = target == null ? WaitsHere(orThrow: true) : null; }
            catch (InvalidOperationException ex) { ShowProblem("SkreetOs couldn't read the tasks this one waits on, so nothing was created. Try again. " + ex.Message); return; }
            // Asked here, not when its turn comes in the queue: by then the sheet is gone.
            bool anyway = false;
            if (launch && start == null && WaitingProblem(target, waits) is string waiting && !(anyway = WaitingWarning.Ask(Window.GetWindow(this), waiting))) return;

            var request = new NewTaskRequest
            {
                Prompt = prompt, Folder = folder, TaskId = target?.Id,
                Title = target == null && TitleBox.Text.Trim() != "" ? TitleBox.Text.Trim() : null,
                Priority = PriorityChips.Children.OfType<RadioButton>().FirstOrDefault(c => c.IsChecked == true)?.Tag as string,
                Launch = launch, Provider = provider, Model = PickedModel(),
                Effort = (EffortBox.SelectedItem as ComboBoxItem)?.Tag as string,
                Permission = (PermissionBox.SelectedItem as ComboBoxItem)?.Tag as string,
                StartUtc = start, Repeat = start != null ? (RepeatBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "none" : "none",
                Worktree = launch && WorktreeCheck.IsChecked == true && target?.Worktree == null,
                WorktreeLater = !launch && WorktreeCheck.IsChecked == true,
                UseProjectFolder = forTask != null && ProjectCheck.IsChecked == true,
                RestoreArchive = RestoreCheck.IsChecked == true ? archive?.Path : null,
                WaitsOn = waits, StartWaiting = anyway
            };
            if (forTask == null) App.Config.Tasks.LaunchNow = LaunchCheck.IsChecked == true;
            if (Submitted == null) return;
            // Queued: the sheet closes now and the rail shows the launch. The draft is held until it succeeds.
            if (Submitted(request, ForHere(CaptureDraft(), titled: target == null))) Close(keepDraft: false);
        }

        public void ShowProblem(string text)
        {
            Problem.Text = text ?? "";
            Problem.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
            KeysHint.Visibility = text == null ? Visibility.Visible : Visibility.Collapsed;
        }

        void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Project folder for this task" };
            if (Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
            if (dialog.ShowDialog(Window.GetWindow(this)) == true) FolderBox.Text = dialog.FolderName;
        }

        void Cancel_Click(object sender, RoutedEventArgs e) => Close();
        void Scrim_MouseDown(object sender, MouseButtonEventArgs e) => Close();

        void Card_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Submit(); }
            else if (e.Key == Key.Escape && !DateBoxOpen) { e.Handled = true; Close(); }
        }

        bool DateBoxOpen => waitsPopup != null || DateBox.IsDropDownOpen || ModelBox.IsDropDownOpen || EffortBox.IsDropDownOpen || PermissionBox.IsDropDownOpen || WhenBox.IsDropDownOpen || RepeatBox.IsDropDownOpen;
    }
}
