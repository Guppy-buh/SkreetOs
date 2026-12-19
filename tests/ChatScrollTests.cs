using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SkreetOs;

internal static class ChatScrollTests
{
    public static void Run()
    {
        var thread = new Thread(CheckScroll);
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Console.WriteLine("Chat scroll checks passed.");
    }

    static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    static void CheckScroll()
    {
        using var host = new HwndSource(new HwndSourceParameters("Chat scroll tests", 400, 300)
            { WindowStyle = 0 });
        var list = new ListBox();
        VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
        _ = new ChatScroll(list);
        host.RootVisual = list;
        for (int i = 0; i < 100; i++)
            list.Items.Add(new TextBlock { Text = $"Message {i}", Height = 25 + i % 7 * 12 });
        Pump(350);
        var viewer = MainWindow.FindScroll(list);
        void CheckBottom(string step)
        {
            if (viewer == null || viewer.ScrollableHeight <= 0 || viewer.VerticalOffset < viewer.ScrollableHeight - 1)
                throw new Exception(step + " " + viewer?.VerticalOffset + "/" + viewer?.ScrollableHeight);
        }
        void Wheel() => list.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        CheckBottom("Initial load");
        viewer.ScrollToTop();
        Pump(250);
        CheckBottom("Idle reset");
        list.Items.Add(100);
        Wheel();
        viewer.ScrollToVerticalOffset(100);
        Pump(1500);
        if (viewer.VerticalOffset > 150) throw new Exception("Queued scroll ignored input");
        Wheel();
        list.Items.Add(101);
        Pump(4000);
        if (viewer.VerticalOffset > 150) throw new Exception("Second scroll did not restart pause");
        list.Items.Add(102);
        Pump(1400);
        if (viewer.VerticalOffset > 150) throw new Exception("Pause expiry moved the chat");
        list.Items.Add(new ChatMessage { Text = "" });
        Pump(250);
        if (viewer.VerticalOffset > 150) throw new Exception("Hidden tool activity moved the chat");
        list.Items.Add(new ChatMessage { Role = "assistant", Text = "Next reply" });
        Pump(350);
        if (viewer.VerticalOffset > 150) throw new Exception("A reply pulled a reader back to the bottom");
        list.Items.Add(new ChatMessage { Role = "user", Text = "My next prompt" });
        Pump(350);
        CheckBottom("Own prompt resumes following");
        // Scrolled up, then back to near the end: following resumes and new replies stay in view.
        Wheel();
        viewer.ScrollToVerticalOffset(100);
        Pump(300);
        Wheel();
        viewer.ScrollToVerticalOffset(viewer.ScrollableHeight - 10);
        Pump(300);
        list.Items.Add(new ChatMessage { Role = "assistant", Text = "Reply while at the bottom" });
        Pump(350);
        CheckBottom("Near the bottom keeps following");
        viewer.ScrollToVerticalOffset(25);
        Pump(300);
        CheckBottom("Idle drift near the top");
        Wheel();
        viewer.ScrollToVerticalOffset(240);
        Pump(400);
        var reading = viewer.VerticalOffset;
        if (reading <= 0 || reading >= viewer.ScrollableHeight) throw new Exception($"Scroll failed {reading}");
        viewer.ScrollToTop();
        Pump(300);
        if (Math.Abs(viewer.VerticalOffset - reading) > 1) throw new Exception($"Reset during pause {reading} -> {viewer.VerticalOffset}");
        Pump(4600);
        if (Math.Abs(viewer.VerticalOffset - reading) > 1) throw new Exception("Idle reading interrupted");
        viewer.ScrollToTop();
        Pump(300);
        if (Math.Abs(viewer.VerticalOffset - reading) > 1) throw new Exception("Lost idle reading position");
        list.Items.Refresh();
        Pump(300);
        if (Math.Abs(viewer.VerticalOffset - reading) > 1) throw new Exception("Lost position on refresh");
        list.Visibility = System.Windows.Visibility.Collapsed;
        Pump(100);
        list.Visibility = System.Windows.Visibility.Visible;
        Pump(300);
        if (Math.Abs(viewer.VerticalOffset - reading) > 1) throw new Exception("Lost position on return");
        Wheel();
        viewer.ScrollToTop();
        Pump(300);
        if (viewer.VerticalOffset != 0) throw new Exception("Idle reading interrupted");
    }
}
