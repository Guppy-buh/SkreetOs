using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SkreetOs
{
    // One row of the command palette: a command, a pane or a chat, or a group caption (IsHeader).
    public class PaletteItem
    {
        public string Group { get; set; }
        public string Title { get; set; }
        public string Subtitle { get; set; }
        public string Shortcut { get; set; }   // faint text on the right
        public bool IsHeader { get; set; }
        public Action Run { get; set; }
        public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);
    }

    // The Ctrl+K overlay. MainWindow supplies the rows (Source) for each query; this control draws them,
    // keeps the selection, and runs the picked row.
    public partial class CommandPalette : UserControl
    {
        public CommandPalette()
        {
            InitializeComponent();
        }

        // Returns the rows to show for a query, group captions included, in display order.
        public Func<string, IList<PaletteItem>> Source { get; set; }

        public bool IsOpen => Visibility == Visibility.Visible;

        IInputElement previousFocus;   // what had the keyboard before the palette opened
        IList<PaletteItem> items = new List<PaletteItem>();
        PaletteItem pressed;
        Point lastMouse;                // pointer position at the last row pick, to tell real movement from scrolling

        public void Open()
        {
            if (IsOpen) return;
            previousFocus = Keyboard.FocusedElement;
            Query.Text = "";
            Refresh();
            Visibility = Visibility.Visible;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
            UpdateLayout();
            lastMouse = Mouse.GetPosition(this);
            Query.Focus();
            // If the layout hadn't caught up yet, focus once it has.
            if (!Query.IsKeyboardFocused)
                Dispatcher.BeginInvoke(new Action(() => { if (IsOpen) Query.Focus(); }), DispatcherPriority.Input);
        }

        // Closes the palette and gives the keyboard back to whatever had it before.
        public void Close()
        {
            if (!IsOpen) return;
            BeginAnimation(OpacityProperty, null);
            Visibility = Visibility.Collapsed;
            pressed = null;
            var target = previousFocus;
            previousFocus = null;
            Results.ItemsSource = null;
            items = new List<PaletteItem>();
            // Handing focus back isn't the user looking at a pane, so ChatPane skips marking it read meanwhile.
            RestoringFocus = true;
            // Only to something still on screen: not a button inside the task rail or sidebar that has since slid shut.
            try { FocusRestore.Restore(target, Window.GetWindow(this)); }
            finally { RestoringFocus = false; }
        }

        // True only while Close() is returning the keyboard to where it was.
        public static bool RestoringFocus { get; private set; }

        void Refresh()
        {
            var text = Query.Text ?? "";
            Hint.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            items = Source?.Invoke(text.Trim()) ?? new List<PaletteItem>();
            Results.ItemsSource = items;
            bool any = items.Any(i => !i.IsHeader);
            Results.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            NoMatches.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            Select(FirstRow());
            if (Results.SelectedItem != null) Results.ScrollIntoView(items[0]); // show the first caption too
        }

        int FirstRow()
        {
            for (int i = 0; i < items.Count; i++) if (!items[i].IsHeader) return i;
            return -1;
        }

        void Select(int index)
        {
            Results.SelectedIndex = index;
            if (index < 0) return;
            // Keep the group caption above the first row of a group in view as well.
            if (index > 0 && items[index - 1].IsHeader) Results.ScrollIntoView(items[index - 1]);
            Results.ScrollIntoView(items[index]);
        }

        // Moves the selection by step rows, skipping captions. With wrap, it goes round from the last row to the first.
        void Move(int step, bool wrap)
        {
            var rows = Enumerable.Range(0, items.Count).Where(i => !items[i].IsHeader).ToList();
            if (rows.Count == 0) return;
            int at = rows.IndexOf(Results.SelectedIndex);
            int next;
            if (at < 0) next = step > 0 ? 0 : rows.Count - 1;
            else if (wrap) next = ((at + step) % rows.Count + rows.Count) % rows.Count;
            else next = Math.Max(0, Math.Min(rows.Count - 1, at + step));
            Select(rows[next]);
        }

        void RunSelected()
        {
            if (Results.SelectedItem is PaletteItem item && !item.IsHeader) Run(item);
        }

        void Run(PaletteItem item)
        {
            Close();
            item.Run?.Invoke();
        }

        void Query_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

        void Query_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Down: Move(1, wrap: true); e.Handled = true; break;
                case Key.Up: Move(-1, wrap: true); e.Handled = true; break;
                case Key.PageDown: Move(8, wrap: false); e.Handled = true; break;
                case Key.PageUp: Move(-8, wrap: false); e.Handled = true; break;
                case Key.Enter: RunSelected(); e.Handled = true; break;
                case Key.Escape: Close(); e.Handled = true; break;
                case Key.Tab: e.Handled = true; break; // keep the keyboard in the palette
            }
        }

        void Scrim_MouseDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            Close();
        }

        // A click runs the row. Handling the press keeps the list from taking the keyboard or capturing the mouse.
        void Row_MouseDown(object sender, MouseButtonEventArgs e)
        {
            pressed = (sender as FrameworkElement)?.DataContext as PaletteItem;
            e.Handled = true;
        }

        void Row_MouseUp(object sender, MouseButtonEventArgs e)
        {
            var item = (sender as FrameworkElement)?.DataContext as PaletteItem;
            bool same = item != null && item == pressed;
            pressed = null;
            if (!same || item.IsHeader) return;
            e.Handled = true;
            Run(item);
        }

        // The pointer picks the row it moves over (only on real movement, so keyboard scrolling isn't overridden).
        void Row_MouseMove(object sender, MouseEventArgs e)
        {
            var at = e.GetPosition(this);
            if (at == lastMouse) return; // WPF also sends a move when the list scrolls under a still pointer
            lastMouse = at;
            if ((sender as FrameworkElement)?.DataContext is PaletteItem item && !item.IsHeader && Results.SelectedItem != item)
                Results.SelectedItem = item;
        }
    }
}
