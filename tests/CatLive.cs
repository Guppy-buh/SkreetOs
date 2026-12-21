// The cat in the real MainWindow, shown off-screen with made-up chats and its own settings file:
//   dotnet run --project tests -- --cat --live <folder for pictures>
// Never reads or writes your settings, and never moves your mouse: clicks are raised on whatever WPF's own hit test finds.
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkreetOs;

static class CatLive
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Cat, live: " + message);
        Console.WriteLine("  ok  " + message);
    }

    public static void Run(string dir)
    {
        Directory.CreateDirectory(dir);
        Exception error = null;
        var thread = new Thread(() =>
        {
            try { Sheet(Path.Combine(dir, "sheet.png")); Show(Path.GetFullPath(dir)); } catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.ToString());
        Console.WriteLine("Live cat checks passed.");
    }

    // Every pose and step (left to right) in each pattern, 4 times life size, for looking at.
    static void Sheet(string file)
    {
        const int size = 4, cellW = CatSprite.Width * size + 8, cellH = CatSprite.Height * size + 8;
        var poses = Enum.GetValues<CatPose>();
        var picture = new SharpVisual();
        int rows = poses.Length + 2;
        using (var dc = picture.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1B)), null, new Rect(0, 0, cellW * 6, cellH * rows));
            void Cell(int col, int row, CatFrame f, CatSettings coat)
            {
                var px = new uint[CatSprite.Width * CatSprite.Height];
                CatSprite.Paint(px, f, new CatCoat(coat));
                dc.DrawImage(BitmapSource.Create(CatSprite.Width, CatSprite.Height, 96, 96, PixelFormats.Bgra32, null, px, CatSprite.Width * 4),
                    new Rect(col * cellW + 4, row * cellH + 4, CatSprite.Width * size, CatSprite.Height * size));
            }
            for (int p = 0; p < poses.Length; p++)
                for (int i = 0; i < 4; i++)
                    Cell(i, p, new CatFrame(poses[p], i, poses[p] is CatPose.Nap or CatPose.Groom || poses[p] == CatPose.Yawn && i > 0 ? CatEyes.Closed : CatEyes.Open, 0, i % 3, 1), new CatSettings());
            for (int c = 0; c < CatSettings.Patterns.Length; c++)
                foreach (var (pose, row) in new[] { (CatPose.Sit, poses.Length), (CatPose.Walk, poses.Length + 1) })
                    Cell(c, row, new CatFrame(pose, 0, pose == CatPose.Sit && c == 0 ? CatEyes.Happy : CatEyes.Open, 0, 1, 1),
                        new CatSettings { Pattern = CatSettings.Patterns[c], Base = c == 2 ? "#2B2B33" : "#E8C9A0", Markings = c == 2 ? "#F4F1EC" : "#8A4B2A" });
        }
        var image = new RenderTargetBitmap(cellW * 6, cellH * rows, 96, 96, PixelFormats.Pbgra32);
        image.Render(picture);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var f2 = File.Create(file);
        png.Save(f2);
    }

    static void Wait(double seconds)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(frame);
    }

    // Waits in real time, but only as long as it takes.
    static bool WaitFor(Func<bool> done, double atMost)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && clock.Elapsed.TotalSeconds < atMost) Wait(0.05);
        return done();
    }

    // SkreetOs's App, without its startup: that would reach for the SkreetOs you have open. Application's constructor
    // queues the startup, so everything it queued is taken back before anything can run.
    static App MakeApp()
    {
        var queued = new List<DispatcherOperation>();
        void Note(object sender, DispatcherHookEventArgs e) => queued.Add(e.Operation);
        var hooks = Dispatcher.CurrentDispatcher.Hooks;
        hooks.OperationPosted += Note;
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        hooks.OperationPosted -= Note;
        if (queued.Count == 0 || !queued.All(o => o.Abort())) throw new InvalidOperationException("Cat, live: couldn't hold back SkreetOs's startup, so nothing was run");
        app.InitializeComponent();
        return app;
    }

    static void Show(string dir)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());   // awaits come back to this thread, as in the app
        using var scratch = new ScratchFolder();
        AppConfig.FilePath = Path.Combine(scratch.Path, "config.json");
        var sessions = Directory.CreateDirectory(Path.Combine(scratch.Path, "sessions")).FullName;
        for (int i = 0; i < 9; i++)
        {
            var file = Path.Combine(sessions, $"s{i}.jsonl");
            File.WriteAllText(file, $$$"""
                {"type":"session_meta","payload":{"id":"s{{{i}}}","source":"exec"}}
                {"type":"response_item","payload":{"role":"user","type":"message","content":"Request {{{i}}}"}}
                """);
            File.SetLastWriteTime(file, DateTime.Now.AddDays(-i * i / 6.0));
        }
        App.Snapshot = true;   // no saved panes, schedules or tray
        App.Config = AppConfig.Load();
        App.Config.For("codex").Enabled = true;
        App.Config.For("codex").Path = sessions;

        var faults = new List<string>();
        var app = MakeApp();
        app.DispatcherUnhandledException += (_, e) => { faults.Add(e.Exception.ToString()); e.Handled = true; };
        System.Diagnostics.PresentationTraceSources.Refresh();
        System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(new Listener(faults));
        System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error;
        Themes.Current.Apply(new AppearanceSettings(), save: false);

        var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        T Named<T>(string name) where T : class => w.FindName(name) as T ?? throw new InvalidOperationException("no " + name);
        var cat = Named<CatLayer>("CatPet");
        var tabs = Named<TabControl>("Tabs");
        var root = Named<Grid>("PageRoot");
        var b = cat.Brain;
        // The sidebar badge and window title identify the profile.
        var badge = Named<Border>("ProfileBadge");
        Check(Named<TextBlock>("ProfileBadgeText").Text == "Personal" && Named<Border>("SideBar").IsAncestorOf(badge) && badge.IsVisible && badge.ActualWidth > 20 && w.Title == "SkreetOs Personal",
              "the profile badge shows Personal, and the title names it");
        void Shoot(string name)
        {
            w.UpdateLayout();
            var image = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render((Visual)w.Content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var f = File.Create(Path.Combine(dir, name + ".png"));
            png.Save(f);
        }
        // Runs the cat's own clock quicker than real time, with the window kept up to date.
        bool Until(Func<bool> done, double seconds)
        {
            for (double t = 0; t < seconds && !done(); t += 0.1) cat.Advance(0.1);
            return done();
        }
        void GoTo(string tab) { tabs.SelectedItem = w.FindName(tab); w.UpdateLayout(); Wait(0.7); }   // the cat looks again at most every half second
        List<CatSpot> Spots() => CatSpots.InView(cat, root);
        // A point where the cat is what the mouse finds, as near its middle as possible.
        Point Belly()
        {
            var middle = new Point(b.X, b.Y - 14);
            return (from x in Enumerable.Range(-30, 60) from y in Enumerable.Range(-30, 44) orderby x * x + y * y select middle + new Vector(x, y)).First(cat.OnCat);
        }
        UIElement At(Point inCat) => root.InputHitTest(cat.TranslatePoint(inCat, root)) as UIElement;

        Wait(0.5);
        Check(!cat.Running && !b.Visible, "stays out of --snapshot pictures");
        var layout = Measure(tabs);
        cat.Apply(App.Config.Cat);
        Check(cat.Running, "runs once it's on");
        Check(WaitFor(() => b.Visible && b.X > 0 && b.X < cat.ActualWidth, 8), $"comes in by itself, in real time ({b.State} at {b.X:0})");
        Check(Until(() => b.State == CatState.Sit, 90) && b.Host?.Kind == CatSpotKind.ChatBar, "sits on the chat bar's top edge");
        Shoot("chat");
        Check(Measure(tabs) == layout, "the page's layout is unchanged");

        // Only the coat's own colors come out: nothing is blended or smoothed.
        void Sharp(double scale)
        {
            var image = new RenderTargetBitmap((int)(cat.ActualWidth * scale), (int)(cat.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(cat);
            var got = new uint[image.PixelWidth * image.PixelHeight];
            image.CopyPixels(got, image.PixelWidth * 4, 0);
            var art = new uint[CatSprite.Width * CatSprite.Height];
            CatSprite.Paint(art, b.Frame, new CatCoat(App.Config.Cat));
            double w = cat.DrawnSize.Width * scale, h = cat.DrawnSize.Height * scale;
            double area = got.Count(c => c != 0) / (art.Count(c => c != 0) * w * h / art.Length);
            Check(got.ToHashSet().IsSubsetOf(art.Append(0u)) && Math.Abs(w - Math.Round(w)) < 1e-6 && Math.Abs(h - Math.Round(h)) < 1e-6 && Math.Abs(area - 1) < 0.08,
                $"at {scale:P0} it's drawn sharp, {w:0} by {h:0} screen pixels");
        }
        Sharp(1);

        // ---------- the title bar sliding in and out ----------
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        ((DispatcherTimer)typeof(MainWindow).GetField("barTimer", hidden).GetValue(w)).Stop();   // it would follow your real mouse
        // (two pages, so the cat is tried on both of the things it sits on)
        foreach (var (tab, onWhat) in new[] { ("ChatTab", "the chat bar"), ("TasksTab", "the floor") })
        {
            GoTo(tab);
            Until(() => b.State == CatState.Sit, 90);
            b.Do(CatState.Sit, 999);
            foreach (bool show in new[] { true, false })
            {
                var tops = new List<double>();
                var heights = new HashSet<double>();
                // What each frame showed: where the cat was drawn in the window, not just in its own layer.
                void Frame(object s, EventArgs e) { tops.Add(cat.TranslatePoint((Point)cat.DrawnAt, w).Y); heights.Add(cat.ActualHeight); }
                Frame(null, null);
                CompositionTarget.Rendering += Frame;
                typeof(MainWindow).GetMethod("SetTitleBar", hidden).Invoke(w, new object[] { show });
                Wait(0.6);
                CompositionTarget.Rendering -= Frame;
                Check(heights.Count > 4 && tops.Max() - tops.Min() <= 1, $"on {onWhat} it stays put while the title bar slides {(show ? "in" : "out")} (moved {tops.Max() - tops.Min():0.0} over {heights.Count} steps)");
            }
        }
        GoTo("ChatTab");

        // ---------- clicks ----------
        int clicks = 0;
        root.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => clicks++));
        Check(ReferenceEquals(At(Belly()), cat), "the cat's own pixels answer the mouse");
        int through = 0, own = 0, wrong = 0;
        for (double x = 2; x < cat.ActualWidth; x += 9)
            for (double y = 2; y < cat.ActualHeight; y += 9)
            {
                bool hit = ReferenceEquals(At(new Point(x, y)), cat);
                if (hit) own++; else through++;
                if (hit != cat.OnCat(new Point(x, y))) wrong++;
            }
        Check(own is > 3 and < 60 && wrong == 0, $"everywhere else the page answers ({through} points pass through, {own} are the cat)");
        // Put a real button right under the cat (drawn there for this check only), and click.
        GoTo("TasksTab");
        Until(() => b.State == CatState.Sit, 90);
        var clean = Named<Button>("CleanerBtn");
        var belly = Belly();
        var offset = cat.TranslatePoint(belly, clean);
        clean.RenderTransform = new TranslateTransform(offset.X - clean.ActualWidth / 2, offset.Y - clean.ActualHeight / 2);
        var raised = new List<UIElement>();
        for (DependencyObject d = clean; d != null && d != tabs; d = VisualTreeHelper.GetParent(d)) if (d is UIElement u) { Panel.SetZIndex(u, 9); raised.Add(u); }
        w.UpdateLayout();
        bool IsClean(UIElement e) => e != null && (e == clean || clean.IsAncestorOf(e));
        cat.Visibility = Visibility.Hidden;
        Check(IsClean(At(belly)), "without the cat, the mouse would find the button there");
        cat.Visibility = Visibility.Visible;
        var top = At(belly);
        Check(ReferenceEquals(top, cat), "over a button, the cat is what the mouse finds");
        clicks = 0;
        Raise(top);
        Check(clicks == 0 && b.State == CatState.Petted, "a click on the cat pets it and doesn't press the button under it");
        Shoot("petted-over-button");
        cat.PetAt(cat.TranslatePoint(belly, root));
        double from = b.X;
        Check(Until(() => b.State == CatState.Walk, 4) && Until(() => b.State == CatState.Sit, 60) && Math.Abs(b.X - from) >= 60, "then it gets off the button");
        var under = At(clean.TranslatePoint(new Point(clean.ActualWidth / 2, clean.ActualHeight / 2), cat));
        Check(IsClean(under), "and the button answers the mouse again");
        clean.RenderTransform = Transform.Identity;
        foreach (var u in raised) u.ClearValue(Panel.ZIndexProperty);

        // ---------- visits, with nothing pressed ----------
        clicks = 0;
        void Visit(string tab, CatSpot spot, string picture)
        {
            Check(spot != null, $"{tab}: found something to visit ({spot?.Kind})");
            Until(() => b.State == CatState.Sit, 90);
            spot.Element.TryGetTarget(out var e);
            var place = (e.RenderSize, e.TranslatePoint(new Point(), root), e.RenderTransform, e.Opacity);
            bool swiped = false;
            void Hit(CatSpot s) => swiped = s == spot;
            b.Batted += Hit;
            b.Visit(spot, CatState.Bat);
            Check(Until(() => b.State == CatState.Bat, 120), $"reaches the {spot.Kind}, standing at {b.X:0},{b.Y:0}");
            Until(() => swiped, 3);
            cat.Advance(0.1); cat.Advance(0.1);
            Shoot(picture);
            b.Batted -= Hit;
            Check(swiped && place == (e.RenderSize, e.TranslatePoint(new Point(), root), e.RenderTransform, e.Opacity), $"swipes at it; the real {spot.Kind} hasn't changed");
        }
        CatSpot Find(CatSpotKind kind, bool inPage = false) => Spots().FirstOrDefault(s => s.Kind == kind && (!inPage || s.Bounds.Bottom < b.Floor));
        GoTo("ChatTab"); cat.Advance(0.1);
        Visit("Chat", Find(CatSpotKind.ChatBar), "visit-chatbar");
        Visit("Chat", Find(CatSpotKind.Button, inPage: true), "visit-button");
        Visit("Chat", Find(CatSpotKind.Character, inPage: true), "visit-character");
        GoTo("TasksTab"); cat.Advance(0.1);
        Visit("Tasks", Find(CatSpotKind.Button, inPage: true), "visit-tasks-button");
        GoTo("OverviewTab");
        w.RefreshNow();
        Check(WaitFor(() => Find(CatSpotKind.Chart, inPage: true) != null, 10), "the activity chart's bars are spots");
        cat.Advance(0.1);
        var column = Find(CatSpotKind.Chart, inPage: true);
        Visit("Overview", column, "visit-chart");
        Check(b.Host == column, "on top of a bar of the chart");
        Check(clicks == 0, "no control was pressed by any of that");

        // ---------- off and back, pages ----------
        foreach (var tab in new[] { "TasksTab", "ReviewTab", "OrchestratorTab", "OverviewTab", "AppearanceTab", "ChatTab" })
        {
            GoTo(tab == "ChatTab" ? "TasksTab" : "ChatTab");   // so it's a real change of page
            b.Leave(b.X < cat.ActualWidth / 2 ? -1 : 1);
            Check(Until(() => !b.Visible, 120), $"walks off the edge before {tab}");
            GoTo(tab);
            Check(Until(() => b.Visible && b.X > 0 && b.X < cat.ActualWidth, 6), $"walks back in on {tab} within seconds");
            GoTo(tab == "ChatTab" ? "TasksTab" : "ChatTab");
            cat.Advance(0.1);
            Check(b.Visible, "and is still there on the next page");
        }

        // ---------- resize, hiding, animations off ----------
        GoTo("ChatTab");
        w.Width = 900; w.Height = 560; w.UpdateLayout(); Wait(0.7);
        Until(() => b.State == CatState.Sit, 90);
        Check(b.X > 0 && b.X < cat.ActualWidth && b.Y <= cat.ActualHeight, "stays in view in a smaller window");
        w.Width = 1280; w.Height = 800; w.UpdateLayout();
        w.WindowState = WindowState.Minimized;
        Check(WaitFor(() => !cat.Running, 3), "stops while minimized");
        w.WindowState = WindowState.Normal;
        Check(WaitFor(() => cat.Running, 3), "and runs again after");
        w.Hide();
        Check(WaitFor(() => !cat.Running, 3), "stops while in the tray");
        w.Show();
        Check(WaitFor(() => cat.Running, 3), "and runs again when it's back");
        cat.Animations = false;
        cat.Advance(0.1);
        double still = b.X;
        for (int i = 0; i < 300; i++) cat.Advance(0.1);
        Check(b.State == CatState.Sit && b.X == still, "with animations off it just sits");
        cat.Animations = null;
        void Scale(double to)
        {
            VisualTreeHelper.SetRootDpi(w, new DpiScale(to, to));
            typeof(CatLayer).GetMethod("FitPixels", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(cat, null);
        }
        foreach (var scale in new[] { 1.25, 1.5, 1.75, 2.0, 3.0, 1.0 })
        {
            Scale(scale);
            cat.Advance(0);
            Check(VisualTreeHelper.GetDpi(cat).DpiScaleX == scale, $"told the screen is at {scale:P0}");
            Sharp(scale);
        }

        // ---------- settings, through the page's own controls ----------
        GoTo("AppearanceTab");
        var header = Named<CheckBox>("CatOn");
        Named<StackPanel>("CatOptions").BringIntoView(); Wait(0.3);
        RadioButton Choice(string panel, string tag) => Named<UniformGrid>(panel).Children.OfType<RadioButton>().Single(r => (string)r.Tag == tag);
        Choice("CatPattern", "calico").IsChecked = true;
        Choice("CatActivity", "playful").IsChecked = true;
        var box = Named<TextBox>("CatBaseHex");
        box.Text = "ffeedd"; w.CommitCatHex(box);
        box = Named<TextBox>("CatEyesHex");
        box.Text = "nope"; w.CommitCatHex(box);
        Check(Named<TextBlock>("CatError").Visibility == Visibility.Visible && App.Config.Cat.Eyes == "#7BD88F", "a bad color is refused, with a hint");
        box.Text = "#3366FF"; w.CommitCatHex(box);
        Wait(0.2); Shoot("settings");
        Check(AppConfig.Load().Cat is { Pattern: "calico", Activity: "playful", Base: "#FFEEDD", Eyes: "#3366FF", Enabled: true } && b.Activity == "playful", "changes apply and are read back from disk");
        void Press(ButtonBase x) => x.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Press(Named<Panel>("CatCoatButtons").Children.OfType<Button>().ElementAt(1));
        Check(AppConfig.Load().Cat is { Pattern: "tuxedo", Activity: "playful" }, "a ready-made coat keeps the activity level");
        header.IsChecked = false; Press(header);
        Check(!cat.Running && !b.Visible && !AppConfig.Load().Cat.Enabled, "off means gone, and saved");
        header.IsChecked = true; Press(header);
        Check(cat.Running && AppConfig.Load().Cat.Enabled, "and on again");
        Until(() => b.State == CatState.Sit, 90);
        Shoot("tuxedo");

        // ---------- cost ----------
        GoTo("ChatTab");
        ((DispatcherTimer)typeof(MainWindow).GetField("timer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(w)).Stop();   // the 5-second refresh
        double Cpu(double seconds)
        {
            var me = System.Diagnostics.Process.GetCurrentProcess();
            var before = me.TotalProcessorTime;
            Wait(seconds);
            me.Refresh();
            return (me.TotalProcessorTime - before).TotalSeconds / seconds * 100;
        }
        b.Do(CatState.Sit, 999); Wait(1);
        double sitting = Cpu(10);
        b.Do(CatState.Groom, 999);
        double moving = Cpu(10);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 5000; i++) cat.Advance(0.1);
        Console.WriteLine($"  one tick takes {watch.Elapsed.TotalMilliseconds / 5000 * 1000:0} microseconds (there are 5 to 10 a second)");
        cat.Apply(new CatSettings { Enabled = false }); Wait(1);
        double off = Cpu(10);
        Console.WriteLine($"  CPU, % of one core: cat off {off:0.0}, sitting {sitting:0.0}, animating {moving:0.0}");

        // ---------- letting go ----------
        cat.Apply(new CatSettings());
        app.Exiting = true;
        w.Close();
        Check(!cat.Running, "its timer ends with the window");
        Check(faults.Count == 0, "no errors or binding warnings" + (faults.Count == 0 ? "" : ": " + string.Join(" | ", faults)));
    }

    static string Measure(FrameworkElement e) => string.Join(";", Descendants(e).OfType<FrameworkElement>().Where(x => x.IsVisible && x.Name != "").Select(x => $"{x.Name}:{x.ActualWidth:0.##}x{x.ActualHeight:0.##}"));

    static void Raise(UIElement target)
    {
        foreach (var (preview, main) in new[] { (Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent), (Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent) })
        {
            var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = preview };
            target.RaiseEvent(e);
            if (!e.Handled) target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = main });
        }
    }

    sealed class SharpVisual : DrawingVisual { public SharpVisual() => VisualBitmapScalingMode = BitmapScalingMode.NearestNeighbor; }

    static IEnumerable<DependencyObject> Descendants(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            yield return c;
            foreach (var x in Descendants(c)) yield return x;
        }
    }

    sealed class Listener : System.Diagnostics.TraceListener
    {
        readonly List<string> into;
        public Listener(List<string> into) => this.into = into;
        public override void Write(string message) { }
        public override void WriteLine(string message) { if (message.Contains("Cat")) into.Add(message); }
    }
}
