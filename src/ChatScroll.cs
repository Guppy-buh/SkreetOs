using System;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace SkreetOs;

// Null follows the end. A saved offset keeps a reader in place: new messages and layout changes never pull a reader
// who scrolled up back to the bottom. Following resumes when they scroll back to (or near) the end, or send a prompt.
internal sealed class ChatScroll
{
    const double NearBottom = 32;   // pixels from the end that still count as "at the bottom"
    readonly ListBox messages;
    double? readingOffset;
    bool queued, inputInProgress;
    object source;

    internal ChatScroll(ListBox messages)
    {
        this.messages = messages;
        source = messages.ItemsSource;
        messages.PreviewMouseWheel += (_, _) => Pause();
        messages.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Space)
                Pause();
        };
        messages.PreviewTouchMove += (_, _) => Pause();
        messages.AddHandler(ScrollBar.ScrollEvent, new ScrollEventHandler((_, e) =>
        {
            if (e.OriginalSource is ScrollBar { Orientation: Orientation.Vertical }) Pause();
        }), true);
        ((INotifyCollectionChanged)messages.Items).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset && source != messages.ItemsSource)
            {
                source = messages.ItemsSource;
                readingOffset = null;
            }
            // A reader scrolled up stays where they are. Only your own prompt, arriving at the end, resumes following.
            if (e.Action == NotifyCollectionChangedAction.Add && readingOffset != null &&
                e.NewStartingIndex + e.NewItems.Count >= messages.Items.Count)
            {
                foreach (var item in e.NewItems)
                    if (item is ChatMessage { IsUser: true, HasText: true }) readingOffset = null;
            }
            Restore();
        };
        messages.IsVisibleChanged += (_, _) => Restore();
        messages.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScroll));
    }

    // Nobody reads further up: the end stays in view.
    internal bool Following => readingOffset == null;

    void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        // Markdown controls have their own nested scroll viewers.
        if (!messages.IsVisible || e.OriginalSource is not ScrollViewer sv ||
            sv != MainWindow.FindScroll(messages) || sv.ViewportHeight <= 0) return;

        if (inputInProgress)
        {
            if (e.VerticalChange != 0 && sv.ScrollableHeight > 0)
                readingOffset = ReadingAt(sv);
            return;
        }
        if (!AtTarget(sv)) Restore();
    }

    bool AtTarget(ScrollViewer sv) =>
        Math.Abs(sv.VerticalOffset - Math.Min(readingOffset ?? sv.ScrollableHeight, sv.ScrollableHeight)) <= 1;

    // The offset to keep for a reader at sv's position: null (follow the end) when they're at or near the bottom.
    static double? ReadingAt(ScrollViewer sv) =>
        sv.VerticalOffset >= sv.ScrollableHeight - NearBottom ? null : sv.VerticalOffset;

    void Pause()
    {
        if (MainWindow.FindScroll(messages) is ScrollViewer sv) readingOffset = ReadingAt(sv);
        // Let WPF process the gesture and measure rows; the scroll it causes then sets the
        // reading offset (OnScroll), and layout resets meanwhile must not replace it.
        if (inputInProgress) return;
        inputInProgress = true;
        messages.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            inputInProgress = false;
        }));
    }

    // Earlier messages come in above: what's being read stays where it is on the screen. Their heights are only known once they're drawn, so the
    // first row that shows is put back where it was.
    internal void Hold(Action change)
    {
        var sv = MainWindow.FindScroll(messages);
        ListBoxItem Row(object item) => messages.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
        double Top(ListBoxItem row) => row.TranslatePoint(new Point(), sv).Y;
        object keep = sv == null ? null : messages.Items.Cast<object>().FirstOrDefault(i => Row(i) is ListBoxItem r && Top(r) + r.ActualHeight > 0);
        if (keep == null) { change(); return; }
        double was = Top(Row(keep));
        readingOffset = sv.VerticalOffset;
        change();
        messages.UpdateLayout();   // the list only knows its new rows after this
        messages.ScrollIntoView(keep);
        messages.UpdateLayout();
        for (int n = 0; n < 6 && Row(keep) is ListBoxItem row; n++)
        {
            double off = Top(row) - was;
            if (Math.Abs(off) < 1) break;
            sv.ScrollToVerticalOffset(sv.VerticalOffset + off);
            messages.UpdateLayout();
        }
        readingOffset = sv.VerticalOffset;
    }

    void Restore()
    {
        if (queued || inputInProgress || !messages.IsVisible) return;
        queued = true;
        messages.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            queued = false;
            if (inputInProgress || !messages.IsVisible || messages.Items.Count == 0) return;
            var sv = MainWindow.FindScroll(messages);
            if (sv == null || sv.ViewportHeight <= 0) return;
            if (AtTarget(sv)) return;
            if (readingOffset is double offset) sv.ScrollToVerticalOffset(offset);
            else sv.ScrollToBottom();
        }));
    }
}
