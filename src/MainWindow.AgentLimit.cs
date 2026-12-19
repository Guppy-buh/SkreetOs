using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // Settings → App settings → Maximum agents, and the "Agents N/Max" count in the status bar (AgentLimit.cs).
    // AddPane enforces the limit; this file shows it and lets you change it.
    public partial class MainWindow
    {
        bool loadingMaxAgents;
        DateTime agentLimitFlashUntil;

        void InitAgentLimit()
        {
            loadingMaxAgents = true;
            try
            {
                MaxAgentsBox.Items.Clear();
                MaxAgentsBox.Items.Add(new ComboBoxItem { Content = $"Auto ({AgentLimit.AutoHere} on this PC)", Tag = AgentLimit.Auto });
                for (int n = AgentLimit.Lowest; n <= AgentLimit.Highest; n++)
                    MaxAgentsBox.Items.Add(new ComboBoxItem { Content = n.ToString(CultureInfo.InvariantCulture), Tag = n });
                MaxAgentsBox.SelectedIndex = AgentLimit.Normalize(App.Config.MaxAgents);   // index 0 is Auto, index n is n
            }
            finally { loadingMaxAgents = false; }
            UpdateAgentLimitSeg();
        }

        void MaxAgents_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (loadingMaxAgents || MaxAgentsBox.SelectedItem is not ComboBoxItem { Tag: int value }) return;
            value = AgentLimit.Normalize(value);
            if (value == App.Config.MaxAgents) return;
            App.Config.MaxAgents = value;
            try { App.Config.Save(); }
            catch (Exception ex) { MessageBox.Show(this, "Could not save the setting: " + ex.Message); }
            LayoutPanes();   // re-enables or disables each pane's "add pane" button, and updates the count
        }

        void UpdateAgentLimitSeg()
        {
            if (AgentLimitText == null) return;
            // The number is the agents actually running a turn (or waiting on you), so an idle pane doesn't read as an
            // agent at work. The limit itself is on open panes: the colour and tooltip say how close that is.
            int open = panes.Count, max = MaxPanes;
            int running = panes.Count(p => p.Tone is AgentTone.Working or AgentTone.NeedsYou);
            AgentLimitText.Text = $"Agents {running}/{max}";
            bool flash = DateTime.UtcNow < agentLimitFlashUntil;
            // Nothing running: hidden, except while a refused launch flashes it red.
            AgentLimitSeg.Visibility = running > 0 || flash ? Visibility.Visible : Visibility.Collapsed;
            AgentLimitText.Foreground = (Brush)FindResource(flash ? "Danger" : AgentLimit.IsNear(open, max) ? "Warning" : running > 0 ? "Text" : "Muted");
            var working = running == 0 ? "No agents working" : running == 1 ? "1 agent working" : $"{running} agents working";
            AgentLimitSeg.ToolTip = working + ". " + (open >= max
                ? $"At the limit: {open} of {max} agent panes open. Close one to launch another. Click to change the limit."
                : $"{open} of {max} agent panes open ({max - open} left). Click to change the limit.");
        }

        // A launch was just refused: the count shows red for a few seconds next to the alert.
        void FlashAgentLimit()
        {
            agentLimitFlashUntil = DateTime.UtcNow.AddSeconds(4);
            UpdateAgentLimitSeg();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.1) };
            t.Tick += (s, e) => { t.Stop(); UpdateAgentLimitSeg(); };
            t.Start();
        }

        void AgentLimitSeg_Click(object sender, RoutedEventArgs e)
        {
            CloseDrawer();
            Tabs.SelectedItem = ConnectionsTab;   // App settings live at the bottom of this page
            Dispatcher.BeginInvoke(new Action(() => { MaxAgentsBox.BringIntoView(); MaxAgentsBox.Focus(); }), DispatcherPriority.Loaded);
        }
    }
}
