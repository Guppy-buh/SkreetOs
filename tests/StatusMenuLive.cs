// The status label's menu in the real MainWindow, shown off-screen with a scratch database, settings and folder:
//   dotnet run --project tests -- --status-menu --live <folder for pictures>
// Never reads or writes your settings or tasks, never moves your mouse and starts no agent. It opens one shell, in the scratch folder.
using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkreetOs;

static class StatusMenuLive
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Status menu, live: " + message);
        Console.WriteLine("  ok  " + message);
    }

    public static void Run(string dir)
    {
        Directory.CreateDirectory(dir);
        Exception error = null;
        var thread = new Thread(() => { try { Show(Path.GetFullPath(dir)); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.ToString());
        Console.WriteLine("Live status menu checks passed.");
    }

    static void Wait(double seconds)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(frame);
    }

    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    static void Show(string dir)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var scratch = new ScratchFolder();
        AppConfig.FilePath = Path.Combine(scratch.Path, "config.json");
        App.Snapshot = true;   // no saved panes, schedules or tray
        App.Config = AppConfig.Load();
        var app = CatLive.MakeApp();
        var faults = new List<string>();
        app.DispatcherUnhandledException += (_, e) => { faults.Add(e.Exception.ToString()); e.Handled = true; };
        Themes.Current.Apply(new AppearanceSettings(), save: false);

        var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        SkreetStore.Open(Path.Combine(scratch.Path, "skreetos.db"));
        var store = SkreetStore.Shared;
        T Named<T>(string name) where T : class => w.FindName(name) as T ?? throw new InvalidOperationException("no " + name);
        object Call(string method, params object[] args) => typeof(MainWindow).GetMethod(method, Hidden).Invoke(w, args);
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, Hidden).GetValue(w);
        Field<DispatcherTimer>("barTimer").Stop();   // it would follow your real mouse
        void Shoot(string name)
        {
            w.UpdateLayout();
            var image = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render((Visual)w.Content);
            Save(image, name);
        }
        void Save(BitmapSource image, string name)
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var f = File.Create(Path.Combine(dir, name + ".png"));
            png.Save(f);
        }

        var work = Directory.CreateDirectory(Path.Combine(scratch.Path, "project")).FullName;
        var project = store.ProjectFor(work);
        for (int i = 0; i < 25; i++) store.CreateTask(project, "Filler " + i, "critical");   // so its card is out of view
        var id = store.CreateTask(project, "The pane's task", "low").Id;
        store.MoveTask(id, TaskState.InProgress, byUser: false);
        Call("RefreshTasks");
        var pane = ((IEnumerable)typeof(MainWindow).GetField("panes", Hidden).GetValue(w)).Cast<ChatPane>().FirstOrDefault() ?? (ChatPane)Call("AddPane", null, false);
        pane.ApplyState(new PaneState { Tool = "claude", Folder = work, Name = "TASK" });
        pane.TaskId = id;
        var tabs = Named<TabControl>("Tabs");
        tabs.SelectedItem = Named<TabItem>("ChatTab");
        w.UpdateLayout();
        Wait(0.5);
        var pill = (Button)pane.FindName("Pill");

        // ---------- opening it ----------
        var menus = new List<ContextMenu>();
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, _) => menus.Add((ContextMenu)s)));
        string[] Texts(ContextMenu m) => m.Items.OfType<MenuItem>().Select(i => i.Header is TextBlock t ? t.Text : i.Header as string).ToArray();
        ContextMenu Opened(string how, Action open)
        {
            menus.Clear();
            open();
            Wait(0.3);
            Check(menus.Count == 1 && Texts(menus[0]).SequenceEqual(new[] { "Move to QA", "Move to Resolved", "Open terminal", "Go to task" }), $"{how} opens the status menu, and only that ({string.Join(" | ", menus.Select(m => string.Join(", ", Texts(m))))})");
            return menus[0];
        }
        void Press(Key key, RoutedEvent what) => InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w), Environment.TickCount, key) { RoutedEvent = what });
        void Close(ContextMenu m) { m.IsOpen = false; Wait(0.3); }

        var clicked = Opened("a click", () => pill.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
        var look = new RenderTargetBitmap((int)clicked.ActualWidth, (int)clicked.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        look.Render(clicked);
        Save(look, "menu-dark");
        Close(clicked);
        Check(Keyboard.Focus(pill) == pill && pill.IsKeyboardFocused, "it takes the keyboard");
        Shoot("focused-dark");
        Close(Opened("Enter", () => { Press(Key.Enter, Keyboard.KeyDownEvent); Press(Key.Enter, Keyboard.KeyUpEvent); }));
        Check(pill.IsKeyboardFocused, "closing the menu gives the keyboard back to the label");
        Close(Opened("Space", () => { Press(Key.Space, Keyboard.KeyDownEvent); Press(Key.Space, Keyboard.KeyUpEvent); }));
        Close(Opened("the menu key", () => { Press(Key.Apps, Keyboard.KeyDownEvent); Press(Key.Apps, Keyboard.KeyUpEvent); }));

        void Choose(string text)
        {
            var m = pane.BuildStatusMenu();
            m.Items.OfType<MenuItem>().Single(i => ((TextBlock)i.Header).Text == text).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Wait(0.4);
        }

        // ---------- what the choices do ----------
        var notices = Named<StackPanel>("TaskNotices");
        Choose("Move to QA");
        Check(store.GetTask(id).Status == TaskState.Qa && notices.Children.Count == 0, "Move to QA");
        Choose("Move to Resolved");
        Check(store.GetTask(id).Status == TaskState.Resolved && notices.Children.Count == 1 && notices.IsVisible, "Move to Resolved offers Undo");
        var undo = Descendants(notices).OfType<Button>().Single(b => b.Content as string == "Undo");
        undo.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(store.GetTask(id).Status == TaskState.Qa, "and Undo puts it back in QA");
        store.MoveTask(id, TaskState.InProgress, byUser: true);
        store.MoveTask(id, TaskState.Backlog, byUser: true);

        // The page keeps its place on a redraw, so what counts is the card being inside its column's view.
        Border Card(Panel list) => list.Children.OfType<Border>().FirstOrDefault(c => c.Tag is TaskItem t && t.Id == id);
        bool InView(Border card)
        {
            if (card == null || !card.IsVisible) return false;
            var view = Ancestors(card).OfType<ScrollViewer>().First();
            var at = card.TransformToAncestor(view).TransformBounds(new Rect(card.RenderSize));
            return at.Top >= -1 && at.Bottom <= view.ActualHeight + 1;
        }
        Choose("Go to task");
        Check(tabs.SelectedItem == Named<TabItem>("TasksTab") && InView(Field<List<ScrollViewer>>("boardScrolls").Select(v => Card((Panel)v.Content)).Single(c => c != null)), "Go to task shows the Tasks page with its card in view");
        Shoot("go-to-task");

        store.MoveTask(id, TaskState.Cancelled, byUser: true);
        Choose("Go to task");
        Check(Named<RadioButton>("RailDoneTab").IsChecked == true && Named<Border>("TaskRail").ActualWidth > 200 && InView(Card(Named<StackPanel>("RailList"))), "a cancelled one is shown in the queue's Completed list");

        store.MoveTask(id, TaskState.InProgress, byUser: true);
        store.SetWorktree(id, work, "skreetos/X", "main", null);
        typeof(MainWindow).GetField("discardArmed", Hidden).SetValue(w, DateTime.UtcNow);
        Choose("Review changes");
        Check(tabs.SelectedItem == Named<TabItem>("ReviewTab") && Field<long?>("reviewTaskId") == id && Named<TextBlock>("ReviewTitle").Text.Contains("The pane's task"), "Review changes opens that task");
        Check(Named<Button>("ReviewDiscardBtn").Content as string == "Discard", "with Discard's second click not carried over from another task");

        Choose("Open terminal");
        var terminals = ((IEnumerable)typeof(MainWindow).GetField("terminals", Hidden).GetValue(w)).Cast<TerminalSession>().ToList();
        Check(tabs.SelectedItem == Named<TabItem>("ChatTab") && terminals.Count == 1 && terminals[0].Folder == work, "Open terminal opens one in the pane's folder");
        Call("CloseTerminal", terminals[0]);

        // ---------- pictures in other looks ----------
        store.ClearWorktree(id);
        foreach (var (background, mode) in new[] { ("neutral", "Light"), (Themes.Current.Backgrounds.First(b => b.Id.Contains("glass", StringComparison.OrdinalIgnoreCase)).Id, "Dark") })
        {
            Themes.Current.Apply(new AppearanceSettings { Background = background, Mode = mode }, save: false);
            tabs.SelectedItem = Named<TabItem>("ChatTab");
            w.UpdateLayout();
            Keyboard.Focus(pill);
            Wait(0.3);
            Shoot($"focused-{background}-{mode}");
            var m = Opened($"in {background} {mode} it", () => pill.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            look = new RenderTargetBitmap((int)m.ActualWidth, (int)m.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            look.Render(m);
            Save(look, $"menu-{background}-{mode}");
            Close(m);
        }

        app.Exiting = true;
        w.Close();
        store.Dispose();
        Check(faults.Count == 0, "no errors" + (faults.Count == 0 ? "" : ": " + string.Join(" | ", faults)));
    }

    static IEnumerable<DependencyObject> Ancestors(DependencyObject d)
    {
        while ((d = VisualTreeHelper.GetParent(d)) != null) yield return d;
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            yield return c;
            foreach (var x in Descendants(c)) yield return x;
        }
    }
}
