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
        object Call(string name, params object[] with) => typeof(MainWindow).GetMethod(name, Hidden).Invoke(w, with);
        int Panes() => ((System.Collections.ICollection)Field("panes")).Count;
        T Named<T>(string name) where T : class => w.FindName(name) as T ?? throw new InvalidOperationException("no " + name);
        string Finish(Task<string> doing) { Until(() => doing.IsCompleted, "the orchestrator's action"); return doing.GetAwaiter().GetResult(); }
        TaskItem Titled(string title) => store.GetTask(store.ListTasks(false).Single(t => t.Title == title).Id);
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
        void Click(ButtonBase x) { if (x is CheckBox c) c.IsChecked = c.IsChecked != true; x.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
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

        Check(File.ReadAllText(Path.Combine(repo, "a.txt")) == "one\n", "your checkout isn't touched");
        Check(faults.Count == 0, "nothing went wrong in the window" + string.Concat(faults.Take(3).Select(f => "\n" + f)));
        w.Close();
        store.Dispose();
    }
}
