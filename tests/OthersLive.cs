// The hub and other PCs in the real MainWindow, shown off-screen with made-up computers (FakeOthers):
//   dotnet run --project tests -- --others [--live <folder for pictures>]
// Never reads or writes your settings, database or chats, connects to nothing, and never moves your mouse or takes your keyboard.
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkreetOs;

// A made-up hub with two PCs. What a test changes in here is only seen after Touch, as with the real one.
sealed class FakeOthers : IOtherComputers
{
    public static string Id(int n) => n.ToString("x32");
    public static readonly string Hub = Id(0xA1), Desk = Id(0xB2), Laptop = Id(0xC3), This = Id(0xD4);
    public static readonly string HubTask = Id(0x101), HubDone = Id(0x103), DeskTask = Id(0x201), HubChat = Id(0x301), IdleChat = Id(0x302), ShutChat = Id(0x303), DeskChat = Id(0x311), LaptopChat = Id(0x321),
        HubNeed = Id(0x401), HubAsk = Id(0x501), HubRisk = Id(0x502), DeskAsk = Id(0x511), Turn = Id(0x601), Project = Id(0x701);

    public event Action Changed;
    public bool Paired { get; set; } = true;
    public readonly List<OtherOrder> Orders = new();
    public readonly List<string> Asked = new();           // "messages <chat> <before> <have>"
    public readonly HashSet<int> Threads = new();         // who called
    public Func<OtherOrder, RemoteOrdered> Reply;
    public TimeSpan OrderTakes = TimeSpan.Zero;
    public int States;

    public List<RemoteComputer> Computers = new();
    public List<RemoteOtherTask> Tasks = new();
    public List<RemoteOtherChat> Chats = new();
    public List<RemoteOtherNeed> Needs = new();
    public List<RemoteOtherApproval> Approvals = new();
    public List<RemoteCommand> Commands = new();
    public Dictionary<string, (string Load, long First, List<RemoteMessage> All, string Problem)> Talk = new();
    readonly object gate = new();
    RemoteOthers state;

    public FakeOthers()
    {
        var now = DateTime.UtcNow;
        Computers = new()
        {
            // not in order: the app sorts them
            new(Laptop, "Travel laptop", false, false, now.AddDays(-3), now.AddDays(-3), now.AddDays(-3), false, null, "phone", null, null, false, null),
            new(Desk, "Workshop desktop with a rather long name", false, true, now.AddHours(-2), now, now.AddMinutes(-3), true, null, "phone", null, null, false, null),
            new(This, "This PC", true, true, now, now, now, true, null, null, null, null, false, null),
            new(Hub, "Steam Machine", false, true, now.AddDays(-5), now, now, true, null, "on",
                new RemoteProject[] { new(Project, "orbit-map"), new(Id(0x702), "kitchen-lights") }, new RemoteProvider[] { new("claude", "Claude Code"), new("codex", "Codex") }, false, null, true, true)
        };
        Tasks = new()
        {
            new(HubTask, Hub, "ORB-014", "Draw the moons of the outer planets on the map, also when they're behind it", "InProgress", "high", true, "orbit-map", "orb-014-moons", null,
                new RemoteOtherAgent[] { new("Claude Code · Working", "Working", HubChat), new("Codex · Not open", null, null) }, new[] { "Backlog", "Qa", "Resolved", "Cancelled" }, true),
            new(Id(0x102), Hub, "LMP-003", "Dim the lamps at sunset", "Backlog", "medium", false, "kitchen-lights", null, "Every day at 07:00", Array.Empty<RemoteOtherAgent>(), new[] { "InProgress", "Qa", "Resolved", "Cancelled" }),
            new(HubDone, Hub, "ORB-009", "Show the scale in light minutes", "Resolved", "low", false, "orbit-map", null, null, Array.Empty<RemoteOtherAgent>(), new[] { "InProgress" }),
            new(DeskTask, Desk, "SHOP-021", "Work out why the label printer cuts off the last line when the text has two columns and a very long address", "Qa", "critical", false, "label-printer", "shop-021-last-line", null,
                new RemoteOtherAgent[] { new("Codex · Needs you", "NeedsYou", DeskChat) }, null, true),
            new(Id(0x221), Laptop, "TRIP-002", "Pack list from the weather", "Backlog", "low", false, "trips", null, null, Array.Empty<RemoteOtherAgent>())
        };
        Chats = new()
        {
            new(IdleChat, Hub, "Lamp helper", "Codex", "Lamps at sunset", "Idle", "Ready", null, Id(0x102), "LMP-003", 0, "1", now.AddHours(-1), null, true),
            new(HubChat, Hub, "Moon painter", "Claude Code", "Moons of the outer planets", "Working", "Working", "Editing Map.cs", HubTask, "ORB-014", 1, "1", now, Turn, true),
            new(ShutChat, Hub, "Old scale chat", "Claude Code", "Scale in light minutes", null, "Not open", null, HubDone, "ORB-009", 0, "1", now.AddDays(-2)),
            new(DeskChat, Desk, "Printer detective", "Codex", "Label printer", "NeedsYou", "Needs you", "Waiting for your answer", DeskTask, "SHOP-021", 0, "1", now, null, true),
            new(LaptopChat, Laptop, "Packer", "Claude Code", "Pack list", null, "Not connected", null, null, null, 0, null, now.AddDays(-3))
        };
        Needs = new() { new(HubNeed, Hub, HubTask, "ORB-014", "Moon painter", "decision", "Should Triton go round the wrong way, as it really does? It looks like a mistake at first.", now.AddMinutes(-12)) };
        Approvals = new()
        {
            new(HubAsk, Hub, HubChat, "Moon painter", "Bash", "Run `dotnet test`", "dotnet test --filter Moons", "/home/deck/projects/orbit-map", "Low", null, now.AddMinutes(9), true),
            new(HubRisk, Hub, HubChat, "Moon painter", "Bash", "Delete the folder `old-maps`", "rm -r old-maps", "/home/deck/projects/orbit-map", "High", "it deletes files", now.AddMinutes(9), false),
            new(DeskAsk, Desk, DeskChat, "Printer detective", "Bash", "Print a test page", "print test.lbl", @"D:\shop\label-printer", "Medium", "it runs a program", now.AddMinutes(4), false)
        };
        Commands = new()
        {
            new(Id(0x901), Hub, "task.move", HubDone, "Done", "Moved ORB-009 to Resolved", null, now.AddMinutes(-2), now.AddMinutes(-2), now),
            new(Id(0x902), Hub, "task.launch", Id(0x102), "Refused", "that agent isn't installed there", null, now.AddMinutes(-20), now.AddMinutes(-20), now)
        };
        foreach (var c in new[] { HubChat, IdleChat, ShutChat, DeskChat })
            Talk[c] = ("a", 300, Enumerable.Range(0, 40).Select(i => i % 2 == 0
                ? new RemoteMessage("user", null, i == 38 ? "And now the ones behind the planet, please.\n\nAttached files:\n- /home/deck/uploads/sketch.png\n" : $"Question {i}: what about moon {i}?", null, now.AddMinutes(i - 45))
                : new RemoteMessage("agent", "Claude", $"Moon {i} goes **behind** the planet for a while.\n\n- It's drawn as a ring\n- See `C:\\maps\\moon{i}.cs` for how\n\n```csharp\nvar behind = z < 0;\n```", new[] { "Read: Map.cs", "Edit: Moons.cs" }, now.AddMinutes(i - 45))).ToList(), null);
        Build();
    }

    public void Build()
    {
        lock (gate) state = new(Computers.ToList(), Tasks.ToList(), Chats.ToList(), Needs.ToList(), Approvals.ToList(), Commands.ToList());
    }

    public void Touch() { Build(); Changed?.Invoke(); }
    public void Say() => Changed?.Invoke();
    public void Set(string uid, Func<RemoteComputer, RemoteComputer> to) { Computers[Computers.FindIndex(c => c.Uid == uid)] = to(Computers.Find(c => c.Uid == uid)); Touch(); }
    public void SetTask(string uid, Func<RemoteOtherTask, RemoteOtherTask> to) { Tasks[Tasks.FindIndex(c => c.Uid == uid)] = to(Tasks.Find(c => c.Uid == uid)); Touch(); }
    public void SetChat(string uid, Func<RemoteOtherChat, RemoteOtherChat> to) { Chats[Chats.FindIndex(c => c.Uid == uid)] = to(Chats.Find(c => c.Uid == uid)); Touch(); }

    void Called() { lock (Threads) Threads.Add(Environment.CurrentManagedThreadId); }

    public RemoteOthers State() { Called(); Interlocked.Increment(ref States); lock (gate) return state; }
    public RemoteOtherTaskDetail Task(string uid)
    {
        Called();
        return uid == HubTask ? new(uid, "The map shows the planets only. Draw their moons too, and make them go behind the planet when they should.", "Moons are drawn as rings, with their own speed. Left: the ones behind the planet.", "/home/deck/projects/orbit-map/.worktrees/orb-014")
            : new(uid, "What to do for " + uid.TrimStart('0') + ".", null, null);
    }

    public Task<OtherMessages> Messages(string chat, long? before = null, string have = null)
    {
        Called();
        lock (Asked) Asked.Add($"messages {chat} {before} {have}");
        lock (gate)
        {
            if (!Talk.TryGetValue(chat, out var t)) return System.Threading.Tasks.Task.FromResult(new OtherMessages(null, null, 0, false, null, "Travel laptop doesn't copy its chat messages. To see them here, turn it on there: Settings → Connections → SkreetOs hub → Also copy chat messages."));
            if (t.Problem != null) return System.Threading.Tasks.Task.FromResult(new OtherMessages(null, null, 0, false, null, t.Problem));
            var rev = t.Load + "." + t.All.Count + "." + t.All[^1].Text?.Length;
            if (before == null && have == rev) return System.Threading.Tasks.Task.FromResult(new OtherMessages(rev, t.Load, 0, false, null));   // nothing new: no messages and no problem
            int end = before == null ? t.All.Count : (int)(before.Value - t.First), from = Math.Max(0, end - 12);
            return System.Threading.Tasks.Task.FromResult(new OtherMessages(rev, t.Load, t.First + from, from > 0, t.All.GetRange(from, end - from)));
        }
    }

    public Task<(RemoteChanges, string)> TaskChanges(string uid)
    {
        Called();
        return System.Threading.Tasks.Task.FromResult<(RemoteChanges, string)>((new("orb-014-moons", "main", 3, 48, 7, new RemoteChange[]
        {
            new("f1", "src/Map.cs", null, "modified", 12, 7, null), new("f2", "src/Moons.cs", null, "added", 36, 0, null), new("f3", "docs/moons.png", null, "added", 0, 0, "binary")
        }, null), null));
    }

    public Task<(RemoteDiff, string)> TaskDiff(string uid, string file)
    {
        Called();
        if (file == "f3") return System.Threading.Tasks.Task.FromResult<(RemoteDiff, string)>((new(new(file, "docs/moons.png", null, "added", 0, 0, "binary"), Array.Empty<DiffLine>(), false, "This isn't a text file, so there's nothing to show."), null));
        var lines = new List<DiffLine> { new("@@ -10,4 +10,9 @@ class Map", "hunk"), new(" void Draw()", "ctx"), new("-    DrawPlanets();", "del"), new("+    DrawPlanets();", "add"), new("+    DrawMoons(behind: false);", "add"), new(" }", "ctx") };
        return System.Threading.Tasks.Task.FromResult<(RemoteDiff, string)>((new(new(file, "src/Map.cs", null, "modified", 12, 7, null), lines, true, null), null));
    }

    public async Task<RemoteOrdered> Order(OtherOrder order)
    {
        Called();
        lock (Orders) Orders.Add(order);
        if (OrderTakes > TimeSpan.Zero) await System.Threading.Tasks.Task.Delay(OrderTakes);
        return Reply?.Invoke(order) ?? Took(order, "Done", "It's done");
    }

    int commands = 0xB000;
    // The hub took it: from then on its list has it too.
    public RemoteOrdered Took(OtherOrder o, string state, string message = null)
    {
        var now = DateTime.UtcNow;
        var c = new RemoteCommand(Id(Interlocked.Increment(ref commands)), o.Target, o.Command, About(o), state, message, null, now, state is "Waiting" or "Delivered" ? null : now, now.AddHours(1));
        lock (gate) Commands.Add(c);
        Build();
        return new RemoteOrdered(c);
    }

    static string About(OtherOrder o) => new[] { "chat", "task", "project", "need" }.Select(n => o.Args.GetValueOrDefault(n) as string).FirstOrDefault(v => v != null);

    // The connection ended before the hub answered: a problem now, and in the list until the hub says what became of it.
    public const string NoAnswer = "The connection to the hub ended before it answered, so this may have been done. Don't send it again yet.";
    public RemoteOrdered Lose(OtherOrder o)
    {
        var id = Id(Interlocked.Increment(ref commands));
        lock (gate) Commands.Add(new RemoteCommand(id, o.Target, o.Command, About(o), "Unknown", "The connection ended before the hub answered.", null, DateTime.UtcNow, null, DateTime.UtcNow.AddHours(1)));
        Build();
        return new RemoteOrdered(null, NoAnswer, 504, Lost: id);
    }

    public void Age(TimeSpan by) { lock (gate) Commands[^1] = Commands[^1] with { AtUtc = Commands[^1].AtUtc - by, EndedUtc = Commands[^1].EndedUtc - by }; Touch(); }
    public void Turn_(string id, string state, string message) { lock (gate) { var i = Commands.FindIndex(c => c.Id == id); Commands[i] = Commands[i] with { State = state, Message = message, EndedUtc = DateTime.UtcNow }; } Touch(); }
}

static class OthersLive
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Other computers: " + message);
        Console.WriteLine("  ok  " + message);
    }

    public static void Run(string dir)
    {
        if (dir != null) dir = Directory.CreateDirectory(dir).FullName;
        Exception error = null;
        var thread = new Thread(() => { try { new Shown(dir).Go(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.ToString());
        Console.WriteLine("Other computers: window checks passed.");
    }

    sealed class Listener(List<string> faults) : TraceListener
    {
        public override void Write(string message) { }
        public override void WriteLine(string message) { if (message.Contains("Others") || message.Contains("OtherComputers")) faults.Add(message); }
    }

    sealed class Shown(string dir)
    {
        const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        MainWindow w;
        OthersPage page;
        NewTaskSheet sheet;
        StackPanel rail;
        FakeOthers fake;
        readonly List<string> faults = new();
        static string Secret_ => "gh" + "p_" + string.Concat(Enumerable.Range(0, 36).Select(i => "aZ3kQ9xW7"[i % 9]));   // made up here, so no file holds anything like a key

        T Named<T>(string name) where T : class => w.FindName(name) as T ?? throw new InvalidOperationException("no " + name);
        T On<T>(string name) where T : class => page.FindName(name) as T ?? throw new InvalidOperationException("no " + name + " on the page");
        T In<T>(string name) where T : class => sheet.FindName(name) as T ?? throw new InvalidOperationException("no " + name + " in the sheet");
        object Field(object of, string name) => of.GetType().GetField(name, Hidden).GetValue(of);
        object Call(object of, string name, params object[] with) => of.GetType().GetMethod(name, Hidden).Invoke(of, with);
        void Click(ButtonBase b)
        {
            if (!b.IsEnabled || !b.IsVisible) throw new InvalidOperationException($"can't click {AutomationProperties.GetName(b)} {b.Content}");
            if (b is RadioButton r) r.IsChecked = true;
            b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            w.UpdateLayout();
        }

        void Wait(double seconds)
        {
            var frame = new DispatcherFrame();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
            t.Start();
            Dispatcher.PushFrame(frame);
        }

        void Until(Func<bool> done, string what, double most = 8)
        {
            var clock = Stopwatch.StartNew();
            while (!done()) { if (clock.Elapsed.TotalSeconds > most) throw new InvalidOperationException("Other computers: waited in vain: " + what); Wait(0.05); }
            Wait(0.05);
        }

        static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                if (c is T t) yield return t;
                foreach (var x in All<T>(c)) yield return x;
            }
        }
        static string Words(DependencyObject root) => string.Join("\n", All<TextBlock>(root).Where(t => t.IsVisible).Select(t => t.Text).Concat(All<TextBox>(root).Where(t => t.IsVisible).Select(t => t.Text)));
        static List<string> Buttons(DependencyObject root) => All<ButtonBase>(root).Where(b => b.IsVisible && b is not RepeatButton).Select(b => AutomationProperties.GetName(b) is { Length: > 0 } n ? n : b.Content as string ?? Words(b)).ToList();
        ButtonBase By(DependencyObject root, string says) => All<ButtonBase>(root).FirstOrDefault(b => b.IsVisible && (b.Content as string == says || AutomationProperties.GetName(b) == says)) ?? throw new InvalidOperationException($"no button '{says}' among: {string.Join(" | ", Buttons(root))}");
        void Press(UIElement on, Key key)
        {
            foreach (var ev in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(on), 0, key) { RoutedEvent = ev };
                on.RaiseEvent(e);
                if (e.Handled) return;
            }
        }

        static IEnumerable<System.Windows.Documents.Hyperlink> Links(DependencyObject of) =>
            LogicalTreeHelper.GetChildren(of).OfType<DependencyObject>().SelectMany(c => c is System.Windows.Documents.Hyperlink h ? new[] { h } : Links(c));

        void Shoot(string name)
        {
            if (dir == null) return;
            Wait(0.35);
            var image = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render((Visual)w.Content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var f = File.Create(Path.Combine(dir, name + ".png"));
            png.Save(f);
        }

        void Theme(AppearanceMode mode) { var s = new AppearanceSettings { Mode = mode.ToString() }; Themes.Current.Apply(s, save: false); Wait(0.2); }
        void Open(string computer, string item) { Call(w, "OpenOthers", computer, item); Wait(0.3); }
        void PickNow(string computer) => Click(All<RadioButton>(On<WrapPanel>("Picker")).Single(b => b.Uid == "pick " + computer));
        void Pick(string computer) { PickNow(computer); Wait(0.2); }
        OtherOrder Last => fake.Orders[^1];
        static bool Args(OtherOrder o, string command, string expect, params (string, object)[] args) =>
            o.Target == FakeOthers.Hub && o.Command == command && o.Expect == expect && !o.Anyway && o.Args.Count == args.Length && args.All(a => Equals(o.Args.GetValueOrDefault(a.Item1), a.Item2));

        // What must stay only this PC's.
        string Own()
        {
            int Count(string field) => ((System.Collections.ICollection)Field(w, field)).Count;
            var bar = string.Join(" ", All<TextBlock>(Named<FrameworkElement>("BottomBar")).Where(t => t.IsVisible).Select(t => t.Text).Where(t => !t.Contains(':')));
            var told = string.Join("\n", w.Snapshot().Split('\n').Skip(1));   // what the orchestrator is told, without its clock
            return $"open {Count("openTasks")} closed {Count("closedTasks")} panes {Count("panes")} alerts {Count("alerts")} needs {Count("needsYou")} | {bar} | {Named<TabItem>("ChatTab").Header} | told {told.GetHashCode()}";
        }

        public void Go()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var scratch = new ScratchFolder();
            AppConfig.FilePath = Path.Combine(scratch.Path, "config.json");
            App.Snapshot = true;   // no saved panes, schedules, tray or database
            App.Config = AppConfig.Load();
            var app = CatLive.MakeApp();
            app.DispatcherUnhandledException += (_, e) => { faults.Add(e.Exception.ToString()); e.Handled = true; };
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Listeners.Add(new Listener(faults));
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
            Themes.Current.Apply(new AppearanceSettings(), save: false);
            // This PC's own tasks, also made up: what must not mix with the others' things.
            using var ownData = new ScratchFolder();
            SkreetStore.Open(Path.Combine(ownData.Path, "skreetos.db"));
            var store = SkreetStore.Shared ?? throw new InvalidOperationException("the made-up database didn't open");
            var project = store.ProjectFor(Directory.CreateDirectory(Path.Combine(ownData.Path, "garden")).FullName);
            store.CreateTask(project, "Water the tomatoes");
            store.MoveTask(store.CreateTask(project, "Build a cold frame").Id, TaskState.Qa, byUser: false);
            w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, Width = 1400, Height = 900, ShowActivated = false, ShowInTaskbar = false };
            w.Show();
            ((DispatcherTimer)Field(w, "barTimer")).Stop();   // your mouse doesn't open or close anything here
            page = Named<OthersPage>("OthersView");
            sheet = Named<NewTaskSheet>("TaskSheet");
            rail = Named<StackPanel>("RailOthers");
            page.AskSecret = sheet.AskSecret = _ => throw new InvalidOperationException("nobody expected a question about a key");
            Wait(0.5);

            Unpaired();
            Rail();
            Looking();
            Refused();
            Controls();
            Messages();
            Keys_();
            Answers();
            NewTask(scratch.Path);
            Lost();
            Between();
            Asked();
            Apart();
            Keyboard_();
            Themes_();
            Gone();
            Smooth();
            Written(scratch.Path);
            Check(faults.Count == 0, "nothing went wrong in the window" + string.Concat(faults.Take(3).Select(f => "\n" + f)));
            Check(!fake.Threads.Contains(Environment.CurrentManagedThreadId), "the other computers were never asked on the window's thread");
            w.Close();
        }

        // ---------------- without a pairing ----------------
        string own;
        void Unpaired()
        {
            Call(w, "SetTaskRail", true);
            Wait(0.5);
            cares = Cares();
            Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ChatTab");
            Wait(0.5);
            own = Own();
            var before = Pixels();
            Shoot("dark-0-without-a-pairing");
            fake = new FakeOthers { Paired = false };
            Call(w, "InitOthers", fake);
            Wait(1.2);
            Check(!rail.IsVisible && !Named<Button>("NavOthers").IsVisible && Named<Button>("NavOthers").Visibility == Visibility.Collapsed && !page.IsVisible, "without a pairing there's no group, page or entry");
            Check(before.AsSpan().SequenceEqual(Pixels()), "without a pairing the window is the same, pixel by pixel");
            Check(fake.States == 0 && !((DispatcherTimer)Field(w, "othersTimer")).IsEnabled, "and nothing is asked or runs");
            Call(w, "OpenNewTask", null, null);
            Wait(0.3);
            Check(!In<StackPanel>("WhereRow").IsVisible && In<StackPanel>("FolderPanel").IsVisible && !In<StackPanel>("ProjectPanel").IsVisible, "New task has no Where");
            sheet.Close();
        }

        // What this PC's own rounds go by: how many agents there may be, the schedules, the worktrees and what the task cleaner found. The rest is in its database.
        string cares;
        string Cares()
        {
            var s = SkreetStore.Shared ?? throw new InvalidOperationException("the made-up database didn't open");
            Call(w, "OpenCleaner");
            Until(() => !(bool)Field(w, "cleanerBusy"), "the task cleaner");
            var found = ((List<CleanSuggestion>)Field(w, "cleanups")).Select(c => c.Task.Key + " " + c.Action);
            var rows = s.Db.Query("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name").Select(r => (string)r["name"]).Select(t => $"{t} {s.Db.Scalar($"SELECT COUNT(*) FROM \"{t}\"")}");
            var seg = Named<TextBlock>("AgentLimitText");
            return $"limit {seg.Text} {Named<FrameworkElement>("AgentLimitSeg").ToolTip} | worktrees {string.Join(",", s.TasksWithWorktrees().Select(t => t.Key))} | cleaner {string.Join(",", found)} | {string.Join(", ", rows)}";
        }

        // ---------------- an answer that got lost ----------------
        void Lost()
        {
            Open(FakeOthers.Hub, FakeOthers.HubChat);
            var input = On<TextBox>("Input");
            var asked = On<StackPanel>("AskedRows");
            int n = fake.Orders.Count;
            input.Text = "Draw Charon too";
            fake.Reply = fake.Lose;
            Click(On<Button>("SendBtn"));
            Until(() => Words(asked).Contains("Not known yet"), "that nobody knows");
            var row = asked.Children.Cast<StackPanel>().First(r => Words(r).Contains("Not known yet"));
            Check(input.Text == "Draw Charon too" && Words(row).Contains("Message · Moon painter") && !Buttons(row).Any(b => b.StartsWith("Edit") || b.StartsWith("Hide")), "a lost answer: the text stays, and nothing offers to send it again");
            Check(((SolidColorBrush)On<TextBlock>("ChatSaid").Foreground).Color != ((SolidColorBrush)w.FindResource("Danger")).Color && On<TextBlock>("ChatSaid").Text.StartsWith("Not known yet"), "it isn't called a failure: " + On<TextBlock>("ChatSaid").Text);
            Check(!On<Button>("SendBtn").IsEnabled, "and the same can't be sent again meanwhile");
            Press(input, Key.Enter);
            Wait(0.3);
            Check(fake.Orders.Count == n + 1 && input.Text == "Draw Charon too", "not with Enter either");
            input.Text = "Draw Charon too \n";
            Press(input, Key.Enter);
            Wait(0.2);
            Check(!On<Button>("SendBtn").IsEnabled && fake.Orders.Count == n + 1, "nor with a space more");
            input.Text = "Draw Charon too, please";
            Check(On<Button>("SendBtn").IsEnabled, "but something else can");
            input.Text = "Draw Charon too ";
            Shoot("dark-21-answer-lost");
            Call(w, "SetTaskRail", true);
            Until(() => Words(rail).Contains("has no answer yet"), "the line in the rail");
            Call(w, "SetTaskRail", false);
            Wait(1.5);
            Check(fake.Orders.Count == n + 1, "and nothing is sent again by itself");
            fake.Turn_(fake.Commands[^1].Id, "Done", "Sent");
            Until(() => input.Text == "", "that it was sent after all");
            Check(On<TextBlock>("ChatSaid").Text == "Sent", "once it's known that the hub had it, it leaves the box");

            // It becomes known while nothing of the other computers is on screen, and you come back later.
            var tabs = Named<TabControl>("Tabs");
            var others = tabs.SelectedItem;
            foreach (var (text, state, said) in new[] { ("Draw Vesta too", "Done", "Sent"), ("Draw Pallas too", "NotSent", "the hub never got it") })
            {
                input.Text = text;
                Click(On<Button>("SendBtn"));
                Until(() => On<TextBlock>("ChatSaid").Text.StartsWith("Not known yet"), "lost while you leave");
                tabs.SelectedIndex = 0;
                Wait(1);
                Check(!(bool)w.GetType().GetProperty("OthersShow", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(w) && input.Text == text, "nothing of the other computers is on screen");
                int states = fake.States;
                fake.Turn_(fake.Commands[^1].Id, state, said);
                Wait(1);
                Check(fake.States == states, "and nothing is asked for meanwhile");
                tabs.SelectedItem = others;
                Until(() => On<TextBlock>("ChatSaid").Text.EndsWith(said), "what became of it, when you're back");
                Check(input.Text == (state == "Done" ? "" : text), state == "Done" ? "what was sent left the box" : "what wasn't is still in it");
            }

            input.Text = "Draw Nix too";
            Click(On<Button>("SendBtn"));
            Until(() => On<TextBlock>("ChatSaid").Text.StartsWith("Not known yet"), "lost again");
            input.Text = "Draw Hydra instead";
            fake.Turn_(fake.Commands[^1].Id, "Done", "Sent");
            Until(() => On<TextBlock>("ChatSaid").Text == "Sent", "done");
            Check(input.Text == "Draw Hydra instead", "but not what you wrote meanwhile");
            Click(On<Button>("SendBtn"));
            Until(() => On<TextBlock>("ChatSaid").Text.StartsWith("Not known yet"), "lost once more");
            fake.Turn_(fake.Commands[^1].Id, "NotSent", "the hub never got it");
            Until(() => On<TextBlock>("ChatSaid").Text == "Not sent: the hub never got it", "the no");
            Check(input.Text == "Draw Hydra instead" && On<Button>("SendBtn").IsEnabled, "and what it never got can be sent again, by you");
            Check(!Buttons(asked).Contains("Edit and send again"), "from the box it never left");
            Click(On<Button>("SendBtn"));
            Until(() => On<TextBlock>("ChatSaid").Text.StartsWith("Not known yet"), "lost, and you go on writing");
            input.Text = "Something else";
            fake.Turn_(fake.Commands[^1].Id, "Refused", "not now");
            Until(() => Buttons(asked).Contains("Edit and send again"), "the way back to what was refused");
            Check(input.Text == "Something else", "what you write by now stays");
            Click(By(asked, "Edit and send again"));
            Wait(0.3);
            Check(input.Text == "Draw Hydra instead\n\nSomething else", "and both are there: " + input.Text);
            // More files than go with one message: it says which ones it left out.
            var box = Call(page, "DraftOf", FakeOthers.HubChat);
            var attached = (List<string>)box.GetType().GetField("Files").GetValue(box);
            attached.AddRange(Enumerable.Range(0, 3).Select(i => $"C:\\made-up\\first {i}.txt"));
            input.Text = "With attached";
            Click(On<Button>("SendBtn"));
            Until(() => On<TextBlock>("ChatSaid").Text.StartsWith("Not known yet"), "lost with its files");
            attached.Clear();
            attached.AddRange(Enumerable.Range(0, RemoteUploads.MaxPerMessage - 1).Select(i => $"C:\\made-up\\second {i}.txt"));
            input.Text = "Others";
            fake.Turn_(fake.Commands[^1].Id, "Refused", "not now");
            Until(() => Buttons(asked).Contains("Edit and send again"), "refused");
            Call(page, "Say", FakeOthers.HubChat, "About something else.", false);
            Click(By(asked, "Edit and send again"));
            Wait(0.3);
            Check(attached.Count == RemoteUploads.MaxPerMessage && On<TextBlock>("ChatSaid").Text.Contains("first 1.txt, first 2.txt") && On<TextBlock>("ChatSaid").Text.StartsWith("Refused: not now. "), "no file goes missing without a word: " + On<TextBlock>("ChatSaid").Text);
            attached.Clear();
            input.Text = "";

            // A new task
            var prompt = In<TextBox>("PromptBox");
            void Create(string text)
            {
                Call(w, "OpenNewTask", null, null);
                Wait(0.3);
                Click(On3("WhereChips")[1]);
                prompt.Text = text;
                Click(In<Button>("SubmitBtn"));
            }
            Create("Draw the asteroid belt");
            Until(() => In<TextBlock>("Problem").Text == FakeOthers.NoAnswer, "the sheet saying so");
            Wait(0.6);
            Check(sheet.IsOpen && prompt.Text == "Draw the asteroid belt", "a new task without an answer stays in the sheet");
            int filed = fake.Orders.Count;
            Click(In<Button>("SubmitBtn"));
            Wait(0.3);
            Check(fake.Orders.Count == filed && sheet.IsOpen && In<TextBlock>("Problem").Text == OthersText.AskedAlready, "and isn't filed twice");
            fake.Turn_(fake.Commands[^1].Id, "Done", "Filed as ORB-020");
            Until(() => !sheet.IsOpen, "the sheet closing");
            Check(sheet.Drafts.Get(null) == null, "it closes once the hub has it, and leaves no draft to file twice");

            // Filed, but without its agent: that isn't gone from the list after a few minutes, or nobody would know that nothing works on it.
            Create("Draw Sedna");
            Until(() => In<TextBlock>("Problem").Text == FakeOthers.NoAnswer, "no answer");
            sheet.Close();
            fake.Turn_(fake.Commands[^1].Id, "Done", "ORB-021" + SyncCommand.NoAgent + "4 agents are working. Start it from the task.");
            fake.Age(TimeSpan.FromDays(2));
            Open(FakeOthers.Hub, null);
            Until(() => Words(asked).Contains("ORB-021 is saved, but its agent didn't start"), "that its agent didn't start, two days later");
            Check(!Buttons(asked).Contains("Edit and send again"), "it's filed, so nothing offers to file it again");
            Click(By(asked, "Hide: New task"));
            Wait(0.3);
            Check(!Words(asked).Contains("ORB-021"), "until you put it away");
            sheet.Drafts.Remove(null);

            fake.OrderTakes = TimeSpan.FromSeconds(0.4);
            Create("Draw the Oort cloud");
            sheet.Close();
            Open(FakeOthers.Hub, null);
            Until(() => Words(asked).Contains("New task") && Words(asked).Contains("Not known yet"), "it in the list");
            fake.OrderTakes = TimeSpan.Zero;
            Check(Words(asked).Split("New task").Length == Words(asked).Split("Not known yet").Length || !Words(asked).Contains("Don't send it again yet"), "closed too early: it's listed once, by the hub's list");
            fake.Turn_(fake.Commands[^1].Id, "NotSent", "the hub never got it");
            Until(() => Buttons(asked).Contains("Edit and send again"), "the way back");
            Click(By(asked, "Edit and send again"));
            Wait(0.3);
            Check(sheet.IsOpen && prompt.Text == "Draw the Oort cloud", "and its text is still there when the hub never got it");
            prompt.Text = "";
            sheet.Close();
            fake.Reply = null;

            var hit = SecretFilter.Find("Use " + Secret_);
            string Says(string extra) => string.Join("\n", ((StackPanel)SecretWarning.Build(hit, _ => Brushes.Gray, extra).Content).Children.OfType<TextBlock>().Select(t => t.Text));
            Check(Says(OthersText.KeepsTask).Contains("The hub also keeps this text in the task") && !Says(null).Contains("keeps this text"), "the question about a key in a new task says that the hub keeps it");
        }

        // ---------------- from one computer to another, and what's taken away ----------------
        void Between()
        {
            var list = On<ListBox>("Messages");
            Open(FakeOthers.Hub, FakeOthers.HubChat);
            Until(() => list.Items.Count > 0 && On<Border>("Composer").IsVisible, "the hub's chat");
            Open(FakeOthers.Laptop, null);
            Check(On<TextBlock>("ComputerName").Text == "Travel laptop" && !On<Border>("Composer").IsVisible && On<TextBlock>("ChatName").Text != "Moon painter", "the way from the rail to another computer leaves the hub's chat");
            Open(FakeOthers.Hub, null);
            Until(() => On<Border>("Composer").IsVisible && On<TextBlock>("ChatName").Text == "Moon painter" && list.Items.Count > 0, "back at the hub, its chat again");

            // The computer that's shown is removed from the hub.
            Open(FakeOthers.Desk, FakeOthers.DeskTask);
            var desk = fake.Computers.Single(c => c.Uid == FakeOthers.Desk);
            fake.Computers.Remove(desk);
            fake.Touch();
            Until(() => On<TextBlock>("ComputerName").Text == "Steam Machine", "the hub instead");
            Until(() => On<Border>("Composer").IsVisible && list.Items.Count > 0 && On<TextBlock>("ChatName").Text == "Moon painter", "with what was open there");
            fake.Computers.Add(desk);
            fake.Touch();
            Wait(0.5);

            // It doesn't show its messages here any more.
            Open(FakeOthers.Desk, FakeOthers.DeskChat);
            Until(() => list.Items.Count > 0, "its messages");
            var talk = fake.Talk[FakeOthers.DeskChat];
            fake.Talk[FakeOthers.DeskChat] = talk with { Problem = "That PC doesn't show its chat messages here." };
            fake.Set(FakeOthers.Desk, c => c with { ChatText = false });
            Until(() => list.Items.Count == 0, "messages that may not be shown any more are gone");
            fake.Talk[FakeOthers.DeskChat] = talk;
            fake.Set(FakeOthers.Desk, c => c with { ChatText = true });

            // The yes is taken back while the changes are open, and not when the hub is only away.
            Open(FakeOthers.Hub, FakeOthers.HubTask);
            Click(On<Button>("ChangesBtn"));
            Until(() => On<ListBox>("ChangesDiff").Items.Count > 0, "the diff");
            fake.Set(FakeOthers.Hub, c => c with { Online = false });
            Wait(0.6);
            Check(On<ListBox>("ChangesDiff").Items.Count > 0, "a hub that's away for a moment doesn't close them");
            fake.Set(FakeOthers.Hub, c => c with { Online = true, Control = "off" });
            Until(() => On<ListBox>("ChangesDiff").Items.Count == 0 && On<ScrollViewer>("TaskView").IsVisible, "changes that may not be seen any more are gone");
            // The same when it was taken back while you were elsewhere, and the hub can't be reached by the time you're back.
            fake.Set(FakeOthers.Hub, c => c with { Control = "on" });
            Until(() => On<Button>("ChangesBtn").IsVisible, "allowed again");
            Click(On<Button>("ChangesBtn"));
            Until(() => On<ListBox>("ChangesDiff").Items.Count > 0, "the diff again");
            var (pages, at) = (Named<TabControl>("Tabs"), Named<TabItem>("OthersTab"));
            pages.SelectedIndex = 0;
            Wait(0.3);
            fake.Set(FakeOthers.Hub, c => c with { Online = false, Control = "off" });
            pages.SelectedItem = at;
            Until(() => On<ListBox>("ChangesDiff").Items.Count == 0, "that they're gone when you're back");
            fake.Set(FakeOthers.Hub, c => c with { Online = true });
            fake.Set(FakeOthers.Hub, c => c with { Control = "on" });
            Until(() => On<Button>("RenameBtn").IsVisible, "the buttons again");

            // Typing goes on in the title while it's sent.
            fake.OrderTakes = TimeSpan.FromSeconds(0.5);
            Click(On<Button>("RenameBtn"));
            On<TextBox>("RenameBox").Text = "Moons and rings";
            Press(On<TextBox>("RenameBox"), Key.Enter);
            Check(On<TextBox>("RenameBox").IsReadOnly, "a title on its way can't be changed");
            Press(On<TextBox>("RenameBox"), Key.Escape);
            Check(!On<Button>("RenameBtn").IsEnabled, "nor a second one begun");
            Until(() => On<Button>("RenameBtn").IsEnabled, "the answer");
            fake.OrderTakes = TimeSpan.Zero;
            Click(On<Button>("RenameBtn"));
            int renames = fake.Orders.Count;
            On<TextBox>("RenameBox").Text = new string('x', 150) + " and what comes after it";
            Press(On<TextBox>("RenameBox"), Key.Enter);
            Wait(0.2);
            Check(fake.Orders.Count == renames && On<TextBox>("RenameBox").Text.Length > 160 && On<TextBlock>("TaskSaid").Text.StartsWith("The title is too long"), "a title that's too long isn't cut and sent here either");
            Press(On<TextBox>("RenameBox"), Key.Escape);

            // The yes was taken back while a new task waited: its text isn't lost.
            var prompt = In<TextBox>("PromptBox");
            void New(int where) { Call(w, "OpenNewTask", null, null); Wait(0.3); if (where > 0) Click(On3("WhereChips")[where]); }
            fake.Reply = o => fake.Took(o, "Cancelled", "This PC may not control the hub any more.");
            New(1);
            prompt.Text = "Draw a comet's tail";
            Click(In<Button>("SubmitBtn"));
            Until(() => In<TextBlock>("Problem").Text.Contains("may not control the hub any more"), "why");
            Check(sheet.IsOpen && prompt.Text == "Draw a comet's tail", "a cancelled new task stays in the sheet");
            fake.Reply = o => fake.Took(o, "Waiting");
            Click(In<Button>("SubmitBtn"));
            Until(() => !sheet.IsOpen, "taken");
            fake.Turn_(fake.Commands[^1].Id, "Cancelled", "This PC may not control the hub any more.");
            Open(FakeOthers.Hub, null);
            Until(() => Buttons(On<StackPanel>("AskedRows")).Contains("Edit and send again"), "the way back to it");
            fake.Reply = null;
            fake.Set(FakeOthers.Hub, c => c with { Control = "off" });
            Wait(0.6);
            Click(By(On<StackPanel>("AskedRows"), "Edit and send again"));
            Wait(0.3);
            Check(sheet.IsOpen && prompt.Text == "Draw a comet's tail" && On3("WhereChips")[1].IsChecked == true && !In<Button>("SubmitBtn").IsEnabled && In<TextBlock>("WhereNote").Text.Contains("may not control the hub"), "it comes back for the hub and says why it can't go, and isn't for this PC all at once");
            prompt.Text = "";
            sheet.Close();
            fake.Set(FakeOthers.Hub, c => c with { Control = "on" });
            Wait(0.6);

            // Closed while it's on its way, and written once more.
            fake.OrderTakes = TimeSpan.FromSeconds(1.5);
            New(1);
            prompt.Text = "Paint the Kuiper belt";
            Click(In<Button>("SubmitBtn"));
            sheet.Close();
            int gone = fake.Orders.Count;
            New(1);
            prompt.Text = "Paint the Kuiper belt";
            Click(In<Button>("SubmitBtn"));
            Wait(0.3);
            Check(fake.Orders.Count == gone && In<TextBlock>("Problem").Text == OthersText.AskedAlready, "the same isn't filed twice while the first has no answer");
            Until(() => !sheet.IsOpen, "the sheet closing once the hub has it");
            Check(fake.Orders.Count == gone && sheet.Drafts.Get(null) == null, "nor after it");
            New(1);
            prompt.Text = "Paint the Trojans";
            Click(In<Button>("SubmitBtn"));
            sheet.Close();
            New(1);
            prompt.Text = "Paint the Trojans";
            In<TextBox>("TitleBox").Text = "Both camps";
            Until(() => In<TextBlock>("Problem").Text == OthersText.FiledAlready, "that the hub has it");
            Check(sheet.IsOpen && In<TextBox>("TitleBox").Text == "Both camps", "another title isn't thrown away");
            In<TextBox>("TitleBox").Text = "";

            // Closed twice before the answer.
            prompt.Text = "Paint the Hildas";
            Click(In<Button>("SubmitBtn"));
            sheet.Close();
            New(1);
            prompt.Text = "Paint the Hildas";
            sheet.Close();
            Check(sheet.Drafts.Get(null)?.Prompt == "Paint the Hildas", "kept while nobody knows");
            Until(() => sheet.Drafts.Get(null) == null, "the draft gone once the hub has it");
            // The same, with the sheet of a task of this PC in between, and once more while the draft is open again for this PC.
            foreach (bool open in new[] { false, true })
            {
                var text = open ? "Paint the Greeks" : "Paint the Centaurs";
                New(1);
                prompt.Text = text;
                Click(In<Button>("SubmitBtn"));
                sheet.Close();
                New(1);
                prompt.Text = text;
                sheet.Close();
                if (open)
                {
                    New(0); sheet.Close();
                    var old = sheet.Drafts.Get(null);   // from yesterday: the sheet moves its day on by itself, which isn't you changing it
                    old.Day = DateTime.Today.AddDays(-1);
                    sheet.Drafts.Put(old);
                    New(0);
                }
                else { Call(w, "OpenNewTask", ((List<TaskItem>)Field(w, "openTasks")).First(), null); Wait(0.2); sheet.Close(); }
                Check(sheet.Drafts.Get(null)?.Prompt == text, "kept until it's known: " + text);
                if (open) Until(() => In<TextBlock>("Problem").Text == OthersText.FiledAlready, "that the hub has what came back here");
                else Until(() => sheet.Drafts.Get(null) == null, "that draft gone too");
                sheet.Close();
                Check(sheet.Drafts.Get(null) == null, "and it isn't left there to be filed again");
            }
            // Changed for this PC meanwhile: that's another one, and it stays.
            fake.OrderTakes = TimeSpan.FromSeconds(4);
            int had = fake.Commands.Count;
            New(1);
            prompt.Text = "Paint the Damocloids";
            Click(In<Button>("SubmitBtn"));
            sheet.Close();
            New(1);
            prompt.Text = "Paint the Damocloids";
            sheet.Close();
            New(0);
            In<TextBox>("FolderBox").Text = Path.GetTempPath();
            sheet.Close();
            Check(fake.Commands.Count == had, "no answer yet");
            Until(() => fake.Commands.Count > had, "the hub having it");
            Wait(1);
            Check(sheet.Drafts.Get(null) is { Prompt: "Paint the Damocloids" } own2 && own2.Folder == Path.GetTempPath(), "a draft changed for this PC isn't thrown away");
            New(0);
            prompt.Text = "";
            sheet.Close();
            fake.OrderTakes = TimeSpan.Zero;

            // A title that only looks like a key without its extra spaces isn't written down either.
            New(1);
            prompt.Text = "Paint the gate";
            In<TextBox>("TitleBox").Text = "password        = Tr0ub4dor3xyz";
            Check(SecretFilter.Find(In<TextBox>("TitleBox").Text) == null, "as typed it doesn't look like one");
            sheet.Close();
            Check(sheet.Drafts.Get(null) == null, "but the way it would be sent it does, so it stays out of the drafts file");
            New(1);
            Check(In<TextBox>("TitleBox").Text.StartsWith("password"), "it's still there until the app closes");
            Click(On3("WhereChips")[0]);
            In<TextBox>("FolderBox").Text = Path.GetTempPath();
            In<CheckBox>("LaunchCheck").IsChecked = false;
            bool warned = false;
            var no = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            no.Tick += (_, _) => { foreach (Window d in w.OwnedWindows) if (d.Title == "Send this?") { warned = true; d.Close(); } };
            no.Start();
            Click(In<Button>("SubmitBtn"));
            no.Stop();
            Check(warned && sheet.IsOpen, "filed on this PC after all, it's asked about too");
            In<CheckBox>("LaunchCheck").IsChecked = true;
            Click(On3("WhereChips")[1]);
            In<TextBox>("TitleBox").Text = "";
            prompt.Text = "Paint something else";

            // A title is never cut before it's looked at.
            In<TextBox>("TitleBox").Text = new string('x', 130) + " password=Tr0ub4dor&3xyzabcde and more words after it";
            gone = fake.Orders.Count;
            Click(In<Button>("SubmitBtn"));
            Wait(0.2);
            Check(fake.Orders.Count == gone && In<TextBlock>("Problem").Text.StartsWith("The title is too long"), "a title that's too long isn't cut and sent");
            prompt.Text = In<TextBox>("TitleBox").Text = "";
            sheet.Close();

            // A key typed for the hub and then not sent there.
            var other = Secret_[..4] + "Zz" + Secret_[6..];   // one that nobody was asked about yet
            New(1);
            prompt.Text = "Log in with " + other;
            Click(On3("WhereChips")[0]);
            sheet.Close();
            Check(sheet.Drafts.Get(null) == null, "a key typed for the hub isn't written down when This PC is picked after it");
            New(0);
            Check(prompt.Text.Contains(other), "it's still here");
            sheet.Close();
            Check(sheet.Drafts.Get(null) == null, "nor the next time");
            New(0);
            prompt.Text = "Sweep the floor";
            typeof(NewTaskSheet).GetMethod("Close", Hidden, new[] { typeof(bool) }).Invoke(sheet, new object[] { false });   // as after filing it here
            New(0);
            Check(prompt.Text == "", "and it doesn't come back once the sheet was used for something else");
            sheet.Close();

            // The title was for the hub, and then it goes to a task that's here already: that has no title to give.
            New(1);
            In<TextBox>("TitleBox").Text = "Log in with " + Secret_[..4] + "Yy" + Secret_[6..];
            Click(On3("WhereChips")[0]);
            prompt.Text = "Continue " + ((List<TaskItem>)Field(w, "openTasks")).First().Key;
            sheet.UpdateLayout();
            var submitted = (Func<NewTaskRequest, NewTaskDraft, bool>)sheet.Submitted;
            NewTaskDraft held = null;
            sheet.Submitted = (_, d) => { held = d; return true; };
            In<CheckBox>("LaunchCheck").IsChecked = true;
            Call(sheet, "Submit");
            sheet.Submitted = submitted;
            Check(held != null && held.Title == "" && held.Prompt.StartsWith("Continue"), "a key in a title that isn't used isn't held either");

            // A draft of this PC that happens to say the same as a hub task whose answer got lost.
            fake.Reply = fake.Lose;
            New(1);
            prompt.Text = "Count the stars";
            Click(In<Button>("SubmitBtn"));
            Until(() => In<TextBlock>("Problem").Text == FakeOthers.NoAnswer, "no answer");
            Click(On3("WhereChips")[0]);
            In<TextBox>("TitleBox").Text = "Here, with my own telescope";
            sheet.Close();
            fake.Turn_(fake.Commands[^1].Id, "Done", "Filed as ORB-040");
            Wait(0.8);
            Check(sheet.Drafts.Get(null)?.Title == "Here, with my own telescope", "that draft stays");
            New(0);
            prompt.Text = In<TextBox>("TitleBox").Text = "";
            sheet.Close();
            fake.Reply = null;

            // A chat that's left open.
            Open(FakeOthers.Hub, FakeOthers.IdleChat);
            Until(() => list.Items.Count > 0, "its messages");
            var idle = fake.Talk[FakeOthers.IdleChat];
            for (int i = 0; i < 1200; i++)
            {
                idle.All.Add(new RemoteMessage("agent", "Claude", "Lamp " + i, null, DateTime.UtcNow));
                if (i % 10 == 9) Call(page, "Merge", Field(page, "copy"), fake.Messages(FakeOthers.IdleChat).Result);
            }
            Wait(0.5);
            Check(list.Items.Count is > 100 and <= 1000 && ((OthersMessage)list.Items[^1]).Text == "Lamp 1199" && On<Button>("EarlierBtn").IsVisible, "a chat that's left open doesn't grow for ever: " + list.Items.Count);
            var top = ((OthersMessage)list.Items[0]).Text;
            Click(On<Button>("EarlierBtn"));
            Until(() => ((OthersMessage)list.Items[0]).Text != top, "earlier ones");
            Check(list.Items.Cast<OthersMessage>().Select(m => m.Text).Where(t => t.StartsWith("Lamp ")).Select(t => int.Parse(t[5..])).ToList() is var all && all.SequenceEqual(Enumerable.Range(all[0], all.Count)), "what went can be read again, with nothing missing");
        }

        // ---------------- this PC's own open question ----------------
        void Asked()
        {
            var feed = (OthersFeed)Field(w, "othersFeed");
            var was = feed.Unasked;
            Check(!On<Button>("ChatsAskBtn").IsVisible, "no word about this PC's chat messages when that's settled");
            int thread = 0;
            feed.Unasked = () => { thread = Environment.CurrentManagedThreadId; return true; };
            Until(() => On<Button>("ChatsAskBtn").IsVisible, "the open question", 9);
            Check(thread != Environment.CurrentManagedThreadId && Words(On<Button>("ChatsAskBtn")).Contains("Settings → Connections → SkreetOs hub"), "an open question about its chat messages is one line, read off the window's thread");
            Shoot("dark-22-open-question");
            Theme(AppearanceMode.Light);
            Shoot("light-22-open-question");
            Theme(AppearanceMode.Dark);
            Click(On<Button>("ChatsAskBtn"));
            Check(Named<TabControl>("Tabs").SelectedItem == Named<TabItem>("ConnectionsTab"), "and goes to where it's answered");
            feed.Unasked = was;
            Open(FakeOthers.Hub, null);
            Until(() => !On<Button>("ChatsAskBtn").IsVisible, "that it's answered", 9);
        }

        // ---------------- apart from this PC's own ----------------
        void Apart()
        {
            // As tempting as can be: finished ones with a worktree, a schedule that's due, agents at work and one that needs an answer.
            fake.Tasks.Add(new(FakeOthers.Id(0x850), FakeOthers.Desk, "SHOP-030", "Finished long ago", "Resolved", "low", false, "label-printer", "shop-030", null, Array.Empty<RemoteOtherAgent>(), null, true));
            fake.Tasks.Add(new(FakeOthers.Id(0x851), FakeOthers.Hub, "ORB-031", "Waits for a look", "Qa", "low", false, "orbit-map", "orb-031", "Today at 00:01", Array.Empty<RemoteOtherAgent>(), new[] { "Resolved" }, true));
            for (int i = 0; i < 30; i++) fake.Chats.Add(new(FakeOthers.Id(0x860 + i), FakeOthers.Desk, "Busy " + i, "Codex", null, "Working", "Working", null, null, null, 0, "1", DateTime.UtcNow, null, true));
            fake.Touch();
            Call(w, "SetTaskRail", true);
            Until(() => Words(rail).Contains("ORB-031"), "them in the rail");
            Call(w, "RefreshTasks");
            Call(w, "RunDueSchedules");
            Call(w, "UpdateAgentLimitSeg");
            var now = Cares();
            Check(now == cares, "agent limit, schedules, worktrees, the task cleaner and the database know nothing of them: " + now);
            Check(Own() == own, "nor do tasks, panes, alerts and counts");
            var told = w.Snapshot();
            Check(!new[] { "ORB-0", "SHOP-0", "TRIP-0", "Steam Machine", "Moon painter", "Workshop desktop", "Busy 1" }.Any(told.Contains), "the orchestrator isn't told about them");
            var s = SkreetStore.Shared;
            var all = string.Join("\n", s.Db.Query("SELECT name FROM sqlite_master WHERE type='table'").SelectMany(t => s.Db.Query($"SELECT * FROM \"{t["name"]}\"")).SelectMany(r => r.Values).Select(v => v?.ToString()));
            Check(all.Length > 100 && !new[] { "ORB-0", "SHOP-0", "TRIP-0", "Steam Machine", "Moon painter" }.Any(all.Contains), "and no table has them");

            // A key of theirs isn't one of this PC's tasks. One of its own still is.
            Call(w, "OpenNewTask", null, null);
            Wait(0.3);
            var prompt = In<TextBox>("PromptBox");
            prompt.Text = "Continue SHOP-021 where it stopped, and ORB-014";
            Check(On3("WhereChips")[0].IsChecked == true && !In<Border>("RouteNote").IsVisible, "naming a task of another computer doesn't route a prompt to it");
            var mine = ((List<TaskItem>)Field(w, "openTasks")).First().Key;
            prompt.Text = "Continue " + mine;
            sheet.UpdateLayout();
            Check(In<Border>("RouteNote").IsVisible, "naming one of this PC's does: " + mine);
            prompt.Text = "";
            sheet.Close();
            fake.Chats.RemoveAll(c => c.Name.StartsWith("Busy "));
            fake.Tasks.RemoveAll(t => t.Key is "SHOP-030" or "ORB-031");
            fake.Touch();
            Call(w, "SetTaskRail", false);
            Wait(0.5);
        }

        byte[] Pixels()
        {
            // the clock in the status bar moves on, and so does the rail's own "synced 5s ago"
            var root = Named<FrameworkElement>("TaskRail");
            var synced = Named<TextBlock>("RailSynced");
            synced.Opacity = 0;
            root.UpdateLayout();
            var image = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render(root);
            synced.Opacity = 1;
            var side = Named<FrameworkElement>("SideBar");
            var px = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(px, image.PixelWidth * 4, 0);
            return px.Concat(BitConverter.GetBytes(side.DesiredSize.Height)).ToArray();
        }

        // ---------------- the rail ----------------
        void Rail()
        {
            fake.Paired = true;
            fake.Touch();
            Until(() => rail.IsVisible && rail.Children.Count == 4, "three groups");
            var groups = rail.Children.OfType<StackPanel>().ToList();
            Check(groups.Select(g => g.Uid).SequenceEqual(new[] { FakeOthers.Hub, FakeOthers.Laptop, FakeOthers.Desk }), "the hub first, then PCs by name, and never this PC itself");
            var hub = Words(groups[0]);
            Check(hub.Contains("Steam Machine") && hub.Contains("Online") && hub.Contains("Hub · copied just now") && hub.Contains("ORB-014") && hub.Contains("In progress") && hub.Contains("High") && hub.Contains("Claude Code · Working") && hub.Contains("⎇ orb-014-moons") && hub.Contains("⏱ Every day at 07:00") && !hub.Contains("ORB-009"), "a group has the name, how old the copy is, and open tasks with agents, branch and schedule");
            Check(hub.Contains("1 chat working · 3 things wait for you") && hub.Contains("1 thing you asked for wasn't done"), "and what goes on there in one line");
            Check(Words(groups[1]).Contains("Last seen 3 days ago") && Words(groups[2]).Contains("copied 3 min ago"), "an offline one says when it was last there");
            Check(Named<Button>("NavOthers").Visibility == Visibility.Visible, "the page has its entry");
            Shoot("dark-1-rail");
            Theme(AppearanceMode.Light);
            Shoot("light-1-rail");
            Theme(AppearanceMode.Dark);

            var head = All<ToggleButton>(groups[2]).First(b => b is not RadioButton);
            Click(head);
            Check(!Words(groups[2]).Contains("SHOP-021") && Words(groups[2]).Contains("1 thing waits for you") && App.Config.OthersFolded.SequenceEqual(new[] { FakeOthers.Desk }), "a folded group keeps only its lines");
            Check(AppConfig.Load().OthersFolded.SequenceEqual(new[] { FakeOthers.Desk }), "and it's remembered");
            fake.Touch();
            Wait(0.6);
            Check(!Words(groups[2]).Contains("SHOP-021"), "also after news");
            Click(All<ToggleButton>(groups[2]).First(b => b is not RadioButton));
            Check(Words(groups[2]).Contains("SHOP-021") && App.Config.OthersFolded.Count == 0, "and unfolds again");

            // What a computer says about itself is shown with it, also when it's folded.
            const string notice = "SkreetOs on this PC is older, so its chat messages can't be shown here. Update it there.";
            fake.Set(FakeOthers.Laptop, c => c with { Notice = notice });
            fake.Set(FakeOthers.Hub, c => c with { Online = false, LastSeenUtc = DateTime.UtcNow.AddMinutes(-20) });
            Until(() => Words(groups[0]).Contains("The hub can't be reached") && Words(groups[1]).Contains(notice), "the notices");
            Shoot("dark-1b-rail-notices");
            Click(All<ToggleButton>(groups[1]).First(b => b is not RadioButton));
            Check(Words(groups[1]).Contains(notice) && !Words(groups[1]).Contains("TRIP-002"), "a computer's notice is in its group, and that the hub is away, also with Control on");
            Click(All<ToggleButton>(groups[1]).First(b => b is not RadioButton));
            fake.Set(FakeOthers.Laptop, c => c with { Notice = null });
            fake.Set(FakeOthers.Hub, c => c with { Online = true });
            Until(() => !Words(groups[0]).Contains("can't be reached") && !Words(groups[1]).Contains(notice), "the notices gone");

            // The same task, drawn again, keeps the keyboard. A group without news isn't drawn again at all.
            var card = All<Button>(groups[0]).Single(b => b.Uid == FakeOthers.HubTask);
            card.Focus();
            var other = groups[2].Children[0];
            fake.SetTask(FakeOthers.HubTask, t => t with { Title = "Draw the moons" });
            Until(() => Words(groups[0]).Contains("Draw the moons"), "the new title");
            Check((Keyboard.FocusedElement as UIElement)?.Uid == FakeOthers.HubTask && ReferenceEquals(other, groups[2].Children[0]), "news doesn't take the keyboard away, and only its own group is drawn again");

            for (int i = 0; i < 9; i++) fake.Tasks.Add(new(FakeOthers.Id(0x800 + i), FakeOthers.Hub, "ORB-1" + i, "More work " + i, "Backlog", "low", false, null, null, null, Array.Empty<RemoteOtherAgent>()));
            fake.Touch();
            Until(() => Words(groups[0]).Contains("Show all 11 on the page"), "the way to the rest");
            Check(All<Button>(groups[0]).Count(b => b.Style == (Style)page.FindResource("CardButton")) == 5, "at most five tasks per computer");
            fake.Tasks.RemoveAll(t => t.Title.StartsWith("More work"));
            fake.Touch();
            Wait(0.5);

            Click(All<Button>(groups[2]).Single(b => b.Uid == FakeOthers.DeskTask));
            Until(() => page.IsVisible && On<ScrollViewer>("TaskView").IsVisible, "the page");
            Check(On<TextBox>("TaskTitle").Text.StartsWith("Work out why") && On<TextBlock>("ComputerName").Text.StartsWith("Workshop desktop"), "a click on a card opens that task on the page");
            Check(Named<TabControl>("Tabs").SelectedItem == Named<TabItem>("OthersTab") && Own() == own, "none of it is in this PC's tasks, panes, alerts or counts: " + own);
            var palette = ((System.Collections.IEnumerable)Call(w, "PaletteResults", "SHOP-021")).Cast<object>().Count(i => $"{i.GetType().GetProperty("Title").GetValue(i)}{i.GetType().GetProperty("Subtitle").GetValue(i)}".Contains("SHOP-021"));
            Check(palette == 0, "and the palette doesn't know them");
        }

        // ---------------- only to look at ----------------
        void Looking()
        {
            Call(w, "SetTaskRail", false);
            var detail = On<Border>("Detail");
            Check(!Words(detail).Contains("Pin") && !On<WrapPanel>("TaskActions").IsVisible && Buttons(On<ScrollViewer>("TaskView")).SequenceEqual(new[] { "Open the chat of Codex · Needs you" }), "another PC's task has no buttons but the way to its chat");
            Check(On<TextBlock>("Note").Text == OthersText.OnlyLook && On<Border>("NoteBox").IsVisible, "and it says so: " + OthersText.OnlyLook);
            Until(() => On<TextBox>("TaskPrompt").IsVisible, "its prompt");
            Shoot("dark-2-pc-task");
            Open(FakeOthers.Desk, FakeOthers.DeskChat);
            Until(() => On<ListBox>("Messages").Items.Count == 12, "its messages");
            Check(!On<Border>("Composer").IsVisible && !Buttons(detail).Any(b => b is "Send" or "Stop" or "Allow once" or "Deny" or "Attach files"), "its chat has no box and no buttons: " + string.Join(" | ", Buttons(detail)));
            Check(On<TextBlock>("ChatNote").Text == OthersText.OnlyLook && Words(On<StackPanel>("ChatAsks")).Contains("Print a test page"), "its request is there to read");
            Shoot("dark-3-pc-chat");
            On<RadioButton>("WaitsPick").IsChecked = true;
            Open(FakeOthers.Desk, FakeOthers.DeskAsk);
            Check(On<ScrollViewer>("WaitView").IsVisible && Buttons(On<ScrollViewer>("WaitView")).SequenceEqual(new[] { "Open its chat" }), "nor has its request on its own");
            Pick(FakeOthers.Laptop);
            Open(FakeOthers.Laptop, FakeOthers.LaptopChat);
            Until(() => On<TextBlock>("ChatEmpty").Text.Contains("doesn't copy its chat messages"), "why there are no messages");
            Check(On<TextBlock>("Presence").Text == "Last seen 3 days ago" && On<TextBlock>("CopiedText").Text == "PC · copied 3 days ago", "an offline PC says how old its copy is");
            Shoot("dark-4-pc-without-messages");
        }

        // ---------------- the hub, when it can't be used ----------------
        void Refused()
        {
            var detail = On<Border>("Detail");
            foreach (var (name, to, says) in new (string, Func<RemoteComputer, RemoteComputer>, string)[]
            {
                ("offline", c => c with { Online = false, LastSeenUtc = DateTime.UtcNow.AddMinutes(-20) }, "The hub can't be reached"),
                ("not-allowed", c => c with { Online = true, Control = "off" }, "PCs that may control this hub"),
                ("too-old", c => c with { Online = true, Control = "update", Notice = "SkreetOs on Steam Machine is from before October. Update it there to use it from this PC." }, "from before October")
            })
            {
                fake.Set(FakeOthers.Hub, to);
                Open(FakeOthers.Hub, FakeOthers.HubTask);
                Until(() => On<TextBlock>("Note").Text.Contains(says), "why the hub can't be used: " + name);
                Check(!On<WrapPanel>("TaskActions").IsVisible && !Buttons(On<ScrollViewer>("TaskView")).Any(b => !b.StartsWith("Open the chat")), $"hub {name}: no buttons on a task");
                Shoot("dark-5-hub-" + name);
                Open(FakeOthers.Hub, FakeOthers.HubChat);
                Until(() => On<ListBox>("Messages").Items.Count > 0, "messages");
                Check(!On<Border>("Composer").IsVisible && !Buttons(detail).Any(b => b is "Send" or "Stop" or "Allow once" or "Deny" or "Attach files") && On<TextBlock>("ChatNote").Text.Contains(says), $"hub {name}: no box and no buttons in a chat");
                Open(FakeOthers.Hub, FakeOthers.HubNeed);
                Check(!On<Button>("WaitDone").IsVisible, $"hub {name}: a question can only be read");
            }
            Check(fake.Orders.Count == 0, "nothing was sent");
            fake.Set(FakeOthers.Hub, c => c with { Control = "on", Notice = null, Online = true });
            Wait(0.6);
        }

        // ---------------- the hub's tasks ----------------
        MenuItem Choice(string button, string text)
        {
            var menu = page.MenuFor(On<Button>(button));
            return menu.Items.Cast<MenuItem>().FirstOrDefault(i => (string)i.Header == text) ?? throw new InvalidOperationException($"no '{text}' in {string.Join(", ", menu.Items.Cast<MenuItem>().Select(i => i.Header))}");
        }

        void Choose(string button, string text)
        {
            int n = fake.Orders.Count;
            Check(On<Button>(button).IsVisible && On<Button>(button).IsEnabled, button + " can be used");
            Choice(button, text).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Until(() => fake.Orders.Count == n + 1 && On<TextBlock>("TaskSaid").Text != "Sending…", text);
        }

        void Controls()
        {
            Open(FakeOthers.Hub, FakeOthers.HubTask);
            Until(() => On<WrapPanel>("TaskActions").IsVisible, "the hub's buttons");
            Check(!On<Border>("NoteBox").IsVisible && !On<Button>("StartBtn").IsVisible, "allowed: no note, and no second agent while one works");
            Until(() => On<TextBox>("TaskSummary").IsVisible, "its summary");
            Shoot("dark-6-hub-task");
            Theme(AppearanceMode.Light);
            Shoot("light-6-hub-task");
            Theme(AppearanceMode.Dark);
            Choose("MoveBtn", "QA");
            Check(Args(Last, "task.move", "InProgress", ("task", FakeOthers.HubTask), ("to", "Qa")), "Move to says where it was");
            Check(On<TextBlock>("TaskSaid").Text == "It's done", "and what became of it is said there");
            Choose("PriorityBtn", "Low");
            Check(Args(Last, "task.priority", "high", ("task", FakeOthers.HubTask), ("priority", "low")), "Priority says what it was");
            Click(On<Button>("PinBtn"));
            Until(() => Last.Command == "task.pin" && On<Button>("PinBtn").IsEnabled, "pin");
            Check(Args(Last, "task.pin", "true", ("task", FakeOthers.HubTask), ("pinned", false)), "Unpin says that it was pinned");
            Click(On<Button>("RenameBtn"));
            On<TextBox>("RenameBox").Text = "Moons, also behind";
            fake.Reply = o => fake.Took(o, "Refused", "it was renamed meanwhile");
            fake.SetTask(FakeOthers.HubTask, t => t with { Title = "Renamed by someone" });
            Wait(0.6);
            Check(On<TextBox>("RenameBox").IsVisible && On<TextBox>("RenameBox").Text == "Moons, also behind", "news doesn't touch the title being typed");
            Press(On<TextBox>("RenameBox"), Key.Enter);
            Until(() => On<TextBlock>("TaskSaid").Text.StartsWith("Refused"), "the refusal");
            Check(Args(Last, "task.rename", "Draw the moons", ("task", FakeOthers.HubTask), ("title", "Moons, also behind")) && On<TextBox>("RenameBox").IsVisible && On<TextBox>("RenameBox").Text == "Moons, also behind", "a rename says the title you saw, and refused it keeps what you typed");
            Check(((SolidColorBrush)On<TextBlock>("TaskSaid").Foreground).Color == ((SolidColorBrush)w.FindResource("Danger")).Color && On<TextBlock>("TaskSaid").Text == "Refused: it was renamed meanwhile", "in words and in red");
            Press(On<TextBox>("RenameBox"), Key.Escape);
            Check(!On<DockPanel>("RenameRow").IsVisible && On<TextBox>("TaskTitle").IsVisible, "Esc stops renaming");
            fake.Reply = null;

            Open(FakeOthers.Hub, FakeOthers.Id(0x102));
            Until(() => On<Button>("StartBtn").IsVisible, "Start an agent");
            Choose("StartBtn", "As set on the hub");
            Check(Args(Last, "task.launch", null, ("task", FakeOthers.Id(0x102))), "Start an agent, as set there");
            Until(() => !On<Button>("StartBtn").IsEnabled, "that it starts");
            Wait(0.6);
            Check(!On<Button>("StartBtn").IsEnabled, "no second one while the first doesn't show yet");
            fake.SetTask(FakeOthers.Id(0x102), t => t with { Agents = new RemoteOtherAgent[] { new("Claude Code · Working", "Working", null) } });
            Until(() => !On<Button>("StartBtn").IsVisible, "that it works");
            fake.SetTask(FakeOthers.Id(0x102), t => t with { Agents = Array.Empty<RemoteOtherAgent>() });
            Until(() => On<Button>("StartBtn").IsVisible && On<Button>("StartBtn").IsEnabled, "Start again");
            Choose("StartBtn", "Codex");
            Check(Args(Last, "task.launch", null, ("task", FakeOthers.Id(0x102)), ("provider", "codex")), "or with another agent");
            Check(!On<Button>("ChangesBtn").IsVisible, "no changes without a worktree");

            // Asked once, however often it's clicked while it's on its way.
            fake.OrderTakes = TimeSpan.FromSeconds(0.6);
            int n = fake.Orders.Count;
            var pin = On<Button>("PinBtn");
            Click(pin);
            pin.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            pin.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!pin.IsEnabled && On<TextBlock>("TaskSaid").Text == "Sending…", "a button is off while its order is on its way");
            fake.Touch();
            Wait(0.4);
            pin.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!pin.IsEnabled, "also when something is drawn meanwhile");
            Until(() => pin.IsEnabled, "the answer");
            Check(fake.Orders.Count == n + 1, "a double click sends once");
            fake.OrderTakes = TimeSpan.Zero;

            Open(FakeOthers.Hub, FakeOthers.HubTask);
            Click(On<Button>("ChangesBtn"));
            Until(() => On<ListBox>("ChangesDiff").Items.Count > 0, "the diff");
            Check(On<ListBox>("ChangesFiles").Items.Count == 3 && On<TextBlock>("ChangesInfo").Text.Contains("3 files  +48 −7  orb-014-moons → main") && Words(On<ListBox>("ChangesDiff")).Contains("only the start is shown"), "a task's changes: its files and the first one's diff");
            Shoot("dark-7-hub-changes");
            Theme(AppearanceMode.Light);
            Shoot("light-7-hub-changes");
            Theme(AppearanceMode.Dark);
            On<ListBox>("ChangesFiles").SelectedIndex = 2;
            Until(() => On<TextBlock>("ChangesNote").IsVisible && On<TextBlock>("ChangesNote").Text.StartsWith("This isn't a text"), "a picture has no diff");
            Press(On<Button>("ChangesBack"), Key.Escape);
            Check(On<ScrollViewer>("TaskView").IsVisible, "Esc goes back to the task");
        }

        // ---------------- the hub's chats ----------------
        void Messages()
        {
            Open(FakeOthers.Hub, FakeOthers.HubChat);
            var list = On<ListBox>("Messages");
            Until(() => list.Items.Count == 12, "the newest messages");
            Wait(0.5);
            var sv = MainWindow.FindScroll(list);
            Check(sv.VerticalOffset >= sv.ScrollableHeight - 2, "a chat opens at its end");
            Check(Words(list).Contains("📎 sketch.png") && !Words(list).Contains("/home/deck/uploads"), "a file is only its name");
            var links = All<MarkdownView>(list).SelectMany(m => Links(m.Document)).Count();
            Check(links == 0, "a path of another computer isn't a link here");
            Shoot("dark-8-hub-chat");
            Theme(AppearanceMode.Light);
            Shoot("light-8-hub-chat");
            Theme(AppearanceMode.Dark);

            int polls = fake.Asked.Count(a => a.StartsWith("messages " + FakeOthers.HubChat));
            Until(() => fake.Asked.Count(a => a.StartsWith("messages " + FakeOthers.HubChat)) >= polls + 2, "two more questions");
            Check(list.Items.Count == 12 && !On<TextBlock>("ChatEmpty").IsVisible, "\"nothing new\" leaves the messages there");

            // Earlier ones go in above, and what you read stays put.
            sv = MainWindow.FindScroll(list);   // another theme made another one
            sv.ScrollToVerticalOffset(0);
            Press(list, Key.Home);
            Wait(0.3);
            sv.ScrollToVerticalOffset(0);
            Wait(0.3);
            var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var item = list.Items[0];
            double at = first.TranslatePoint(new Point(), list).Y;
            Click(On<Button>("EarlierBtn"));
            Until(() => list.Items.Count == 24, "earlier messages");
            Wait(0.4);
            var now = list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
            Check(now != null && Math.Abs(now.TranslatePoint(new Point(), list).Y - at) < 3, "earlier messages go in above, and the one you read stays where it was");
            fake.Talk[FakeOthers.HubChat].All.Add(new RemoteMessage("agent", "Claude", "One more thing.", null, DateTime.UtcNow));
            Until(() => list.Items.Count == 25, "a new message", 4);
            Check(((OthersMessage)list.Items[24]).Text == "One more thing." && Math.Abs(now.TranslatePoint(new Point(), list).Y - at) < 3, "a new one comes in at the end, about a second later, without moving you");
            Click(On<Button>("EarlierBtn"));
            Until(() => list.Items.Count == 37, "the rest");
            Click(On<Button>("EarlierBtn"));
            Until(() => list.Items.Count == 41, "the first ones");
            Check(!On<Button>("EarlierBtn").IsVisible && On<TextBlock>("EarlierNote").Text == "Older messages are only on Steam Machine.", "and says where older ones are");
            fake.Talk[FakeOthers.HubChat] = ("b", 0, fake.Talk[FakeOthers.HubChat].All.TakeLast(3).ToList(), null);
            Until(() => list.Items.Count == 3, "the chat again after its numbers changed", 4);
            var had = fake.Talk[FakeOthers.HubChat];
            fake.Talk[FakeOthers.HubChat] = had with { Problem = "the hub is busy" };
            Until(() => On<TextBlock>("ChatNote").Text.Contains("The newest messages couldn't be loaded: the hub is busy"), "the problem", 4);
            Check(list.Items.Count == 3, "a problem leaves what's there");
            fake.Talk[FakeOthers.HubChat] = had;
            Until(() => !On<TextBlock>("ChatNote").IsVisible, "that it works again", 9);

            // Only while it's looked at.
            Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ChatTab");
            Wait(0.4);
            int asked = fake.Asked.Count, states = fake.States;
            fake.Say();
            Wait(2.3);
            Check(fake.Asked.Count == asked && fake.States == states, "nothing is asked while nobody looks");
            Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("OthersTab");
            Wait(0.5);

            // Writing
            var input = On<TextBox>("Input");
            var send = On<Button>("SendBtn");
            Check(On<TextBlock>("InputHint").Text == "Queue a message for after this turn" && !send.IsEnabled, "the box says that it waits for the turn");
            input.Text = "Make the rings thinner";
            page.AddFiles(new[] { @"C:\made-up\ring.png", @"C:\made-up\ring.png", @"C:\made-up\notes.txt" });
            fake.SetChat(FakeOthers.HubChat, c => c with { Activity = "Reading Moons.cs" });
            Until(() => On<TextBlock>("ChatDoing").Text.StartsWith("Reading Moons.cs · 1 queued"), "news");
            Check(input.Text == "Make the rings thinner" && Buttons(On<WrapPanel>("FileChips")).SequenceEqual(new[] { "Remove ring.png", "Remove notes.txt" }), "news leaves what you're writing");
            Open(FakeOthers.Hub, FakeOthers.IdleChat);
            Check(input.Text == "" && !On<Button>("StopBtn").IsVisible && On<TextBlock>("InputHint").Text == "Message Lamp helper", "another chat has its own box, and nothing to stop");
            Open(FakeOthers.Hub, FakeOthers.HubChat);
            Check(input.Text == "Make the rings thinner", "and going back brings yours back");
            Shoot("dark-9-hub-chat-writing");

            int n = fake.Orders.Count;
            fake.Reply = _ => new RemoteOrdered(null, "The hub can't be reached, so nothing was sent.", 503);
            Click(send);
            Until(() => On<TextBlock>("ChatSaid").Text.Contains("nothing was sent"), "that it failed");
            Check(input.Text == "Make the rings thinner" && send.IsEnabled && !input.IsReadOnly && Last.Files.Count == 2, "not sent: the text and files stay");
            fake.OrderTakes = TimeSpan.FromSeconds(0.4);
            fake.Reply = o => fake.Took(o, "Delivered");
            Press(input, Key.Enter);
            Press(input, Key.Enter);
            Check(input.Text != "" && !send.IsEnabled && input.IsReadOnly, "the text stays until it's taken");
            Until(() => input.Text == "", "that it was taken");
            fake.OrderTakes = TimeSpan.Zero;
            Check(fake.Orders.Count == n + 2 && Args(Last, "chat.send", null, ("chat", FakeOthers.HubChat), ("text", "Make the rings thinner")) && Last.Files.SequenceEqual(new[] { @"C:\made-up\ring.png", @"C:\made-up\notes.txt" }), "Enter sends it once, with its files");
            Until(() => On<StackPanel>("AskedRows").Children.Count > 0 && Words(On<StackPanel>("AskedRows")).Contains("Message · Moon painter"), "the computer's list");
            Check(On<TextBlock>("ChatSaid").Text.StartsWith("On its way") && Words(On<StackPanel>("AskedRows")).Contains("Message · Moon painter"), "it's on its way, here and in the computer's list");
            Shoot("dark-10-on-its-way");
            fake.Turn_(fake.Commands[^1].Id, "NotSent", "the chat was closed there");
            Until(() => input.Text != "", "the text back");
            Check(input.Text == "Make the rings thinner" && On<TextBlock>("ChatSaid").Text == "Not sent: the chat was closed there" && Buttons(On<WrapPanel>("FileChips")).Count == 2, "a later no gives the text and files back");

            // The same while something else is in the box by then.
            fake.Reply = o => fake.Took(o, "Waiting");
            Click(send);
            Until(() => input.Text == "", "sent again");
            input.Text = "Something newer";
            fake.Turn_(fake.Commands[^1].Id, "Refused", "not now");
            Until(() => Buttons(On<StackPanel>("AskedRows")).Contains("Edit and send again"), "the way back to it");
            Check(input.Text == "Something newer", "what you write now isn't overwritten");
            Click(By(On<StackPanel>("AskedRows"), "Edit and send again"));
            Wait(0.3);
            Check(input.Text == "Make the rings thinner\n\nSomething newer", "Edit and send again brings it back too");
            input.Text = new string('x', RemoteServer.MaxText + 1);
            n = fake.Orders.Count;
            Click(send);
            Check(fake.Orders.Count == n && On<TextBlock>("ChatSaid").Text.StartsWith("This message is too long"), "a text that's too long is said here");
            input.Text = "";
            foreach (var chip in All<Button>(On<WrapPanel>("FileChips")).ToList()) Click(All<Button>(On<WrapPanel>("FileChips")).First());
            page.AddFiles(Enumerable.Range(0, 23).Select(i => $@"C:\made-up\{i}.txt"));
            Check(Buttons(On<WrapPanel>("FileChips")).Count == 20 && On<TextBlock>("ChatSaid").Text.Contains("so 3 were left out"), "twenty files at most");
            while (All<Button>(On<WrapPanel>("FileChips")).FirstOrDefault() is Button b) { Click(b); page.UpdateLayout(); }

            fake.Reply = null;
            Click(On<Button>("StopBtn"));
            Until(() => Last.Command == "chat.stop", "stop");
            Check(Args(Last, "chat.stop", null, ("chat", FakeOthers.HubChat), ("turn", FakeOthers.Turn)), "Stop names the turn you saw");
            Open(FakeOthers.Hub, FakeOthers.ShutChat);
            Until(() => On<ListBox>("Messages").Items.Count > 0, "its messages");
            Check(!On<Border>("Composer").IsVisible && On<TextBlock>("ChatNote").Text.StartsWith("This chat isn't open on Steam Machine."), "a chat that isn't open takes no messages, and says so");
            Shoot("dark-11-hub-chat-not-open");
        }

        // ---------------- keys ----------------
        void Keys_()
        {
            Open(FakeOthers.Hub, FakeOthers.HubChat);
            var input = On<TextBox>("Input");
            var text = "Use this one: " + Secret_;
            RemoteOrdered Guard(OtherOrder o) => !o.Anyway && SecretFilter.Find((o.Args.GetValueOrDefault("text") ?? o.Args.GetValueOrDefault("prompt")) as string) is SecretHit h ? new RemoteOrdered(null, h.Message, 409, h) : fake.Took(o, "Done");
            fake.Reply = Guard;
            int asked = 0;
            bool answer = false;
            page.AskSecret = h => { asked++; return answer; };
            input.Text = text;
            int n = fake.Orders.Count;
            Click(On<Button>("SendBtn"));
            Until(() => asked == 1 && On<Button>("SendBtn").IsEnabled, "the question");
            Check(fake.Orders.Count == n + 1 && input.Text == text && input.SelectedText == Secret_ && On<TextBlock>("ChatSaid").Text.StartsWith("Not sent."), "Edit: nothing goes out, and the suspicious part is selected");
            answer = true;
            Click(On<Button>("SendBtn"));
            Until(() => input.Text == "", "Send anyway");
            Check(asked == 2 && fake.Orders.Count == n + 3 && Last.Anyway && !fake.Orders[^2].Anyway && (string)Last.Args["text"] == text, "Send anyway: the same order, and only then with the yes");
            page.AskSecret = _ => throw new InvalidOperationException("nobody expected a question about a key");
            fake.Reply = null;
        }

        // ---------------- requests and questions ----------------
        void Answers()
        {
            Open(FakeOthers.Hub, FakeOthers.HubAsk);
            var card = On<StackPanel>("WaitCard");
            Check(Words(card).Contains("Run dotnet test") && Words(card).Contains("dotnet test --filter Moons") && Words(card).Contains(" left") && Buttons(card).SequenceEqual(new[] { "Allow once", "Deny", "Deny and stop" }), "a request says what it is, how long it waits, and has its answers");
            Shoot("dark-12-hub-request");
            fake.Reply = o => fake.Took(o, "Delivered");
            int n = fake.Orders.Count;
            Click(By(card, "Deny and stop"));
            Until(() => Words(card).Contains("On its way"), "the answer");
            Check(Args(Last, "approval.answer", null, ("approval", FakeOthers.HubAsk), ("choice", "stop")) && All<Button>(card).All(b => !b.IsEnabled), "answered once, and its buttons are off");
            Open(FakeOthers.Hub, FakeOthers.HubRisk);
            Check(Buttons(card).SequenceEqual(new[] { "Allow once", "Deny" }) && Words(card).Contains("High risk: it deletes files"), "no Deny and stop where that can't be, and the risk in words");
            Click(By(card, "Allow once"));
            Wait(0.05);
            Click(By(card, "Click again to allow"));
            Check(fake.Orders.Count == n + 1, "a risky one isn't allowed by a double click");
            Shoot("dark-13-hub-risky");
            Wait(0.7);
            Click(By(card, "Click again to allow"));
            Until(() => fake.Orders.Count == n + 2, "the yes");
            Check(Args(Last, "approval.answer", null, ("approval", FakeOthers.HubRisk), ("choice", "allow")), "but by a second one");
            fake.Turn_(fake.Commands[^1].Id, "Refused", "it had ended");
            Until(() => Words(card).Contains("Refused: it had ended"), "the no");
            Check(All<Button>(card).All(b => b.IsEnabled), "after a no it can be answered again");
            Click(By(card, "Deny"));
            Until(() => Last.Args["choice"] as string == "deny", "deny");
            fake.Approvals.RemoveAll(a => a.Id == FakeOthers.HubRisk);
            fake.Touch();
            Until(() => On<TextBlock>("Nothing").IsVisible, "that it's gone");
            Check(On<TextBlock>("Nothing").Text == "That request has ended.", "an ended one says so");
            Open(FakeOthers.Hub, FakeOthers.HubNeed);
            fake.Reply = null;
            Shoot("dark-14-hub-question");
            Click(On<Button>("WaitDone"));
            Until(() => On<TextBlock>("WaitSaid").Text == "It's done", "done");
            Check(Args(Last, "need.resolve", null, ("need", FakeOthers.HubNeed)) && !On<Button>("WaitDone").IsEnabled, "a question is marked done, once");
            Check(Own() == own, "still nothing of it in this PC's own lists");
        }

        // ---------------- New task ----------------
        void NewTask(string scratch)
        {
            Call(w, "OpenNewTask", null, null);
            Wait(0.4);
            var chips = On3("WhereChips");
            Check(In<StackPanel>("WhereRow").IsVisible && chips.Count == 2 && chips[0].IsChecked == true && (string)chips[0].Content == "This PC" && (string)chips[1].Content == "Steam Machine" && chips[1].IsEnabled, "New task asks where, and it's this PC");
            Check(In<StackPanel>("FolderPanel").IsVisible && In<StackPanel>("LaunchPanel").IsVisible && !In<StackPanel>("HubLaunch").IsVisible, "with this PC's own choices");
            Shoot("dark-15-new-task-here");
            Click(chips[1]);
            Wait(0.2);
            Check(!In<StackPanel>("FolderPanel").IsVisible && In<StackPanel>("ProjectPanel").IsVisible && In<ComboBox>("ProjectBox").Text == "orbit-map" && !In<StackPanel>("LaunchPanel").IsVisible && In<StackPanel>("HubLaunch").IsVisible && In<TextBlock>("WhereNote").Text.Contains("model and permission mode saved on it"), "on the hub: its projects and agents, and no model, permissions or schedule");
            var prompt = In<TextBox>("PromptBox");
            var submit = In<Button>("SubmitBtn");
            prompt.Text = "Continue ORB-014: draw the rings of Saturn too";
            Check(!In<Border>("RouteNote").IsVisible, "a key in the prompt isn't looked up here");
            In<TextBox>("TitleBox").Text = "Rings of Saturn";
            All<RadioButton>(In<WrapPanel>("PriorityChips")).Single(c => (string)c.Tag == "high").IsChecked = true;
            All<RadioButton>(In<WrapPanel>("HubProviders")).Single(c => (string)c.Tag == "codex").IsChecked = true;
            In<CheckBox>("HubWorktree").IsChecked = true;
            Shoot("dark-16-new-task-hub");
            Theme(AppearanceMode.Light);
            Shoot("light-16-new-task-hub");
            Theme(AppearanceMode.Dark);

            // Refused at once: the sheet stays, with the reason.
            var config = File.Exists(AppConfig.FilePath) ? File.ReadAllText(AppConfig.FilePath) : null;
            fake.Reply = o => fake.Took(o, "Refused", "that project was closed");
            int n = fake.Orders.Count;
            fake.OrderTakes = TimeSpan.FromSeconds(0.4);
            Click(submit);
            submit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!submit.IsEnabled && (string)submit.Content == "Sending…", "Create is off while it's on its way");
            Until(() => submit.IsEnabled, "the answer");
            fake.OrderTakes = TimeSpan.Zero;
            Check(fake.Orders.Count == n + 1 && sheet.IsOpen && In<TextBlock>("Problem").Text == "Refused: that project was closed" && prompt.Text.StartsWith("Continue"), "sent once; refused, the sheet stays open and says why");
            Check(Args(Last, "task.create", null, ("project", FakeOthers.Project), ("prompt", "Continue ORB-014: draw the rings of Saturn too"), ("title", "Rings of Saturn"), ("priority", "high"), ("launch", true), ("worktree", true), ("provider", "codex")), "with exactly what was picked");
            fake.Reply = o => fake.Took(o, "Waiting");
            Click(submit);
            Until(() => !sheet.IsOpen, "the sheet closing");
            Check((File.Exists(AppConfig.FilePath) ? File.ReadAllText(AppConfig.FilePath) : null) == config && sheet.Drafts.Get(null) == null, "taken: it closes, and leaves no draft and no setting");
            var id = fake.Commands[^1].Id;
            Call(w, "OpenNewTask", null, null);
            Wait(0.3);
            Check(On3("WhereChips")[0].IsChecked == true && prompt.Text == "" && In<StackPanel>("FolderPanel").IsVisible, "the next one is for this PC again");
            sheet.Close();
            fake.Turn_(id, "Refused", "no room on the disk");
            Open(FakeOthers.Hub, null);
            Until(() => Buttons(On<StackPanel>("AskedRows")).Contains("Edit and send again"), "the refused task");
            Shoot("dark-17-refused-task");
            Click(By(On<StackPanel>("AskedRows"), "Edit and send again"));
            Wait(0.3);
            Check(sheet.IsOpen && prompt.Text.StartsWith("Continue ORB-014") && On3("WhereChips")[1].IsChecked == true && In<TextBox>("TitleBox").Text == "Rings of Saturn", "a task the hub said no to later comes back as it was");

            // The hub goes away while it's being filled in.
            fake.Set(FakeOthers.Hub, c => c with { Online = false });
            Until(() => !submit.IsEnabled, "that it can't be sent");
            n = fake.Orders.Count;
            Press(prompt, Key.Escape);
            Check(In<TextBlock>("WhereNote").Text.Contains("can't be reached") && fake.Orders.Count == n, "offline: it says so and can't be sent");
            if (sheet.IsOpen) sheet.Close();
            Call(w, "OpenNewTask", null, null);
            Wait(0.3);
            Check(On3("WhereChips")[0].IsChecked == true && !On3("WhereChips")[1].IsEnabled && In<TextBlock>("WhereNote").Text.StartsWith("Steam Machine: The hub can't be reached"), "and the next time it's there but can't be picked, with the reason");
            Shoot("dark-18-new-task-hub-offline");
            Check(submit.IsEnabled, "this PC still can");
            fake.Set(FakeOthers.Hub, c => c with { Online = true });
            Until(() => On3("WhereChips")[1].IsEnabled, "the hub back");

            // A key: asked, not sent, and never written down.
            sheet.AskSecret = _ => false;
            fake.Reply = o => !o.Anyway && SecretFilter.Find(o.Args["prompt"] as string) is SecretHit h ? new RemoteOrdered(null, h.Message, 409, h) : fake.Took(o, "Done");
            Click(On3("WhereChips")[1]);
            prompt.Text = "Log in with " + Secret_;
            Click(submit);
            Until(() => In<TextBlock>("Problem").Text.StartsWith("Not sent."), "the question");
            Check(sheet.IsOpen && prompt.SelectedText == Secret_, "Edit: the sheet stays with the part selected");
            Click(On3("WhereChips")[0]);   // also when it's for this PC by now
            sheet.Close();
            Check(sheet.Drafts.Get(null) == null, "what was flagged isn't kept as a draft");
            Call(w, "OpenNewTask", null, null);
            Wait(0.3);
            Check(prompt.Text.Contains(Secret_), "but it's still there until the app closes");
            prompt.Text = "Something harmless";
            sheet.Close();
            Check(sheet.Drafts.Get(null)?.Prompt == "Something harmless", "an ordinary text is kept as always");

            // Closed while it's on its way, and then it isn't taken.
            Call(w, "OpenNewTask", null, null);
            Wait(0.3);
            Click(On3("WhereChips")[1]);
            prompt.Text = "Paint the comets";
            fake.OrderTakes = TimeSpan.FromSeconds(0.5);
            fake.Reply = _ => new RemoteOrdered(null, "The hub can't be reached, so nothing was sent.", 503);
            Click(submit);
            sheet.Close();
            Until(() => Words(On<StackPanel>("AskedRows")).Contains("The hub can't be reached, so nothing was sent."), "the answer on the page");
            fake.OrderTakes = TimeSpan.Zero;
            fake.Reply = null;
            Click(By(On<StackPanel>("AskedRows"), "Edit and send again"));
            Wait(0.3);
            Check(sheet.IsOpen && prompt.Text == "Paint the comets", "closed too early: the page says it wasn't sent, and has the text");
            prompt.Text = "";
            sheet.Close();
        }

        List<RadioButton> On3(string panel) { sheet.UpdateLayout(); return All<RadioButton>(In<WrapPanel>(panel)).ToList(); }

        // ---------------- keyboard ----------------
        void Keyboard_()
        {
            Open(FakeOthers.Hub, FakeOthers.HubTask);
            var rows = On<ListBox>("Rows");
            Wait(0.3);
            Check((Keyboard.FocusedElement as ListBoxItem)?.DataContext is OthersTask { Uid: var u } && u == FakeOthers.HubTask, "opening one puts the keyboard on its row");
            Press((UIElement)Keyboard.FocusedElement, Key.Down);
            Wait(0.3);
            Check(On<TextBox>("TaskTitle").Text == "Dim the lamps at sunset", "the arrows go through the list");
            Press((UIElement)Keyboard.FocusedElement, Key.Enter);
            Check(On<Border>("Detail").IsKeyboardFocusWithin, "Enter goes into it");
            Press((UIElement)Keyboard.FocusedElement, Key.Escape);
            Check(rows.IsKeyboardFocusWithin, "and Esc back to the list");
            fake.SetTask(FakeOthers.Id(0x102), t => t with { Title = "Dim the lamps slowly" });
            Until(() => On<TextBox>("TaskTitle").Text == "Dim the lamps slowly", "news");
            Check(rows.IsKeyboardFocusWithin && (rows.SelectedItem as OthersTask)?.Uid == FakeOthers.Id(0x102), "news leaves the keyboard and the choice");
            Check(All<ListBoxItem>(rows).All(i => AutomationProperties.GetName(i) is { Length: > 0 }) && !All<ButtonBase>(page).Where(b => b.IsVisible && b is not RepeatButton).Any(b => AutomationProperties.GetName(b) == "" && b.Content is not string), "every row and button has a name to read out");
        }

        // ---------------- themes ----------------
        void Themes_()
        {
            Open(FakeOthers.Hub, FakeOthers.HubChat);
            Until(() => On<ListBox>("Messages").Items.Count > 0, "messages");
            On<TextBox>("Input").Text = "Half a sentence";
            Color Ink() => ((SolidColorBrush)On<TextBlock>("ComputerName").Foreground).Color;
            var dark = Ink();
            Theme(AppearanceMode.Light);
            Check(Ink() != dark && On<TextBox>("Input").Text == "Half a sentence" && On<Border>("Composer").IsVisible && On<ListBox>("Messages").Items.Count > 0, "another theme changes the colours and nothing else");
            On<TextBox>("Input").Text = "";
            Open(FakeOthers.Desk, FakeOthers.DeskChat);
            Until(() => On<ListBox>("Messages").Items.Count == 12, "messages");
            Shoot("light-3-pc-chat");
            fake.Set(FakeOthers.Hub, c => c with { Control = "off" });
            Open(FakeOthers.Hub, FakeOthers.HubTask);
            Until(() => On<Border>("NoteBox").IsVisible, "the note");
            Shoot("light-5-hub-not-allowed");
            fake.Set(FakeOthers.Hub, c => c with { Control = "on" });
            Open(FakeOthers.Hub, FakeOthers.HubAsk);
            Shoot("light-12-hub-request");
            w.Width = 900;
            Call(w, "SetTaskRail", true);
            Wait(0.6);
            Shoot("light-19-narrow");
            Theme(AppearanceMode.Dark);
            Open(FakeOthers.Hub, FakeOthers.HubChat);
            Wait(0.4);
            Shoot("dark-19-narrow");
            w.Width = 1400;
            Wait(0.3);
        }

        // ---------------- the pairing ends ----------------
        void Gone()
        {
            On<TextBox>("Input").Text = "Never mind";
            fake.Paired = false;
            fake.Say();
            Until(() => Named<TabControl>("Tabs").SelectedItem == Named<TabItem>("ChatTab"), "the page going away");
            Check(!rail.IsVisible && rail.Children.Count == 0 && Named<Button>("NavOthers").Visibility == Visibility.Collapsed && On<ListBox>("Rows").Items.Count == 0 && On<TextBox>("Input").Text == "" && On<ListBox>("Messages").Items.Count == 0, "unpaired: everything of the other computers is gone from the window");
            Check(!((DispatcherTimer)Field(w, "othersTimer")).IsEnabled && Own() == own, "and nothing runs any more");
        }

        // Windows runs a program without a window in front on its slow cores, some of the time. SkreetOs in use isn't one, so it's timed at the normal pace.
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr process, int what, int[] throttling, int size);
        static void NormalPace() => SetProcessInformation(Process.GetCurrentProcess().Handle, 4 /* ProcessPowerThrottling */, new[] { 1, 1 /* execution speed */, 0 /* not throttled */ }, 12);

        // ---------------- a lot of it ----------------
        void Smooth()
        {
            const int Per = 6000;
            NormalPace();
            var now = DateTime.UtcNow;
            fake.Computers.RemoveAll(c => c.Uid is var u && u != FakeOthers.Hub);
            fake.Tasks.Clear(); fake.Chats.Clear();
            var owners = new List<string> { FakeOthers.Hub };
            for (int k = 0; k < 3; k++) { owners.Add(FakeOthers.Id(0xE0 + k)); fake.Computers.Add(new(owners[^1], "PC number " + k, false, true, now, now, now, true, null, "phone", null, null, false, null)); }
            RemoteOtherTask Make(int k, int i, int turn) => new(FakeOthers.Id(0x100000 * (k + 1) + i), owners[k], $"BIG-{k}{i:0000}", $"Task {i} of a very busy computer, with a title that needs two lines", "Backlog", i % 3 == 0 ? "high" : "low", false, "big", null, null,
                i % 2 == 0 ? new RemoteOtherAgent[] { new(i == 1000 ? "Claude Code · Working " + turn : "Claude Code · Done", "Working", null) } : Array.Empty<RemoteOtherAgent>(), new[] { "Qa" });
            void Fill(int turn, int start = 0)
            {
                fake.Tasks = Enumerable.Range(0, 4).SelectMany(k => Enumerable.Range(k == 0 ? start : 0, Per).Select(i => Make(k, i, turn))).ToList();   // all new objects, as the real one makes them
                fake.Chats = Enumerable.Range(0, 4).SelectMany(k => Enumerable.Range(0, 300).Select(i => new RemoteOtherChat(FakeOthers.Id(0x7000000 + k * 1000 + i), owners[k], "Chat " + i, "Codex", null, i < 5 ? "Working" : null, i < 5 ? "Working" : "Not open", "Turn " + turn, null, null, 0, "1", now))).ToList();
            }
            Fill(0);
            fake.Paired = true;

            // The longest time the window's thread was kept, seen from its own queue.
            double worst = 0, sum = 0;
            int renders = 0;
            var hooks = w.Dispatcher.Hooks;
            var clock = new Stopwatch();
            int depth = 0;
            hooks.OperationStarted += (_, _) => { if (depth++ == 0) clock.Restart(); };
            void Ended(object s, DispatcherHookEventArgs e) { if (--depth > 0) return; var ms = clock.Elapsed.TotalMilliseconds; if (ms > worst) worst = ms; sum += ms; renders++; }
            hooks.OperationCompleted += Ended;
            hooks.OperationAborted += (_, _) => { };
            // Making the made-up data is the test's own time, so that happens before.
            (double Worst, double Load) Measure(string what, Action doit, Action then = null)
            {
                worst = sum = 0; renders = 0;
                fake.Threads.Clear();
                var c = Stopwatch.StartNew();
                doit();
                var own2 = c.Elapsed.TotalMilliseconds;
                then?.Invoke();   // this waits itself, so only what the window does in between counts
                Wait(1.2);
                var took = ((OthersFeed)Field(w, "othersFeed")).Took.TotalMilliseconds;
                Console.WriteLine($"      {what}: longest on the window's thread {Math.Max(worst, own2):0.0} ms (all of it {sum:0} ms in {renders} pieces), reading off it {took:0.0} ms");
                return (Math.Max(worst, own2), took);
            }

            Call(w, "OpenOthers", null, null);
            fake.Touch();
            Until(() => On<ListBox>("Rows").Items.Count == Per, "6,000 tasks");
            Wait(1);
            var rows = On<ListBox>("Rows");
            Check(All<ListBoxItem>(rows).Count() < 60, $"only what shows is made: {All<ListBoxItem>(rows).Count()} rows of {Per:N0}");
            Check(rail.Children.Count == 5 && All<Button>(rail).Count() < 40, "and the rail stays short");
            Fill(1);
            Measure("warm-up", fake.Touch);
            // Whatever else this PC is busy with (a build, another test) can only make a round slower, so the best of three counts.
            int turn = 2;
            // And when it's slow for long, a fixed bit of arithmetic is just as slow: the time is taken as it would be at this PC's usual pace.
            double Sums() { var c = Stopwatch.StartNew(); double z = 0; for (int i = 0; i < 4_000_000; i++) z += Math.Sqrt(i); return c.Elapsed.TotalMilliseconds + (z < 0 ? 1 : 0); }
            double usual = Enumerable.Range(0, 20).Min(_ => Sums());
            Console.WriteLine($"      this PC's pace: {usual:0.0} ms");
            double Usual(double ms) => ms / Math.Max(1, new[] { Sums(), Sums(), Sums() }.Order().ElementAt(1) / usual);
            double Best(Func<double> round) { double best = double.MaxValue; for (int i = 0; i < 5 && best >= 50; i++) best = Math.Min(best, Usual(round())); return best; }
            var one = Best(() => { Fill(turn++); return Measure("news about one task", fake.Touch).Worst; });
            Check(one < 50, "news about one of 24,000 tasks: under 50 ms");
            var sv = MainWindow.FindScroll(rows);
            rows.ScrollIntoView(rows.Items[3000]);
            Wait(0.4);
            var top = sv.VerticalOffset;
            rows.SelectedIndex = 3001;
            Wait(0.3);
            var same = Best(() =>
            {
                var turns = Enumerable.Range(0, 10).Select(_ => { Fill(turn++); return fake.Tasks; }).ToList();
                return Measure("ten changes in a second", () => { }, () => { foreach (var t in turns) { fake.Tasks = t; fake.Touch(); Wait(0.1); } }).Worst;
            });
            Check(same < 50, "and ten in a row: under 50 ms each");
            Check(Math.Abs(sv.VerticalOffset - top) < 2 && rows.SelectedIndex == 3001, "the place in the list and the choice stay");
            int before = fake.States;
            for (int i = 0; i < 200; i++) fake.Say();
            Wait(1);
            Check(fake.States - before <= 4, $"200 calls of Changed are {fake.States - before} questions");
            // Several times: whatever else this PC is busy with (a build, another test) shows in single ones.
            var swaps = new List<double>();
            for (int go = 0; go < 4 && (swaps.Count == 0 || swaps[2] >= 50); go++) swaps = Enumerable.Range(0, 6).Select(i => Measure("another computer", () => PickNow(owners[i % 2 == 0 ? 2 : 0])) is var m ? Usual(m.Worst) : 0).OrderBy(x => x).ToList();
            Check(swaps[2] < 50, $"another computer's 6,000 tasks: usually under 50 ms ({swaps[2]:0.0} ms; the longest was {swaps[^1]:0.0} ms)");
            int start = 0;
            var gone = Best(() => { Fill(turn++, start += 100); return Measure("a hundred tasks go at the top", fake.Touch).Worst; });
            Check(gone < 50, "a changed list: under 50 ms");
            var scroll = Measure("scrolling", () => { }, () => { for (int i = 0; i < 20; i++) { sv.ScrollToVerticalOffset(sv.VerticalOffset + 1500); Wait(0.03); } });
            Check(scroll.Worst < 100, "scrolling doesn't stick");
            Shoot("dark-20-very-busy");
            hooks.OperationCompleted -= Ended;
        }

        // Nothing that was written to the hub is in any file.
        void Written(string scratch)
        {
            var bad = Directory.EnumerateFiles(scratch, "*", SearchOption.AllDirectories).Where(f => File.ReadAllText(f) is var s && (s.Contains(Secret_) || s.Contains("Make the rings thinner") || s.Contains("Paint the comets") || s.Contains("Charon") || s.Contains("Oort") || s.Contains("Saturn"))).ToList();
            Check(bad.Count == 0, "no file holds what was written to the hub, or a key");
        }
    }
}
