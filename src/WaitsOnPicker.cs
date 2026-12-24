using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // The list where you tick which tasks a task waits on (TaskDependencies.cs): under a card in the task queue, and in New task.
    static class WaitsOnPicker
    {
        internal sealed record Choice(long Id, string Key, string Title, string Note, bool On);

        // The other open tasks of the project in that folder. A closed one is there only while it's picked, so you can take it off.
        internal static List<Choice> Choices(SkreetStore store, string folder, long? forTask, IEnumerable<long> picked)
        {
            var on = picked.ToHashSet();
            var open = store.OpenTasksIn(folder).Where(t => t.Id != forTask).ToList();
            var closed = on.Except(open.Select(t => t.Id)).Select(store.GetTask).Where(t => t != null && t.Id != forTask);
            return closed.Concat(open.OrderByDescending(t => on.Contains(t.Id)))
                .Select(t => new Choice(t.Id, t.Key, t.Title, TaskRules.StatusName(t.Status), on.Contains(t.Id))).ToList();
        }

        // change: a task was ticked or unticked. Null = done, else why not, and the tick goes back.
        internal static Popup Open(UIElement under, IReadOnlyList<Choice> choices, Func<long, bool, string> change, Action closed)
        {
            Popup popup = null;
            var content = Build(choices, change, key => (Brush)Application.Current.FindResource(key), () => popup.IsOpen = false);
            // A popup isn't part of the window, so it doesn't get its font by itself.
            if (Window.GetWindow(under) is Window w) { TextElement.SetFontFamily(content, w.FontFamily); TextElement.SetFontSize(content, w.FontSize); }
            popup = new Popup { PlacementTarget = under, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, Child = content };
            popup.Closed += (_, _) => closed();
            popup.IsOpen = true;
            popup.Dispatcher.BeginInvoke(new Action(() => content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))), DispatcherPriority.Input);
            return popup;
        }

        internal static Border Build(IReadOnlyList<Choice> choices, Func<long, bool, string> change, Func<string, Brush> Res, Action close)
        {
            var panel = new DockPanel { Margin = new Thickness(12, 10, 12, 10) };
            void Top(UIElement e) { DockPanel.SetDock(e, Dock.Top); panel.Children.Add(e); }
            Top(new TextBlock { Text = "Waits on", FontWeight = FontWeights.SemiBold });
            Top(new TextBlock { Text = "Tasks in this project that have to be resolved first.", FontSize = 12, Foreground = Res("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8) });

            var problem = new TextBlock { FontSize = 12, Foreground = Res("Danger"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);
            DockPanel.SetDock(problem, Dock.Bottom);
            panel.Children.Add(problem);

            var rows = new StackPanel();
            var none = new TextBlock { FontSize = 12, Foreground = Res("Muted"), TextWrapping = TextWrapping.Wrap };
            if (choices.Count > 0)
            {
                var filter = new TextBox { Margin = new Thickness(0, 0, 0, 6), ToolTip = "Find a task by its key or title" };
                AutomationProperties.SetName(filter, "Find a task");
                filter.TextChanged += (_, _) =>
                {
                    var words = filter.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    int shown = 0;
                    foreach (var row in rows.Children.OfType<CheckBox>())
                    {
                        bool fits = words.All(x => AutomationProperties.GetName(row).Contains(x, StringComparison.CurrentCultureIgnoreCase));
                        row.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
                        if (fits) shown++;
                    }
                    none.Text = shown == 0 ? "No open task has that in its key or title." : "";
                };
                Top(filter);
            }
            else none.Text = "There are no other open tasks in this project.";
            Top(none);

            foreach (var c in choices)
            {
                var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = $"{c.Key} · {c.Title}" };
                text.Inlines.Add(new Run(c.Key + "  ") { Foreground = Res("Muted") });
                text.Inlines.Add(new Run(c.Title));
                text.Inlines.Add(new Run("  " + c.Note) { Foreground = Res("Faint") });
                var box = new CheckBox { Content = text, IsChecked = c.On, Margin = new Thickness(0, 3, 0, 3), Tag = c.Id };
                AutomationProperties.SetName(box, $"{c.Key} {c.Title}, {c.Note}");
                box.Click += (_, _) =>
                {
                    var why = change(c.Id, box.IsChecked == true);
                    if (why != null) box.IsChecked = box.IsChecked != true;
                    problem.Text = why ?? "";
                    problem.Visibility = why == null ? Visibility.Collapsed : Visibility.Visible;
                };
                rows.Children.Add(box);
            }
            panel.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

            var card = new Border { Width = 360, Background = Res("Overlay"), BorderBrush = Res("FloatLine"), BorderThickness = new Thickness(1), Child = panel };
            card.SetResourceReference(Border.CornerRadiusProperty, "Radius");
            TextElement.SetForeground(card, Res("Text"));
            card.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; close(); } };
            AutomationProperties.SetName(card, "Waits on");
            return card;
        }
    }

    // Asks before an agent starts on a task that still waits on others. Cancel is the default, for Enter and Esc too.
    static class WaitingWarning
    {
        // problem: what it waits on, as a sentence.
        public static bool Ask(Window owner, string problem)
        {
            var dialog = Build(problem, key => (Brush)Application.Current.FindResource(key));
            dialog.Owner = owner;
            return dialog.ShowDialog() == true;
        }

        internal static Window Build(string problem, Func<string, Brush> Res)
        {
            const string Note = "Its agent would start without that work being finished and accepted.";
            var dialog = new Window
            {
                Title = "Start anyway?", Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Res("Card"), Foreground = Res("Text")
            };
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = Note, TextWrapping = TextWrapping.Wrap, Foreground = Res("Muted"), Margin = new Thickness(0, 8, 0, 0) });
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var go = new Button { Content = "Start anyway", Padding = new Thickness(14, 6, 14, 6) };
            go.Click += (_, _) => dialog.DialogResult = true;
            var cancel = new Button { Content = "Cancel", IsDefault = true, IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
            actions.Children.Add(go);
            actions.Children.Add(cancel);
            panel.Children.Add(actions);
            dialog.Content = panel;
            AutomationProperties.SetHelpText(dialog, problem + " " + Note);
            dialog.Loaded += (_, _) => cancel.Focus();
            return dialog;
        }
    }
}
