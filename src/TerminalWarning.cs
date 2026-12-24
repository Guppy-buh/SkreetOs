using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace SkreetOs
{
    // Asks before a restart or quit ends what's still running in the terminal drawer. Cancel is the default, for Enter and Esc too.
    static class TerminalWarning
    {
        const int Shown = 6;

        public static bool Ask(Window owner, IReadOnlyList<string> running, bool restart)
        {
            var dialog = Build(running, restart, key => (Brush)Application.Current.FindResource(key));
            dialog.Owner = owner;
            return dialog.ShowDialog() == true;
        }

        internal static Window Build(IReadOnlyList<string> running, bool restart, Func<string, Brush> Res)
        {
            var head = running.Count == 1 ? "A terminal command is still running" : $"{running.Count} terminal commands are still running";
            var note = restart ? "Restarting SkreetOs ends it." : "Quitting SkreetOs ends it.";
            if (running.Count > 1) note = note.Replace("ends it", "ends them");
            var list = string.Join("\n", running.Take(Shown)) + (running.Count > Shown ? $"\nand {running.Count - Shown} more" : "");
            var dialog = new Window
            {
                Title = restart ? "Restart SkreetOs" : "Quit SkreetOs", Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Res("Card"), Foreground = Res("Text")
            };
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock { Text = head, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = list, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
            panel.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Foreground = Res("Muted"), Margin = new Thickness(0, 8, 0, 0) });
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var go = new Button { Content = restart ? "Restart anyway" : "Quit anyway", Padding = new Thickness(14, 6, 14, 6) };
            go.Click += (_, _) => dialog.DialogResult = true;
            var cancel = new Button { Content = "Cancel", IsDefault = true, IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
            actions.Children.Add(go);
            actions.Children.Add(cancel);
            panel.Children.Add(actions);
            dialog.Content = panel;
            AutomationProperties.SetHelpText(dialog, head + ". " + list + ". " + note);
            dialog.Loaded += (_, _) => cancel.Focus();
            return dialog;
        }
    }
}
