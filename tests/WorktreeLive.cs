// Safe worktrees in the real MainWindow, shown off-screen with a made-up database and git repositories:
//   dotnet run --project tests -- --worktrees [--live <folder for pictures>]
// Never reads or writes your settings, database or chats, and starts no agent.
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkreetOs;

static class WorktreeLive
{
    const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Worktrees in the window: " + message);
    }

    public static void Run(string pictures = null)
    {
        Exception failed = null;
        var thread = new Thread(() => { try { Go(pictures); } catch (Exception ex) { failed = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failed != null) throw new InvalidOperationException("The window's worktree checks failed", failed);
    }

    static void Wait(double seconds)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(frame);
    }

    static void Until(Func<bool> done, string what)
    {
        for (int i = 0; !done(); i++) { Check(i < 400, "waited in vain: " + what); Wait(0.05); }
    }

    static IEnumerable<DependencyObject> Inside(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            yield return c;
            foreach (var x in Inside(c)) yield return x;
        }
    }

    // Of something that was made but isn't shown.
    static IEnumerable<Button> LogicalButtons(DependencyObject d) =>
        LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>().SelectMany(c => LogicalButtons(c).Concat(c is Button b ? new[] { b } : Array.Empty<Button>()));

    static void Go(string pictures)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var scratch = new ScratchFolder();
        AppConfig.FilePath = Path.Combine(scratch.Path, "config.json");
        Git.WorktreeRoot = Path.Combine(scratch.Path, "trees");
        WorktreeArchive.Root = Path.Combine(scratch.Path, "archives");
        App.Snapshot = true;   // no saved panes, schedules, tray or database
        App.Config = AppConfig.Load();
        foreach (var source in Scanner.Sources) App.Config.For(source.Id).Enabled = false;   // your own chats and plan usage aren't read
        var repo = TaskWorktreeTests.MakeRepo(Path.Combine(scratch.Path, "repo"));
        var second = TaskWorktreeTests.MakeRepo(Path.Combine(scratch.Path, "second"));
        var empty = TaskWorktreeTests.MakeRepo(Path.Combine(scratch.Path, "no-commits"), commit: false);
        var plain = Directory.CreateDirectory(Path.Combine(scratch.Path, "plain")).FullName;
        App.Config.Tasks.Folder = repo;
        var faults = new List<string>();
        var app = CatLive.MakeApp();
        app.DispatcherUnhandledException += (_, e) => { faults.Add(e.Exception.ToString()); e.Handled = true; };
        Themes.Current.Apply(new AppearanceSettings(), save: false);
        SkreetStore.Open(Path.Combine(scratch.Path, "skreetos.db"));
        var store = SkreetStore.Shared ?? throw new InvalidOperationException("the made-up database didn't open");
        var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, Width = 1400, Height = 900, ShowActivated = false, ShowInTaskbar = false };
        w.Show();

        object Field(string name) => typeof(MainWindow).GetField(name, Hidden).GetValue(w);
        object Call(string name, params object[] with)
        {
            var method = typeof(MainWindow).GetMethod(name, Hidden);
            return method.Invoke(w, with.Concat(method.GetParameters().Skip(with.Length).Select(p => p.DefaultValue)).ToArray());   // reflection doesn't fill in what may be left out
        }
        int Panes() => ((System.Collections.ICollection)Field("panes")).Count;
        T Named<T>(string name) where T : class => w.FindName(name) as T ?? throw new InvalidOperationException("no " + name);
        string Finish(Task<string> doing) { Until(() => doing.IsCompleted, "the orchestrator's action"); return doing.GetAwaiter().GetResult(); }
        TaskItem Titled(string title) => store.GetTask(store.ListTasks(false).Single(t => t.Title == title).Id);
        void Click(ButtonBase x) { if (x is CheckBox c) c.IsChecked = c.IsChecked != true; x.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
        void Shoot(string name)
        {
            if (pictures == null) return;
            Wait(0.35);
            var image = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render((Visual)w.Content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var f = File.Create(Path.Combine(pictures, name + ".png"));
            png.Save(f);
        }
        Wait(0.5);

        // ---------------- the orchestrator ----------------
        // Two at once. Filed for later: starting them would start real agents. The hub's tests start two (linux/tests).
        var (a, b) = (w.Execute(new(OrchestratorActions.CreateTask, Title: "Left one", Prompt: "Left")), w.Execute(new(OrchestratorActions.CreateTask, Title: "Right one", Prompt: "Right")));
        var said = Finish(a) + "\n" + Finish(b);
        var (left, right) = (Titled("Left one"), Titled("Right one"));
        Check(!said.Contains('✗') && said.Contains(left.Key) && said.Contains(right.Key) && left.Worktree != null && right.Worktree != null && left.Worktree != right.Worktree && left.Branch != right.Branch, "two tasks, each in its own worktree: " + said);
        said = Finish(w.Execute(new(OrchestratorActions.CreateTask, Title: "Shared", Prompt: "p", Worktree: false)));
        Check(said.StartsWith("✓") && said.Contains("shared") && Titled("Shared").Worktree == null, "the shared folder when asked for: " + said);
        App.Config.Tasks.Folder = plain;
        said = Finish(w.Execute(new(OrchestratorActions.CreateTask, Title: "Plain", Prompt: "p")));
        Check(said.StartsWith("✓") && Titled("Plain").Worktree == null, "a folder without git still works: " + said);
        App.Config.Tasks.Folder = plain;
        Check(Finish(w.Execute(new(OrchestratorActions.CreateTask, Title: "Never", Prompt: "p", Worktree: true))).StartsWith("✗ Not filed") && store.ListTasks(false).All(t => t.Title != "Never"), "insisting there files nothing");
        App.Config.Tasks.Folder = repo;

        // Finished: on the Review page.
        store.MoveTask(right.Id, TaskState.InProgress, byUser: false);
        store.MoveTask(right.Id, TaskState.Qa, byUser: false);
        File.WriteAllText(Path.Combine(right.Worktree, "a.txt"), "changed\n");
        Call("OpenReview", store.GetTask(right.Id));
        Until(() => ((List<TaskItem>)Field("reviewTasks")).Any(t => t.Id == right.Id) && Named<Panel>("ReviewTasks").Children.Count >= 2, "the finished task on the Review page");
        Shoot("review");
        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ChatTab");

        // ---------------- a chat's file link into the worktree, and a restart while a command runs there ----------------
        Directory.CreateDirectory(Path.Combine(right.Worktree, "made"));
        File.WriteAllLines(Path.Combine(right.Worktree, "made", "long.txt"), Enumerable.Range(1, 300).Select(i => "line " + i));
        Call("OpenReview", left);
        Until(() => Named<TextBlock>("ReviewTitle").Text.Contains("Left one") && !(bool)Field("reviewBusy"), "the other task on the Review page");
        typeof(MainWindow).GetField("discardArmed", Hidden).SetValue(w, DateTime.UtcNow);
        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ChatTab");
        var linked = LocalLink.Linked("made/long.txt:200", right.Worktree, out int line);
        Check(linked != null && Git.IsSameOrUnder(linked, right.Worktree) && line == 200, "the link finds the worktree's file: " + linked);
        w.OpenFileLink(linked, line, right.Worktree);
        Until(() => Named<TabControl>("Tabs").SelectedItem == Named<TabItem>("ReviewTab") && Named<TextBlock>("ReviewFileName").Text == "made/long.txt" && !(bool)Field("reviewBusy"), "the link's file on the Review page");
        Wait(0.3);
        Check(Named<TextBlock>("ReviewTitle").Text.Contains("Right one") && (DateTime)Field("discardArmed") == default, "on its own task, with Discard's first click forgotten");
        var scroll = Inside(Named<DependencyObject>("ReviewDiff")).OfType<ScrollViewer>().First();
        var shown = (scroll.VerticalOffset / scroll.ExtentHeight * 300, (scroll.VerticalOffset + scroll.ViewportHeight) / scroll.ExtentHeight * 300);
        Check(shown.Item1 > 5 && shown.Item1 < 200 && shown.Item2 > 200, $"at the line: {shown}");
        Shoot("review-link");

        Call("OpenTerminal", right.Worktree);
        var terminal = ((IEnumerable<TerminalSession>)Field("terminals")).Single();
        Check(terminal.Folder == right.Worktree, "a terminal in the worktree");
        typeof(App).GetField("window", Hidden).SetValue(app, w);
        // Only the question is asked here. Restart() itself would start another SkreetOs.
        bool MayRestart() => (bool)typeof(App).GetMethod("MayEndTerminals", Hidden).Invoke(app, new object[] { true });
        var shell = (PtySession)typeof(TerminalSession).GetField("pty", Hidden).GetValue(terminal);
        Until(() => (shell = (PtySession)typeof(TerminalSession).GetField("pty", Hidden).GetValue(terminal)) != null && terminal.Buffer.CursorX > 0, "the shell's prompt");
        Until(() => w.RunningInTerminals().Count == 0, "an idle shell");
        Check(MayRestart(), "an idle terminal doesn't hold a restart back");
        shell.Write("ping -n 60 127.0.0.1\r");
        Until(() => w.RunningInTerminals().Count == 1, "the command");
        foreach (var go in new[] { false, true })
        {
            string asked = null;
            var answer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.3) };
            answer.Tick += (_, _) =>
            {
                if (w.OwnedWindows.Cast<Window>().FirstOrDefault(d => d.Title == "Restart SkreetOs") is not Window d) return;
                answer.Stop();
                try
                {
                    asked = string.Join("\n", Inside(d).OfType<TextBlock>().Select(t => t.Text));
                    Click(Inside(d).OfType<Button>().Single(b => b.Content as string == (go ? "Restart anyway" : "Cancel")));
                }
                catch (Exception ex) { asked = ex.ToString(); }
                if (d.IsVisible) { asked += " (no answer taken)"; d.Close(); }   // never left open: the check would wait forever
            };
            answer.Start();
            Check(MayRestart() == go && asked != null && asked.Contains("ping", StringComparison.OrdinalIgnoreCase) && asked.Contains("in " + Path.GetFileName(right.Worktree)), $"the restart waits for your answer ({go}): {asked}");
            Check(w.RunningInTerminals().Count == 1, "asking ends nothing");
        }
        typeof(App).GetField("window", Hidden).SetValue(app, null);
        Call("CloseTerminal", terminal);
        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ChatTab");

        // ---------------- a worktree that's gone ----------------
        TaskWorktreeTests.Delete(left.Worktree);
        Call("RefreshTasks");
        int panes = Panes();
        foreach (var action in new OrchestratorAction[] { new(OrchestratorActions.LaunchAgent, left.Key, Prompt: "Go"), new(OrchestratorActions.Schedule, left.Key, When: DateTime.Now.AddHours(1).ToString("s")) })
        {
            said = Finish(w.Execute(action));
            Check(said.StartsWith("✗") && said.Contains("missing") && Panes() == panes && Titled("Left one").NextSchedule == null, action.Type + " is refused: " + said);
        }
        Check(w.Snapshot().Contains("worktree folder missing"), "the orchestrator is told");

        store.AddSchedule(left.Id, DateTime.UtcNow.AddMinutes(-1), "none", "claude", null, null, null);
        for (int i = 0; i < 2; i++)
        {
            App.Snapshot = false;   // for this one call: schedules don't run in a snapshot
            try { Call("RunDueSchedules"); } finally { App.Snapshot = true; }
            Check(Panes() == panes && Titled("Left one").Status == TaskState.Backlog && Titled("Left one").NextSchedule?.FireUtc > DateTime.UtcNow.AddMinutes(3), "a due schedule starts nothing, and is kept");
            store.Db.Exec("UPDATE schedules SET fire_at=? WHERE enabled=1 AND task_id=?", SqliteDb.Iso(DateTime.UtcNow.AddMinutes(-1)), left.Id);
        }
        store.CancelSchedules(left.Id);
        Check(store.OpenNeedsYou().Count(n => n.TaskId == left.Id) == 1, "with one card for you");

        // A project folder that's gone: refused, instead of a pane in some other project's folder.
        var moved = Directory.CreateDirectory(Path.Combine(scratch.Path, "moved")).FullName;
        var lost = store.CreateTask(store.ProjectFor(moved), "Moved away");
        Directory.Delete(moved);
        Call("RefreshTasks");
        said = Finish(w.Execute(new(OrchestratorActions.LaunchAgent, lost.Key, Prompt: "Go")));
        Check(said.StartsWith("✗") && said.Contains("doesn't exist") && Panes() == panes, "a project folder that's gone: " + said);

        // Its pane, back from the last run: it keeps the folder that's gone, and nothing goes out.
        var pane = (ChatPane)Call("AddPane", null, true);
        pane.ApplyState(new PaneState { Tool = "claude", Folder = left.Worktree, TaskId = left.Id, Name = left.Key });
        Check(pane.CurrentFolder == left.Worktree && pane.FolderProblem?.Contains("missing") == true, "a restored pane doesn't move to another folder: " + pane.CurrentFolder);
        said = Finish(w.Execute(new(OrchestratorActions.MessageAgent, left.Key, Text: "Go on")));
        Check(said.StartsWith("✗ Not sent") && !pane.Busy, "a message to it is refused: " + said);
        pane.ApplyState(new PaneState { Tool = "claude", Folder = repo, TaskId = left.Id, Name = left.Key });
        Check(pane.FolderProblem?.Contains("missing") == true, "also when the pane is in the project folder already");

        // ---------------- New task ----------------
        var sheet = Named<NewTaskSheet>("TaskSheet");
        T In<T>(string name) where T : class => sheet.FindName(name) as T ?? throw new InvalidOperationException("no " + name + " in the sheet");
        var (box, own, words) = (In<TextBox>("FolderBox"), In<CheckBox>("WorktreeCheck"), In<TextBlock>("WorktreeText"));
        bool Settled() => !words.Text.Contains("checking");
        void Folder(string folder) { box.Text = folder; Wait(0.5); Until(Settled, "the look at " + folder); }
        Call("OpenNewTask", null, null);
        Until(Settled, "the first look");
        In<CheckBox>("LaunchCheck").IsChecked = true;
        Folder(repo);
        Check(own.IsEnabled && own.IsChecked == true, "on for a git folder");
        Shoot("new-git");
        foreach (var (folder, why) in new[] { (plain, "isn't in a git repository"), (empty, "no commits"), (Path.Combine(scratch.Path, "nope"), "doesn't exist") })
        {
            Folder(folder);
            Check(!own.IsEnabled && own.IsChecked == false && words.Text.Contains(why), $"off and disabled, with the reason: {words.Text}");
        }
        Folder(plain);
        Shoot("new-plain");
        Folder(Path.Combine(repo, "app"));
        Check(own.IsEnabled && own.IsChecked == true, "on again for a project in a subfolder");
        Click(own);
        Folder(second);
        Check(own.IsEnabled && own.IsChecked == false, "what you picked wins in another git folder");
        Folder(plain);
        Folder(repo);
        Check(own.IsChecked == false, "also after a folder that can't have one");
        In<TextBox>("PromptBox").Text = "Keep this";
        sheet.Close();
        Call("OpenNewTask", null, null);
        Until(Settled, "the look when it's opened again");
        Wait(0.3);
        Check(own.IsChecked == false && In<TextBox>("PromptBox").Text == "Keep this", "and it's in the draft");
        In<TextBox>("PromptBox").Text = "";
        sheet.Close();
        Call("OpenNewTask", null, null);
        Until(Settled, "a fresh sheet's look");
        Wait(0.3);
        Check(own.IsChecked == true, "a new form starts from the folder again");
        sheet.Close();

        // Start an agent on the task whose worktree is gone: not without a choice.
        Call("OpenNewTask", Titled("Left one"), null);
        Wait(0.3);
        var jobs = ((TaskLaunchQueue)Field("launches")).Jobs.Count;
        Check(In<CheckBox>("ProjectCheck").IsVisible && In<CheckBox>("ProjectCheck").IsChecked == false && !own.IsEnabled && words.Text.Contains("missing"), "it says the worktree is missing: " + words.Text);
        In<TextBox>("PromptBox").Text = "Go on";
        Click(In<Button>("SubmitBtn"));
        Check(sheet.IsOpen && In<TextBlock>("Problem").Text.Contains("missing") && ((TaskLaunchQueue)Field("launches")).Jobs.Count == jobs && Panes() == panes + 1, "nothing is queued without a choice: " + In<TextBlock>("Problem").Text);
        Shoot("task-missing");
        In<TextBox>("PromptBox").Text = "";
        sheet.Close();

        Call("ChooseProjectFolder", Titled("Left one"));
        Check(Titled("Left one").Worktree == null && TaskRules.AgentFolder(Titled("Left one")) == left.ProjectFolder && pane.FolderProblem == null, "the menu's choice of the project folder");

        // The same with an archive: restoring it is offered, and ticked.
        var gone = Git.RemoveWorktree(repo, right.Worktree, right.Branch, right.BaseBranch, deleteBranch: false, label: right.Key);
        Check(gone.Archive != null, "archived: " + gone.Problem);
        Call("RefreshTasks");
        Call("OpenNewTask", Titled("Right one"), null);
        Wait(0.3);
        Check(In<CheckBox>("RestoreCheck").IsVisible && In<CheckBox>("RestoreCheck").IsChecked == true && In<CheckBox>("ProjectCheck").IsVisible, "the archive is offered");
        In<CheckBox>("ProjectCheck").IsChecked = true;
        Check(In<CheckBox>("RestoreCheck").IsChecked == false, "one or the other");
        In<CheckBox>("RestoreCheck").IsChecked = true;
        Check(In<CheckBox>("ProjectCheck").IsChecked == false, "and back");
        Shoot("task-archived");
        sheet.Close();

        // ---------------- a task that waits on another ----------------
        // Only what's refused or filed: an agent that really starts would be a real one. The hub's tests start pretend ones (linux/tests).
        var inPlain = store.ProjectFor(plain);
        var (first, firstKey) = store.CreateTask(inPlain, "Comes first");
        var (then, thenKey) = store.CreateTask(inPlain, "Comes then");
        store.SetPrompt(then, "The second part");
        said = Finish(w.Execute(new(OrchestratorActions.SetDependencies, thenKey, WaitsOn: new[] { firstKey })));
        Check(said == $"✓ {thenKey} depends on {firstKey}" && w.Snapshot().Contains($"waits on {firstKey} [Backlog]"), "set by the orchestrator, and in its snapshot: " + said);
        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("TasksTab");
        TextBlock Line() => Inside(Named<DependencyObject>("Board")).OfType<TextBlock>().FirstOrDefault(t => t.Text.StartsWith("Waits on"));
        void Moved(TaskState to) { Check(store.MoveTask(first, to, byUser: true), "moved to " + to); Call("RefreshTasks"); Wait(0.2); }
        Until(() => Line()?.Text == "Waits on " + firstKey, "the card's line");
        Shoot("waits");
        Moved(TaskState.Cancelled);
        Check(Line()?.Text == $"Waits on {firstKey} (cancelled) · needs attention", "cancelled: " + Line()?.Text);
        Shoot("waits-cancelled");
        Moved(TaskState.InProgress);
        Moved(TaskState.Resolved);
        Check(Line() == null, "resolved: the line is gone");
        Moved(TaskState.InProgress);
        Check(Line()?.Text == "Waits on " + firstKey, "reopened: it's back");

        var queue = (TaskLaunchQueue)Field("launches");
        (panes, jobs) = (Panes(), queue.Jobs.Count);
        said = Finish(w.Execute(new(OrchestratorActions.LaunchAgent, thenKey, Prompt: "Go")));
        Check(said == $"✗ Not started: {thenKey} still waits on {firstKey} (In progress)." && Panes() == panes && queue.Jobs.Count == jobs, "the orchestrator's launch is refused: " + said);

        // New task on that task asks, and Cancel leaves everything as it was.
        Call("OpenNewTask", store.GetTask(then), null);
        Wait(0.3);
        Check(!In<StackPanel>("WaitsRow").IsVisible, "for a task that's there already it's in the task's menu");
        In<CheckBox>("LaunchCheck").IsChecked = true;
        In<TextBox>("PromptBox").Text = "Go on";
        string warned = null;
        var cancels = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.3) };
        cancels.Tick += (_, _) =>
        {
            if (w.OwnedWindows.Cast<Window>().FirstOrDefault(d => d.Title == "Start anyway?") is not Window d) return;
            cancels.Stop();
            warned = string.Join("\n", Inside(d).OfType<TextBlock>().Select(t => t.Text));
            Click(Inside(d).OfType<Button>().Single(b => b.Content as string == "Cancel"));
            if (d.IsVisible) d.Close();   // never left open: the check would wait forever
        };
        if (Providers.Get("claude").Availability() == null)   // without the CLI the sheet says that first
        {
            cancels.Start();
            Click(In<Button>("SubmitBtn"));
            Check(warned?.Contains($"{thenKey} still waits on {firstKey} (In progress).") == true && sheet.IsOpen && queue.Jobs.Count == jobs && Panes() == panes, "asked, and Cancel starts nothing: " + warned);
        }
        else Console.WriteLine("  (the question in New task wasn't checked: Claude isn't installed)");
        In<TextBox>("PromptBox").Text = "";
        sheet.Close();

        // One that got into the queue all the same: the rail offers Start anyway in place of Retry.
        var stuck = queue.Enqueue(new NewTaskRequest { TaskId = then, Prompt = "Go", Folder = plain, Launch = true, Provider = "claude" });
        Until(() => stuck.State == LaunchState.Failed, "the queue's refusal");
        var row = (Border)Call("LaunchRow", stuck);
        Check(stuck.Waiting && Panes() == panes && Inside(row).Concat(LogicalButtons(row)).OfType<Button>().Any(b => b.Content as string == "Start anyway") && !LogicalButtons(row).Any(b => b.Content as string == "Retry"), "Start anyway in the rail");
        queue.Dismiss(stuck.Id);

        // The picker: under the card, and in New task.
        Popup Picker(string field) => (Popup)typeof(NewTaskSheet).GetField(field, Hidden).GetValue(sheet);
        Call("OpenNewTask", null, null);
        Folder(plain);
        In<CheckBox>("LaunchCheck").IsChecked = false;
        Check(In<StackPanel>("WaitsRow").IsVisible && In<TextBlock>("WaitsText").Text == "Nothing", "New task offers it");
        Click(In<Button>("WaitsBtn"));
        Wait(0.3);
        var list = Picker("waitsPopup");
        Check(list?.IsOpen == true, "the list opens");
        var ticks = Inside(list.Child).OfType<CheckBox>().ToList();
        Click(ticks.Single(c => (long)c.Tag == first));
        Check(In<TextBlock>("WaitsText").Text == firstKey, "what you ticked: " + In<TextBlock>("WaitsText").Text);
        Shoot("waits-new");
        list.IsOpen = false;
        Wait(0.2);
        Check(Picker("waitsPopup") == null && sheet.IsOpen, "closing the list leaves the sheet open");
        Folder(repo);
        Check(In<TextBlock>("WaitsText").Text == "Nothing", "another project's tasks don't count");
        Folder(plain);
        Check(In<TextBlock>("WaitsText").Text == firstKey, "and come back with the folder");
        (In<TextBox>("PromptBox").Text, In<TextBox>("TitleBox").Text) = ("Third", "Comes last");
        // The hub picked for a moment, and back.
        var where = typeof(NewTaskSheet).GetMethod("PickWhere", Hidden);
        where.Invoke(sheet, new object[] { "somewhere" });
        where.Invoke(sheet, new object[] { null });
        Check(In<TextBlock>("WaitsText").Text == firstKey, "still ticked after a look at the hub");
        // A list that can't be read isn't an empty one: nothing is filed without it.
        store.Db.Exec("ALTER TABLE task_dependencies RENAME TO away");
        Click(In<Button>("SubmitBtn"));
        store.Db.Exec("ALTER TABLE away RENAME TO task_dependencies");
        Check(sheet.IsOpen && In<TextBlock>("Problem").Text.Contains("nothing was created") && !store.ListTasks(false).Any(t => t.Title == "Comes last"), "not filed while its list can't be read: " + In<TextBlock>("Problem").Text);
        Click(In<Button>("SubmitBtn"));
        Until(() => store.ListTasks(false).Any(t => t.Title == "Comes last"), "the task to be filed");
        Check(Titled("Comes last").WaitsOn.Single().Id == first, "filed with what it waits on");

        Call("RefreshTasks");
        Wait(0.2);
        sheet.Close();
        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("TasksTab");
        Border Shown() => Inside(Named<DependencyObject>("Board")).OfType<Border>().FirstOrDefault(c => c.ContextMenu != null && Inside(c).OfType<TextBlock>().Any(t => t.Text == "Comes last"));
        Until(() => Shown() != null, "its card on the board");
        Call("PickDependencies", Titled("Comes last"), Shown());
        Until(() => (bool)Field("pickingWaits"), "the list under the card");
        var open = PresentationSource.CurrentSources.Cast<PresentationSource>().Select(s => s.RootVisual).Where(v => v != null).SelectMany(v => Inside(v)).OfType<CheckBox>().Where(c => c.Tag is long).ToList();
        Check(open.Count >= 2 && open.Single(c => (long)c.Tag == first).IsChecked == true, "with what's picked now");
        Click(open.Single(c => (long)c.Tag == then));
        Check(Titled("Comes last").WaitsOn.Count == 2, "each tick is saved at once");
        DependencyObject up = open[0];
        while (up is not Popup) up = LogicalTreeHelper.GetParent(up) ?? throw new InvalidOperationException("the list isn't in a popup");
        var under = (UIElement)((Popup)up).PlacementTarget;
        Call("RefreshTasks");
        Wait(0.3);
        Check(((Popup)up).IsOpen && PresentationSource.FromVisual(under) != null, "a refresh doesn't take the card away from under it");
        Click(open.Single(c => (long)c.Tag == then));
        Click(open.Single(c => (long)c.Tag == first));
        Check(Titled("Comes last").WaitsOn.Count == 0, "also taking one off");
        ((Popup)up).IsOpen = false;
        Until(() => !(bool)Field("pickingWaits"), "the list to close");
        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ChatTab");

        // Restored while a pane is still in the project folder: that one doesn't go on there.
        pane.ApplyState(new PaneState { Tool = "claude", Folder = repo, TaskId = right.Id, Name = right.Key });
        Check(pane.FolderProblem?.Contains("missing") == true, "missing");
        Check(WorktreeArchive.RestoreTask(store, Titled("Right one"), gone.Archive).Ok, "restored");
        Check(pane.FolderProblem?.Contains("own worktree") == true, "a pane left in the project folder: " + pane.FolderProblem);

        // Filed without an agent: its first one gets the worktree, here for a schedule.
        Call("OpenNewTask", null, null);
        In<CheckBox>("LaunchCheck").IsChecked = false;
        Folder(repo);
        (In<TextBox>("PromptBox").Text, In<TextBox>("TitleBox").Text) = ("For later", "For later");
        Click(In<Button>("SubmitBtn"));
        Until(() => store.ListTasks(false).Any(t => t.Title == "For later") && ((TaskLaunchQueue)Field("launches")).Jobs[^1].State == LaunchState.Done, "the task to be filed");
        Call("RefreshTasks");
        var later = Titled("For later");
        Check(later.Worktree == null && store.OwesWorktree(later.Id), "it's owed");
        said = Finish(w.Execute(new(OrchestratorActions.Schedule, later.Key, When: DateTime.Now.AddHours(1).ToString("s"))));
        Check(said.StartsWith("✓") && Titled("For later") is { Worktree: not null, NextSchedule: not null } && !store.OwesWorktree(later.Id), "scheduled in its own worktree: " + said);

        // Auto-clean looks again before each one, and nothing moves or starts meanwhile.
        store.CancelSchedules(later.Id);
        store.MoveTask(later.Id, TaskState.Resolved, byUser: true);
        var closed = store.GetTask(later.Id);
        Check(w.MayAutoClean(closed, closed) && !pane.TaskBusy(later.Id), "a closed one may go");
        typeof(MainWindow).GetField("cleaningTask", Hidden).SetValue(w, (long?)later.Id);
        Check(!w.MayAutoClean(closed, closed) && pane.TaskBusy(later.Id), "not while something else has it");
        typeof(MainWindow).GetField("cleaningTask", Hidden).SetValue(w, null);
        store.MoveTask(later.Id, TaskState.InProgress, byUser: true);
        Check(!w.MayAutoClean(closed, store.GetTask(later.Id)) && !w.MayAutoClean(closed, null), "not one you reopened");

        Check(File.ReadAllText(Path.Combine(repo, "a.txt")) == "one\n", "your checkout isn't touched");
        Check(faults.Count == 0, "nothing went wrong in the window" + string.Concat(faults.Take(3).Select(f => "\n" + f)));
        w.Close();
        store.Dispose();
    }
}
