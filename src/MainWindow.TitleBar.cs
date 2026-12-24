using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SkreetOs
{
    // SkreetOs draws its own title bar (MainWindow.xaml, "TitleBar"). It stays hidden until the mouse reaches the top
    // edge of the window, from anywhere: the cursor is polled, so it works whether or not SkreetOs has focus.
    // It slides down (pushing the page down), and slides back up 3 seconds after the mouse leaves it.
    public partial class MainWindow
    {
        const double BarHeight = 32;
        const double EdgeZone = 6;                                   // how close to the top edge reveals the bar (DIPs)
        static readonly TimeSpan HideAfter = TimeSpan.FromSeconds(3);
        static readonly Duration Slide = new Duration(TimeSpan.FromMilliseconds(180));

        readonly DispatcherTimer barTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        bool barShown;
        DateTime barLastHover;

        void InitTitleBar()
        {
            TitleIcon.Source = Icon;
            ShowProfile();
            ShowRailPin();
            // Each sidebar row names its page in CommandParameter ("ChatTab"…); the current one gets Tag "current" (styled).
            // Nested tab controls (Agents' sections) bubble their own SelectionChanged; only the page switch counts.
            Tabs.SelectionChanged += (s, e) => { if (e.OriginalSource == Tabs) MarkCurrentPage(); };
            Loaded += (_, _) => MarkCurrentPage();
            barTimer.Tick += (_, _) => CheckTitleBar();
            barTimer.Start();
            StateChanged += (_, _) => FitMaximized();
            SourceInitialized += (_, _) => FitMaximized();
        }

        // The profile in the window's title, the title bar and the badge in the right sidebar. Work has its own colour.
        void ShowProfile()
        {
            var name = Profiles.Name(Profiles.Current);
            Title = TitleName.Text = App.TitleText;
            ProfileBadgeText.Text = name;
            bool work = Profiles.Current == Profile.Work;
            ProfileBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, work ? "WarningSoft" : "AccentSoft");
            ProfileBadgeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, work ? "Warning" : "AccentText");
            ProfileBadge.ToolTip = $"This SkreetOs is {name}. It only holds {name} accounts, agents, chats, tasks, settings and history.";
            System.Windows.Automation.AutomationProperties.SetName(ProfileBadgeText, "Profile: " + name);
        }

        // The page sidebar on the right (MainWindow.xaml, "SideBar") works the same way from the right edge.
        const double SideWidth = 208;
        bool sideShown;
        DateTime sideLastHover;

        // The task queue on the left (MainWindow.xaml, "TaskRail") is its mirror image, from the left edge.
        const double RailWidth = 272;
        bool railShown;
        DateTime railLastHover;
        bool railPinned = App.Config.Tasks.RailPinned;

        // The pin keeps the task queue out; unpinning brings back hide-on-leave (3 seconds after the mouse leaves).
        void RailPin_Click(object sender, RoutedEventArgs e)
        {
            railPinned = !railPinned;
            App.Config.Tasks.RailPinned = railPinned;
            try { App.Config.Save(); } catch { }
            ShowRailPin();
            railLastHover = DateTime.UtcNow;
            if (railPinned && !railShown) SetTaskRail(true);
        }

        void ShowRailPin()
        {
            RailPinBtn.Content = railPinned ? "" : "";   // Unpin : Pin
            RailPinBtn.ToolTip = railPinned ? "Unpin sidebar" : "Pin sidebar";
            System.Windows.Automation.AutomationProperties.SetName(RailPinBtn, railPinned ? "Unpin sidebar" : "Pin sidebar");
        }

        void SetTaskRail(bool show)
        {
            railShown = show;
            TaskRail.BeginAnimation(WidthProperty, new DoubleAnimation(show ? RailWidth : 0, Slide)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        void CheckTitleBar()
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !GetCursorPos(out var pt)) return;

            bool overTop = false, overSide = false, overLeft = false;
            // Only when the cursor is actually over SkreetOs, not over another window covering its edge.
            if (GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */) == hwnd)
            {
                var p = WindowRoot.PointFromScreen(new Point(pt.X, pt.Y));
                double w = WindowRoot.ActualWidth, h = WindowRoot.ActualHeight;
                bool across = p.X >= 0 && p.X <= w;
                overTop = across && p.Y >= -EdgeZone && p.Y <= (barShown ? BarHeight + 2 : EdgeZone);
                bool down = p.Y >= 0 && p.Y <= h;
                overSide = down && p.X <= w + EdgeZone && p.X >= w - (sideShown ? SideWidth + 2 : EdgeZone);
                overLeft = down && p.X >= -EdgeZone && p.X <= (railShown ? RailWidth + 2 : EdgeZone);
            }

            var now = DateTime.UtcNow;
            if (overTop) barLastHover = now;
            if (overTop && !barShown) SetTitleBar(true);
            else if (!overTop && barShown && now - barLastHover >= HideAfter) SetTitleBar(false);

            if (overSide) sideLastHover = now;
            if (overSide && !sideShown) SetSideBar(true);
            else if (!overSide && sideShown && now - sideLastHover >= HideAfter) SetSideBar(false);

            // The task queue also stays out while you use it: a card's menu, a rename or a drag (MainWindow.Tasks.cs),
            // and for as long as it's pinned.
            if (overLeft || railPinned || taskMenuOpen || pickingWaits || renaming != null || taskDragging) railLastHover = now;
            if (railPinned && !railShown) SetTaskRail(true);
            if (overLeft && !railShown) SetTaskRail(true);
            else if (!overLeft && railShown && now - railLastHover >= HideAfter) SetTaskRail(false);
        }

        void SetSideBar(bool show)
        {
            sideShown = show;
            SideBar.BeginAnimation(WidthProperty, new DoubleAnimation(show ? SideWidth : 0, Slide)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        void SetTitleBar(bool show)
        {
            barShown = show;
            TitleBar.BeginAnimation(HeightProperty, new DoubleAnimation(show ? BarHeight : 0, Slide)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            // Windows treats the bar as a real caption while it's shown: drag, snap, double-click to maximize, Alt+Space.
            Chrome.CaptionHeight = show ? BarHeight + WindowRoot.Margin.Top : 0;
        }

        // A maximized borderless window hangs past the screen edge by its resize frame; pad it back in.
        void FitMaximized()
        {
            if (WindowState == WindowState.Maximized)
            {
                var dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
                var frame = (GetSystemMetrics(32 /* SM_CXSIZEFRAME */) + GetSystemMetrics(92 /* SM_CXPADDEDBORDER */)) * dpi;
                WindowRoot.Margin = new Thickness(frame);
            }
            else WindowRoot.Margin = new Thickness(0);
            MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
            MaxBtn.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
            if (barShown) Chrome.CaptionHeight = BarHeight + WindowRoot.Margin.Top;
        }

        void MarkCurrentPage()
        {
            foreach (var row in FindVisualRows(SideBar))
                if (row.CommandParameter is string name)
                    row.Tag = FindName(name) == Tabs.SelectedItem ? "current" : null;
        }

        // The sidebar's buttons, from the logical tree (it exists before the window is shown).
        static System.Collections.Generic.IEnumerable<System.Windows.Controls.Button> FindVisualRows(DependencyObject root)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root))
            {
                if (child is not DependencyObject d) continue;
                if (d is System.Windows.Controls.Button b) yield return b;
                foreach (var inner in FindVisualRows(d)) yield return inner;
            }
        }

        void CaptionMin_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
        void CaptionMax_Click(object sender, RoutedEventArgs e)
        {
            if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
            else SystemCommands.MaximizeWindow(this);
        }
        void CaptionClose_Click(object sender, RoutedEventArgs e) => Close();

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    }
}
