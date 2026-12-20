using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SkreetOs
{
    enum CatSpotKind { None, ChatBar, Chart, Character, Button }

    // Marks an element the cat may visit: local:CatSpots.Kind="ChatBar" in XAML, or CatSpots.SetKind in code. Only marked
    // elements are looked at, so finding the spots never walks the window's whole tree. They are held weakly.
    static class CatSpots
    {
        public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached("Kind", typeof(CatSpotKind), typeof(CatSpots),
            new PropertyMetadata(CatSpotKind.None, (d, e) => Mark(d as FrameworkElement, (CatSpotKind)e.NewValue)));
        public static void SetKind(DependencyObject d, CatSpotKind kind) => d.SetValue(KindProperty, kind);
        public static CatSpotKind GetKind(DependencyObject d) => (CatSpotKind)d.GetValue(KindProperty);

        static readonly List<CatSpot> all = new();

        static void Mark(FrameworkElement element, CatSpotKind kind)
        {
            if (element == null) return;
            lock (all)
            {
                all.RemoveAll(s => !s.Element.TryGetTarget(out var e) || e == element);
                if (kind != CatSpotKind.None) all.Add(new CatSpot { Kind = kind, Gone = true, Element = new WeakReference<FrameworkElement>(element) });
            }
        }

        // The marked elements that are in view under root right now, with their places measured.
        public static List<CatSpot> InView(FrameworkElement layer, FrameworkElement root)
        {
            lock (all)
            {
                all.RemoveAll(s => !s.Element.TryGetTarget(out _));
                return all.Where(s => Measure(s, layer, root)).ToList();
            }
        }

        // Brings one spot's place up to date. It's gone when hidden, on another page, or its top is scrolled out of view.
        public static bool Measure(CatSpot s, FrameworkElement layer, FrameworkElement root)
        {
            s.Gone = true;
            if (!s.Element.TryGetTarget(out var e) || !e.CheckAccess() || !e.IsVisible || e.ActualWidth < 8 || e.ActualHeight < 4 || !root.IsAncestorOf(e)) return false;
            var r = e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            for (var p = VisualTreeHelper.GetParent(e); p != null && p != root; p = VisualTreeHelper.GetParent(p))
            {
                if (p is not FrameworkElement f || !(f.ClipToBounds || f is ScrollContentPresenter)) continue;
                var view = f.TransformToAncestor(root).TransformBounds(new Rect(f.RenderSize));
                if (r.Top < view.Top - 1 || r.Top > view.Bottom - 4) return false;
                r.Intersect(view);
                if (r.IsEmpty || r.Width < 8) return false;
            }
            var origin = layer.TransformToAncestor(root).Transform(new Point());
            r.Offset(-origin.X, -origin.Y);
            s.Bounds = r;
            s.Gone = false;
            return true;
        }
    }

    // The cat: one see-through layer over the whole window (MainWindow.xaml), above every page. It takes no space, no focus
    // and no mouse input, except on the cat's own pixels: a click there pets it and goes no further. One timer drives
    // everything, slower while the cat rests and stopped while the window is hidden or minimized. Moving the cat only moves
    // a drawn visual, so nothing is laid out or drawn again.
    sealed class CatLayer : FrameworkElement
    {
        sealed class Drawn : DrawingVisual
        {
            // RenderOptions' attached properties do nothing on a plain visual; its own ones keep the pixels sharp.
            public void KeepPixels() { VisualBitmapScalingMode = BitmapScalingMode.NearestNeighbor; VisualEdgeMode = EdgeMode.Aliased; }
            protected override HitTestResult HitTestCore(PointHitTestParameters p) => null;   // the layer decides (its HitTestCore)
            protected override GeometryHitTestResult HitTestCore(GeometryHitTestParameters p) => null;
        }

        const double ArtSize = 2.4;   // how big one of the cat's pixels is, in DIPs (CatBrain.Wide and Tall go with it)

        readonly ContainerVisual visuals = new();
        readonly Drawn cat = new(), copy = new();
        readonly uint[] pixels = new uint[CatSprite.Width * CatSprite.Height];
        readonly WriteableBitmap bitmap = new(CatSprite.Width, CatSprite.Height, 96, 96, PixelFormats.Bgra32, null);
        readonly DispatcherTimer timer = new(DispatcherPriority.Background);
        readonly System.Diagnostics.Stopwatch clock = new();
        readonly CatBrain brain;

        Window window;
        FrameworkElement root, floor;
        CatCoat coat = new(new CatSettings());
        CatFrame? drawn;
        double dpi = 1;   // the screen's scale
        Size size = new(CatSprite.Width * ArtSize, CatSprite.Height * ArtSize);   // the whole drawing, in DIPs
        double lastTick, lastScan = -10, lastTop;
        Size lastSize;
        bool on, rescan = true, sceneChanged;

        // The swiped copy of an element: where it started and how it's going.
        bool copying, knocked;
        double copyAge, copyX, copyY;
        readonly RotateTransform copySpin = new();

        public CatLayer() : this(new CatBrain()) { }
        internal CatLayer(CatBrain brain)
        {
            this.brain = brain;
            Focusable = false;
            ClipToBounds = true;
            cat.KeepPixels();
            copy.Transform = copySpin;
            visuals.Children.Add(copy);
            visuals.Children.Add(cat);
            AddVisualChild(visuals);
            brain.Batted += Swipe;
            timer.Tick += (_, _) => Tick();
            SizeChanged += (_, _) => rescan = true;
            IsVisibleChanged += (_, _) => Run();
            Loaded += (_, _) => Attach();
            Unloaded += (_, _) => Detach();
        }

        internal CatBrain Brain => brain;
        internal bool Running => timer.IsEnabled;
        internal Size DrawnSize => size;
        internal Vector DrawnAt => cat.Offset;
        internal bool ShowsCopy => copying;
        internal bool? Animations { get; set; }   // checks set this instead of changing Windows' own setting

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => visuals;
        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => null;   // decoration only

        // root: what spots are looked for in. floor: the bar along the bottom whose top edge the cat walks on.
        public void Use(FrameworkElement root, FrameworkElement floor) { this.root = root; this.floor = floor; }

        public void Apply(CatSettings s)
        {
            coat = new CatCoat(s);
            drawn = null;
            brain.Activity = s.Activity;
            if (on && !s.Enabled) { brain.PutAway(); EndCopy(); }
            on = s.Enabled;
            Run();
            Show();
        }

        // Another page is showing: look at it soon, and have the cat turn up there.
        public void SceneChanged() { rescan = sceneChanged = true; EndCopy(); }

        // ---------- running only when it can be seen ----------

        void Attach()
        {
            if (window != null) return;
            window = Window.GetWindow(this);
            if (window == null) return;
            window.StateChanged += Window_Changed;
            window.Closed += Window_Closed;
            FitPixels();
            LayoutUpdated += Layout_Updated;
            Run();
        }

        void Detach()
        {
            timer.Stop();
            LayoutUpdated -= Layout_Updated;
            if (window == null) return;
            window.StateChanged -= Window_Changed;
            window.Closed -= Window_Closed;
            window = null;
        }

        void Window_Changed(object sender, EventArgs e) => Run();
        void Window_Closed(object sender, EventArgs e) => Detach();

        void Run()
        {
            bool run = on && window != null && root != null && IsVisible && window.WindowState != WindowState.Minimized;
            if (run == timer.IsEnabled) return;
            if (!run) { timer.Stop(); clock.Stop(); return; }
            clock.Start();
            lastTick = clock.Elapsed.TotalSeconds;
            rescan = true;
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Start();
        }

        // Comes after every layout and before the frame is drawn, so the cat is never seen pushed along with the page.
        void Layout_Updated(object sender, EventArgs e)
        {
            if (!timer.IsEnabled || !window.IsAncestorOf(this)) return;
            double top = TransformToAncestor(window).Transform(new Point()).Y, pushed = top - lastTop;
            lastTop = top;
            MeasureWorld();
            if (RenderSize != lastSize)
            {
                lastSize = RenderSize;
                foreach (var s in brain.Spots) CatSpots.Measure(s, this, root);
            }
            else MeasureInUse();
            brain.Reflow(pushed);
            Show();
        }

        void MeasureWorld()
        {
            brain.Width = ActualWidth;
            brain.Floor = ActualHeight - (floor?.ActualHeight ?? 0);
        }

        void MeasureInUse()
        {
            if (brain.Host != null) CatSpots.Measure(brain.Host, this, root);
            if (brain.Landing != null) CatSpots.Measure(brain.Landing, this, root);
            if (brain.Heading != null && brain.Heading != brain.Host) CatSpots.Measure(brain.Heading, this, root);
        }

        void Tick()
        {
            double now = clock.Elapsed.TotalSeconds, dt = now - lastTick;
            lastTick = now;
            Advance(dt);
            var every = TimeSpan.FromMilliseconds(brain.Animating || copying ? 100 : 200);
            if (timer.Interval != every) timer.Interval = every;
        }

        internal void Advance(double dt)
        {
            if (ActualWidth < 100 || ActualHeight < 100) return;
            // Windows Settings → Accessibility → Visual effects → Animation effects
            brain.Still = !(Animations ?? SystemParameters.ClientAreaAnimation);
            MeasureWorld();
            brain.Pointer = window is { IsMouseOver: true } ? Mouse.GetPosition(this) : null;
            // Everything in view at most twice a second; in between only the spots in use are measured again.
            double now = clock.Elapsed.TotalSeconds;
            if (rescan && now - lastScan > 0.5 || now - lastScan > 2)
            {
                rescan = false;
                lastScan = now;
                brain.Spots = CatSpots.InView(this, root);
                if (sceneChanged) { sceneChanged = false; brain.SceneChanged(); }
            }
            MeasureInUse();
            brain.Tick(dt);
            MoveCopy(dt);
            Show();
        }

        // ---------- drawing ----------

        void FitPixels()
        {
            dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            // A whole number of screen pixels over all. Nearest-neighbor then makes some of the cat's pixels one screen pixel
            // wider than others, but never blends two colors, so it stays sharp at this size on any screen.
            size = new Size(Math.Round(CatSprite.Width * ArtSize * dpi) / dpi, Math.Round(CatSprite.Height * ArtSize * dpi) / dpi);
            using var dc = cat.RenderOpen();
            dc.DrawImage(bitmap, new Rect(size));
        }

        protected override void OnDpiChanged(DpiScale from, DpiScale to)
        {
            base.OnDpiChanged(from, to);
            FitPixels();
            rescan = true;
        }

        void Show()
        {
            cat.Opacity = on && brain.Visible ? 1 : 0;
            if (cat.Opacity == 0) return;
            var frame = brain.Frame;
            if (drawn != frame)
            {
                drawn = frame;
                CatSprite.Paint(pixels, frame, coat);
                bitmap.WritePixels(new Int32Rect(0, 0, CatSprite.Width, CatSprite.Height), pixels, CatSprite.Width * 4, 0);
            }
            var at = Snap(new Point(brain.X - size.Width / 2, brain.Y - size.Height));
            if (cat.Offset != at) cat.Offset = at;
        }

        // Onto the screen's pixel grid, wherever the layer itself starts.
        Vector Snap(Point p)
        {
            var o = window != null && window.IsAncestorOf(this) ? TransformToAncestor(window).Transform(new Point()) : new Point();
            return new Vector(Math.Round((p.X + o.X) * dpi) / dpi - o.X, Math.Round((p.Y + o.Y) * dpi) / dpi - o.Y);
        }

        // ---------- the swiped copy ----------

        // A picture of the element, drawn on this layer, wobbles or gets knocked off. The element itself is never changed.
        void Swipe(CatSpot spot)
        {
            if (!spot.Element.TryGetTarget(out var e) || !CatSpots.Measure(spot, this, root)) return;
            var area = new Rect(0, 0, spot.Bounds.Width, spot.Bounds.Height);
            if (area.Width > 220 || area.Height > 160) return;   // too big to push about
            var picture = new DrawingVisual();
            using (var dc = picture.RenderOpen()) dc.DrawRectangle(new VisualBrush(e) { Stretch = Stretch.Fill }, null, area);
            var image = new RenderTargetBitmap((int)Math.Ceiling(area.Width * dpi), (int)Math.Ceiling(area.Height * dpi), 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            image.Render(picture);
            image.Freeze();
            using (var dc = copy.RenderOpen()) dc.DrawImage(image, area);
            copying = true;
            copyAge = 0; copyX = spot.Bounds.Left; copyY = spot.Bounds.Top;
            knocked = Random.Shared.Next(2) == 0;
            copySpin.CenterX = area.Width / 2; copySpin.CenterY = area.Height;
            MoveCopy(0);
        }

        void MoveCopy(double dt)
        {
            if (!copying) return;
            copyAge += dt;
            double gone = copyAge / 1.1;
            if (gone >= 1) { EndCopy(); return; }
            copy.Opacity = 0.85 * (1 - gone);
            copy.Offset = knocked ? new Vector(copyX + brain.Facing * 70 * copyAge, copyY - 60 * copyAge + 220 * copyAge * copyAge) : new Vector(copyX, copyY);
            copySpin.Angle = knocked ? brain.Facing * 110 * copyAge : 6 * Math.Sin(copyAge * 20) * (1 - gone);
        }

        void EndCopy()
        {
            if (!copying) return;
            copying = false;
            using (copy.RenderOpen()) { }   // lets the picture go
        }

        // ---------- the mouse ----------

        // Only the cat's own pixels answer; everywhere else the layer isn't there.
        protected override HitTestResult HitTestCore(PointHitTestParameters hit) => OnCat(hit.HitPoint) ? new PointHitTestResult(this, hit.HitPoint) : null;
        protected override GeometryHitTestResult HitTestCore(GeometryHitTestParameters hit) => null;

        internal bool OnCat(Point p)
        {
            if (!on || !brain.Visible) return false;
            int x = (int)Math.Floor((p.X - cat.Offset.X) / size.Width * CatSprite.Width), y = (int)Math.Floor((p.Y - cat.Offset.Y) / size.Height * CatSprite.Height);
            return x >= 0 && y >= 0 && x < CatSprite.Width && y < CatSprite.Height && pixels[y * CatSprite.Width + x] != CatCoat.Clear;
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            e.Handled = true;   // never reaches what's underneath
            if (e.ChangedButton == MouseButton.Left) PetAt(e.GetPosition(root));
        }

        protected override void OnMouseUp(MouseButtonEventArgs e) => e.Handled = true;

        // On a control the cat moves off afterwards, so it's never in the way twice.
        internal void PetAt(Point inRoot) { brain.Pet(scoot: IsControl(Under(inRoot))); Show(); }

        // The wheel isn't for the cat: hand it on, so a list under it still scrolls.
        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            if (e.Handled || Under(e.GetPosition(root)) is not { } under) return;
            e.Handled = true;
            var preview = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = PreviewMouseWheelEvent };
            under.RaiseEvent(preview);
            if (!preview.Handled) under.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        }

        UIElement Under(Point inRoot)
        {
            DependencyObject found = null;
            VisualTreeHelper.HitTest(root,
                d => d == this || d is UIElement u && !(u.IsHitTestVisible && u.IsVisible) ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
                r => { found = r.VisualHit; return HitTestResultBehavior.Stop; }, new PointHitTestParameters(inRoot));
            while (found != null && found is not UIElement) found = VisualTreeHelper.GetParent(found);
            return found as UIElement;
        }

        static bool IsControl(DependencyObject d)
        {
            for (; d != null; d = VisualTreeHelper.GetParent(d))
                if (d is ButtonBase or TextBoxBase or ComboBox or RangeBase) return true;
            return false;
        }
    }
}
