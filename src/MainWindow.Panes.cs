using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace SkreetOs
{
    // The Chat tab as a multiplexer (after Kairos IDE's Supervise view): layout presets, dragging a pane's header onto
    // another pane to swap them, zooming one pane to the whole workspace, and pages of up to 6 panes (as many in all as Settings → Maximum agents allows).
    // Every pane stays in PaneGrid all the time; panes that aren't on screen are collapsed, never removed, so their
    // chats, drafts and scroll positions survive. Status changes never move panes or take the keyboard.
    public partial class MainWindow
    {
        const int PanesPerPage = 6;
        const double MinPaneSize = 160;  // splitters stop panes shrinking below this while you drag them

        int page;                        // the page of panes on screen (only more than 6 panes have a second page)
        ChatPane zoomed;                 // the pane filling the workspace, or null. Not saved.
        ChatPane singlePane;             // the pane the Single layout shows
        ChatPane lastFocusedPane;        // the pane that last had the keyboard (Single starts on it)
        bool restoringPanes;             // InitChat is reopening saved panes: stay on the first page

        sealed record PaneLayoutInfo(string Id, string Name, string Tip);

        // Picked from the Ctrl+K palette ("Layout: …", see PaletteLayouts); the tip is the command's subtitle.
        static readonly PaneLayoutInfo[] PaneLayouts =
        {
            new("auto", "Auto", "By how many are open. Drag a header to swap, double-click to zoom"),
            new("single", "Single", "One pane at a time. Switch with the tabs above the pane or Ctrl+K"),
            new("row", "Side by side", "All panes in one row"),
            new("grid", "Grid", "Two columns, more rows as needed"),
            new("columns", "Three columns", "Three columns, more rows as needed"),
            new("main", "Main and side", "The first pane large on the left, the others stacked on the right"),
        };

        static string PaneLayoutId => PaneLayouts.Any(l => l.Id == App.Config.PaneLayout) ? App.Config.PaneLayout : "auto";

        int PageOf(ChatPane p) => Math.Max(0, panes.IndexOf(p)) / PanesPerPage;
        int PageCount => Math.Max(1, (panes.Count + PanesPerPage - 1) / PanesPerPage);

        void InitPanes()
        {
            PaneGrid.PreviewMouseLeftButtonDown += (s, e) => { if (!draggingPane) dragPane = null; };
            PaneGrid.PreviewMouseMove += PaneGrid_PreviewMouseMove;
            PaneGrid.PreviewMouseLeftButtonUp += PaneGrid_PreviewMouseLeftButtonUp;
            PaneGrid.MouseLeave += (s, e) => { if (!draggingPane) dragPane = null; };
            PaneGrid.LostMouseCapture += (s, e) => { if (draggingPane && e.OriginalSource == PaneGrid) EndPaneDrag(drop: false); };
            // Esc cancels a drag, even when something else (the palette, the drawer) also uses Esc.
            AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((s, e) =>
            {
                if (e.Key == Key.Escape && draggingPane) { EndPaneDrag(drop: false); e.Handled = true; }
            }), true);
            UpdatePaneBar();
        }

        // Called by AddPane for each new pane.
        void WirePane(ChatPane pane)
        {
            pane.HeaderPressed += PaneHeaderPressed;
            pane.ZoomToggleRequested += ToggleZoom;
            pane.GotKeyboardFocus += (s, e) => lastFocusedPane = pane;
            // Ctrl+Shift+wheel sizes every pane alike (ChatPane.Scale.cs); sizes are saved with the panes.
            pane.ScaleAllRequested += (p, scale) => ScaleAllPanes(scale);
            pane.ScaleChanged += p => SavePanes();
            pane.VoiceMutedChanged += p => SavePanes();
            pane.StatusActionRequested += PaneStatusAction;   // the status label's menu (MainWindow.StatusMenu.cs)
            pane.TaskBusy = id => panes.Any(p => p.Busy && p.TaskId == id) || Launching(id) || WorktreeBusy(id) != null;
            WatchPaneForOrchestrator(pane);   // what agents do reaches the orchestrator's watcher (MainWindow.Orchestrator.cs)
        }

        void ScaleAllPanes(double scale)
        {
            foreach (var p in panes) p.SetScale(scale, hint: p.IsVisible);
        }

        // The pane Ctrl+0 / Ctrl+plus / Ctrl+minus mean: the one you're typing in, else the one under the mouse,
        // else the one you used last.
        ChatPane ScaleTarget() =>
            panes.FirstOrDefault(p => p.IsKeyboardFocusWithin) ?? panes.FirstOrDefault(p => p.IsMouseOver && p.IsVisible)
            ?? (panes.Contains(lastFocusedPane) ? lastFocusedPane : panes.FirstOrDefault(p => p.IsVisible));

        // Ctrl+0 resets the pane to 100%, Ctrl+plus/minus step it; with Shift, every pane. True when it was a scale key.
        bool HandleScaleKey(KeyEventArgs e)
        {
            if (!ChatTab.IsSelected || (Keyboard.Modifiers & ModifierKeys.Control) == 0 || (Keyboard.Modifiers & ModifierKeys.Alt) != 0) return false;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            int step = key switch
            {
                Key.D0 or Key.NumPad0 => 0,
                Key.OemPlus or Key.Add => 1,
                Key.OemMinus or Key.Subtract => -1,
                _ => int.MinValue
            };
            if (step == int.MinValue || ScaleTarget() is not ChatPane target) return false;
            var next = step == 0 ? 1 : ChatPane.Clamp(target.TextScale + step * ChatPane.ScaleStep);
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) ScaleAllPanes(next);
            else target.SetScale(next);
            return true;
        }

        // Called by RemovePane while the pane is still in the list: drops it from the drag, zoom and Single state.
        void ForgetPane(ChatPane pane)
        {
            if (dragPane == pane || dropTarget == pane) CancelPaneDrag();
            if (zoomed == pane) zoomed = null;
            if (lastFocusedPane == pane) lastFocusedPane = null;
            if (singlePane == pane)
            {
                int i = panes.IndexOf(pane);
                singlePane = i >= 0 && i + 1 < panes.Count ? panes[i + 1] : i > 0 ? panes[i - 1] : null;
            }
        }

        // ---------------- going to a pane ----------------
        // Every "go to this pane" (alerts, palette, status bar, queue window, pane tabs) comes here: the Chat tab, then
        // the pane's page (or the pane itself in Single), un-zooming if another pane is zoomed, then its input.
        void ShowPane(ChatPane p)
        {
            if (p == null || !panes.Contains(p)) return;
            bool tabChanged = Tabs.SelectedItem != ChatTab;
            Tabs.SelectedItem = ChatTab;
            bool moved = RevealPane(p);
            if (moved) LayoutPanes();
            if (!tabChanged && !moved) { p.FocusInput(); return; }
            // Just shown: let it lay out first so the input can take the keyboard.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (panes.Contains(p) && p.Visibility == Visibility.Visible) p.FocusInput();
            }), DispatcherPriority.Input);
        }

        // Makes p the pane on screen without laying out. True when something changed.
        bool RevealPane(ChatPane p)
        {
            bool changed = false;
            if (zoomed != null && zoomed != p) { zoomed = null; changed = true; }
            if (zoomed != null) return changed;  // p is the zoomed pane: already on screen
            if (PaneLayoutId == "single")
            {
                if (singlePane != p) { singlePane = p; changed = true; }
            }
            else if (PageOf(p) != page) { page = PageOf(p); changed = true; }
            return changed;
        }

        void GoToPage(int n)
        {
            if (n < 0 || n >= PageCount) return;
            zoomed = null;
            page = n;
            LayoutPanes();
        }

        // ---------------- zoom ----------------
        void ToggleZoom(ChatPane pane)
        {
            CancelPaneDrag();
            if (!panes.Contains(pane)) return;
            zoomed = zoomed == pane ? null : pane;
            LayoutPanes();
            if (zoomed != null && !zoomed.IsKeyboardFocusWithin)
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (zoomed == pane && pane.Visibility == Visibility.Visible) pane.FocusInput();
                }), DispatcherPriority.Input);
        }

        // ---------------- layout ----------------
        void LayoutPanes()
        {
            CancelPaneDrag();
            // Closed panes, old splitters and the drop hint leave; panes join once and then stay.
            for (int i = PaneGrid.Children.Count - 1; i >= 0; i--)
                if (!(PaneGrid.Children[i] is ChatPane child && panes.Contains(child))) PaneGrid.Children.RemoveAt(i);
            foreach (var p in panes)
                if (!PaneGrid.Children.Contains(p)) PaneGrid.Children.Add(p);
            PaneGrid.RowDefinitions.Clear();
            PaneGrid.ColumnDefinitions.Clear();

            var layout = PaneLayoutId;
            if (zoomed != null && !panes.Contains(zoomed)) zoomed = null;
            page = Math.Clamp(page, 0, PageCount - 1);
            if (layout == "single")
            {
                if (!panes.Contains(singlePane)) singlePane = panes.Skip(page * PanesPerPage).FirstOrDefault() ?? panes.FirstOrDefault();
                if (singlePane != null) page = PageOf(singlePane);
            }

            List<ChatPane> shown =
                zoomed != null ? new List<ChatPane> { zoomed }
                : layout == "single" ? (singlePane == null ? new List<ChatPane>() : new List<ChatPane> { singlePane })
                : panes.Skip(page * PanesPerPage).Take(PanesPerPage).ToList();

            foreach (var p in panes)
            {
                bool on = shown.Contains(p);
                p.Margin = new Thickness(2);
                p.MaxWidth = double.PositiveInfinity;
                p.HorizontalAlignment = HorizontalAlignment.Stretch;
                p.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                Grid.SetRowSpan(p, 1);
                Grid.SetColumnSpan(p, 1);
                if (!on) { Grid.SetRow(p, 0); Grid.SetColumn(p, 0); }
                p.SetCanAddPane(panes.Count < MaxPanes);
                p.SetZoomed(p == zoomed);
            }
            ArrangePanes(shown, zoomed != null ? "single" : layout);
            UpdatePaneBar();
            UpdateAgentLimitSeg();   // MainWindow.AgentLimit.cs
        }

        // Auto: 1 pane fills the space, 2–3 side by side, 4 as 2×2, 5–6 as 3×2.
        void ArrangePanes(List<ChatPane> list, string layout)
        {
            int k = list.Count;
            if (k == 0) return;
            if (layout == "main" && k > 1)
            {
                PaneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62, GridUnitType.Star) });
                PaneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38, GridUnitType.Star) });
                for (int r = 0; r < k - 1; r++) PaneGrid.RowDefinitions.Add(new RowDefinition());
                PlacePane(list[0], 0, 0, k - 1);
                for (int i = 1; i < k; i++) PlacePane(list[i], i - 1, 1, 1);
                AddSplitter(0, 0, k - 1, vertical: true);
                for (int r = 0; r < k - 2; r++) AddSplitter(1, r, 1, vertical: false);
                return;
            }
            int cols = layout switch
            {
                "single" => 1,
                "row" => k,
                "grid" => Math.Min(k, 2),
                "columns" => Math.Min(k, 3),
                _ => k == 4 ? 2 : Math.Min(k, 3)
            };
            int rows = (k + cols - 1) / cols;
            for (int c = 0; c < cols; c++) PaneGrid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int r = 0; r < rows; r++) PaneGrid.RowDefinitions.Add(new RowDefinition());
            for (int i = 0; i < k; i++) PlacePane(list[i], i / cols, i % cols, 1);
            for (int c = 0; c < cols - 1; c++) AddSplitter(c, 0, rows, vertical: true);
            for (int r = 0; r < rows - 1; r++) AddSplitter(0, r, cols, vertical: false);
        }

        static void PlacePane(ChatPane p, int row, int column, int rowSpan)
        {
            Grid.SetRow(p, row);
            Grid.SetColumn(p, column);
            Grid.SetRowSpan(p, rowSpan);
        }

        // A resize handle over the 4px gap after a column (vertical) or row. Sizes reset when the layout is rebuilt
        // (a pane opens or closes, the page or layout changes).
        void AddSplitter(int column, int row, int span, bool vertical)
        {
            var s = new GridSplitter { Style = (Style)PaneGrid.FindResource("PaneSplitter"), ResizeBehavior = GridResizeBehavior.CurrentAndNext };
            if (vertical)
            {
                s.Width = 4;
                s.HorizontalAlignment = HorizontalAlignment.Right;
                s.VerticalAlignment = VerticalAlignment.Stretch;
                s.ResizeDirection = GridResizeDirection.Columns;
                s.Cursor = Cursors.SizeWE;
                Grid.SetRowSpan(s, span);
            }
            else
            {
                s.Height = 4;
                s.VerticalAlignment = VerticalAlignment.Bottom;
                s.HorizontalAlignment = HorizontalAlignment.Stretch;
                s.ResizeDirection = GridResizeDirection.Rows;
                s.Cursor = Cursors.SizeNS;
                Grid.SetColumnSpan(s, span);
            }
            Grid.SetColumn(s, column);
            Grid.SetRow(s, row);
            Panel.SetZIndex(s, 5);
            s.DragStarted += Splitter_DragStarted;
            s.DragCompleted += Splitter_DragCompleted;
            PaneGrid.Children.Add(s);
        }

        void Splitter_DragStarted(object sender, DragStartedEventArgs e)
        {
            foreach (var c in PaneGrid.ColumnDefinitions) c.MinWidth = Math.Min(MinPaneSize, c.ActualWidth);
            foreach (var r in PaneGrid.RowDefinitions) r.MinHeight = Math.Min(MinPaneSize, r.ActualHeight);
        }

        void Splitter_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            foreach (var c in PaneGrid.ColumnDefinitions) c.ClearValue(ColumnDefinition.MinWidthProperty);
            foreach (var r in PaneGrid.RowDefinitions) r.ClearValue(RowDefinition.MinHeightProperty);
        }

        // ---------------- layout commands (Ctrl+K) ----------------
        // The palette's "Layout" group: one row per layout ("Layout: Grid", the current one marked), then zoom or
        // restore, and resetting the sizes the splitters changed. `focus` is the pane that had the keyboard when the
        // palette opened.
        IEnumerable<PaletteEntry> PaletteLayouts(ChatPane focus)
        {
            const string keywords = "layout arrange panes grid columns split view";
            var current = PaneLayoutId;
            foreach (var l in PaneLayouts)
            {
                var id = l.Id;
                yield return new PaletteEntry(new PaletteItem
                {
                    Title = "Layout: " + l.Name,
                    Subtitle = l.Tip,
                    Shortcut = id == current ? "✓ Current" : null,
                    Run = () => { CloseDrawer(); Tabs.SelectedItem = ChatTab; SetPaneLayout(id); }
                }, keywords + (id == current ? " current" : ""));
            }

            if (zoomed != null)
            {
                yield return new PaletteEntry(new PaletteItem
                {
                    Title = "Restore panes",
                    Subtitle = zoomed.PaneName + " is zoomed. Show every pane again",
                    Run = () => { CloseDrawer(); Tabs.SelectedItem = ChatTab; if (zoomed != null) ToggleZoom(zoomed); }
                }, "unzoom zoom restore maximize layout panes");
            }
            else
            {
                var visible = panes.Where(p => p.Visibility == Visibility.Visible).ToList();
                var target = visible.Contains(focus) ? focus : visible.Contains(lastFocusedPane) ? lastFocusedPane : visible.FirstOrDefault();
                if (visible.Count > 1 && target != null)
                    yield return new PaletteEntry(new PaletteItem
                    {
                        Title = "Zoom focused pane",
                        Subtitle = target.PaneName + " fills the workspace. Or double-click its header",
                        Run = () =>
                        {
                            if (!panes.Contains(target) || zoomed != null) return;
                            CloseDrawer();
                            Tabs.SelectedItem = ChatTab;
                            ToggleZoom(target);
                        }
                    }, "zoom maximize focus fill layout pane");
            }

            // Splitters exist while two or more panes are on screen; rebuilding the layout gives every row and column its default share.
            if (zoomed == null && PaneGrid.Children.OfType<GridSplitter>().Any())
                yield return new PaletteEntry(new PaletteItem
                {
                    Title = "Reset pane sizes",
                    Subtitle = "Undo dragging the gaps between panes",
                    Run = () => { CloseDrawer(); Tabs.SelectedItem = ChatTab; LayoutPanes(); }
                }, "reset sizes splitter resize equal layout panes");
        }

        void SetPaneLayout(string id)
        {
            if (id == "single")
            {
                // Single starts on the pane you're in (or were last in), else the first one on screen.
                var visible = panes.Where(p => p.Visibility == Visibility.Visible).ToList();
                singlePane = visible.FirstOrDefault(p => p.IsKeyboardFocusWithin)
                          ?? (visible.Contains(lastFocusedPane) ? lastFocusedPane : null)
                          ?? visible.FirstOrDefault();
            }
            zoomed = null;
            App.Config.PaneLayout = id;
            try { App.Config.Save(); } catch { }
            LayoutPanes();
        }

        // ---------------- the bar above the panes ----------------
        string paneBarSig;

        // Page tabs (more than 6 panes) or pane tabs (Single); collapsed when there are neither, so the panes get the
        // full height. Rebuilt only when something it shows changes.
        void UpdatePaneBar()
        {
            if (PaneTabs == null) return;
            bool single = PaneLayoutId == "single" && panes.Count > 1;
            bool paged = !single && PageCount > 1;
            PaneBar.Visibility = single || paged ? Visibility.Visible : Visibility.Collapsed;
            var current = zoomed ?? singlePane;
            var sig = single ? "single|" + string.Join("|", panes.Select(p => p.Number + "/" + p.PaneName + "/" + p.Tone + "/" + p.ChatTitle + "/" + (p == current)))
                    : paged ? "pages|" + page + "|" + string.Join("|", Enumerable.Range(0, PageCount).Select(i => PageTone(i) + "/" + PanesOnPage(i).Count))
                    : "";
            if (sig == paneBarSig) return;
            paneBarSig = sig;

            PaneTabs.Children.Clear();
            var style = (Style)PaneTabs.FindResource("PaneTab");
            if (single)
            {
                foreach (var p in panes)
                {
                    var target = p;
                    PaneTabs.Children.Add(PaneTab(style, p.Tone, p.PaneName, null, p == current,
                        Tones.Label(p.Tone) + " · " + p.ChatTitle, () => ShowPane(target)));
                }
            }
            else if (paged)
            {
                for (int i = 0; i < PageCount; i++)
                {
                    var n = i;
                    var onPage = PanesOnPage(i);
                    var tone = PageTone(i);
                    bool dot = tone == AgentTone.Working || Tones.CallsForYou(tone);
                    var tip = $"Panes {i * PanesPerPage + 1} to {i * PanesPerPage + onPage.Count}" + (dot ? " · " + Tones.Label(tone) : "");
                    PaneTabs.Children.Add(PaneTab(style, dot ? tone : (AgentTone?)null, "Page " + (i + 1), onPage.Count.ToString(), i == page, tip, () => GoToPage(n)));
                }
            }
        }

        List<ChatPane> PanesOnPage(int n) => panes.Skip(n * PanesPerPage).Take(PanesPerPage).ToList();

        // The most urgent status among a page's panes.
        AgentTone PageTone(int n) => PanesOnPage(n).Select(p => p.Tone).OrderBy(Tones.Rank).DefaultIfEmpty(AgentTone.Idle).First();

        RadioButton PaneTab(Style style, AgentTone? dot, string text, string count, bool selected, string tip, Action click)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (dot != null)
                row.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Tones.Brush(dot.Value), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = text, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            if (count != null)
                row.Children.Add(new TextBlock { Text = count, Foreground = Res("Faint"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            var tab = new RadioButton { Style = style, Content = row, IsChecked = selected, GroupName = "PaneBarTabs", ToolTip = tip };
            AutomationProperties.SetName(tab, text + (count != null ? $", {count} panes" : "") + (dot != null ? ", " + Tones.Label(dot.Value) : ""));
            tab.Click += (_, _) => click();
            return tab;
        }

        // ---------------- drag to swap ----------------
        // Press on a header, move past the drag threshold, drop on another pane: the two swap places. Only their spots in
        // the grid (and the saved order) change; the chats keep running. Esc cancels.
        ChatPane dragPane, dropTarget;
        Point dragStart;
        bool draggingPane;
        Border dropHint;

        void PaneHeaderPressed(ChatPane pane, MouseButtonEventArgs e)
        {
            if (draggingPane || zoomed != null || !panes.Contains(pane)) return;
            if (panes.Count(p => p.Visibility == Visibility.Visible) < 2) return;   // nothing to swap with
            dragPane = pane;
            dragStart = e.GetPosition(PaneGrid);
        }

        void PaneGrid_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (dragPane == null) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                if (draggingPane) EndPaneDrag(drop: false); else dragPane = null;
                return;
            }
            var pos = e.GetPosition(PaneGrid);
            if (!draggingPane)
            {
                if (Math.Abs(pos.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(pos.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                draggingPane = true;
                if (!PaneGrid.CaptureMouse()) { draggingPane = false; dragPane = null; return; }
                dragPane.Opacity = 0.6;
                PaneGrid.Cursor = Cursors.SizeAll;
            }
            UpdateDropTarget(pos);
            e.Handled = true;
        }

        void PaneGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (dragPane == null) return;
            if (!draggingPane) { dragPane = null; return; }   // a click, not a drag
            e.Handled = true;
            EndPaneDrag(drop: true);
        }

        void UpdateDropTarget(Point pos)
        {
            ChatPane hit = null;
            foreach (var p in panes)
            {
                if (p == dragPane || p.Visibility != Visibility.Visible) continue;
                if (new Rect(p.TranslatePoint(new Point(0, 0), PaneGrid), p.RenderSize).Contains(pos)) { hit = p; break; }
            }
            if (hit == dropTarget) return;
            dropTarget = hit;
            if (hit == null) { HideDropHint(); return; }

            dropHint ??= new Border
            {
                Background = Res("AccentSoft"), BorderBrush = Res("Accent"), BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(8), IsHitTestVisible = false,
                Child = new Border
                {
                    Background = Res("Card"), CornerRadius = (CornerRadius)FindResource("RadiusPill"), Padding = new Thickness(12, 4, 12, 5),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = "Drop to swap", Foreground = Res("AccentText"), FontWeight = FontWeights.SemiBold }
                }
            };
            Grid.SetRow(dropHint, Grid.GetRow(hit));
            Grid.SetColumn(dropHint, Grid.GetColumn(hit));
            Grid.SetRowSpan(dropHint, Grid.GetRowSpan(hit));
            Grid.SetColumnSpan(dropHint, Grid.GetColumnSpan(hit));
            dropHint.Margin = hit.Margin;
            Panel.SetZIndex(dropHint, 10);
            if (!PaneGrid.Children.Contains(dropHint)) PaneGrid.Children.Add(dropHint);
        }

        void HideDropHint()
        {
            if (dropHint != null) PaneGrid.Children.Remove(dropHint);
        }

        void CancelPaneDrag()
        {
            if (dragPane != null || draggingPane) EndPaneDrag(drop: false);
        }

        void EndPaneDrag(bool drop)
        {
            var source = dragPane;
            var target = dropTarget;
            bool wasDragging = draggingPane;
            dragPane = null; dropTarget = null; draggingPane = false;   // cleared first: releasing capture re-enters via LostMouseCapture
            HideDropHint();
            source?.ClearValue(UIElement.OpacityProperty);
            PaneGrid.ClearValue(CursorProperty);
            if (PaneGrid.IsMouseCaptured) PaneGrid.ReleaseMouseCapture();
            if (!drop || !wasDragging || source == null || target == null) return;
            int a = panes.IndexOf(source), b = panes.IndexOf(target);
            if (a < 0 || b < 0 || a == b) return;
            (panes[a], panes[b]) = (panes[b], panes[a]);
            LayoutPanes();
            SavePanes();
        }
    }
}
