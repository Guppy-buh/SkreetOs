using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace SkreetOs
{
    public partial class MainWindow
    {
        void Plugins_Click(object sender, RoutedEventArgs e) => OpenPlugins();

        ChatPane PluginPane(string tool) => panes.Contains(lastFocusedPane) && lastFocusedPane.Tool == tool
            ? lastFocusedPane : panes.FirstOrDefault(p => p.Tool == tool);

        bool pluginsChecking;
        DispatcherTimer pluginTimer;

        internal void OpenPlugins()
        {
            CloseDrawer();
            Tabs.SelectedItem = PluginsTab;
            if (PluginList.ItemsSource == null) PluginList.ItemsSource = Plugin.Shown(Plugin.Current);
            // Connections added or removed in Claude or ChatGPT show up here without a Refresh button.
            if (pluginTimer == null)
            {
                pluginTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
                pluginTimer.Tick += (s, a) => { if (IsVisible && Tabs.SelectedItem == PluginsTab) RefreshPlugins(); };
                pluginTimer.Start();
            }
            RefreshPlugins();
        }

        async void RefreshPlugins()
        {
            if (pluginsChecking) return;
            pluginsChecking = true;
            if (PluginNotice.Text.Length == 0) PluginNotice.Text = "Checking your Claude and ChatGPT connections…";
            // Installed plugins per connected model: shown as soon as they're read, without waiting for the connector check.
            var installed = ShowInstalledPlugins();
            try
            {
                var (plugins, problem) = await Plugin.Discover(PluginPane("codex")?.CurrentFolder ?? App.Config.ChatFolder);
                var shown = Plugin.Shown(plugins);
                PluginList.ItemsSource = shown;
                PluginNotice.Text = problem ?? (shown.Length == 0
                    ? "No plugins are connected in Claude or ChatGPT yet. Connect one there and it shows up here within a minute."
                    : "Choose Connect to sign in. Connection status updates every minute.");
            }
            catch (Exception ex) { PluginNotice.Text = ex.Message; }
            try { await installed; }
            finally { pluginsChecking = false; }
        }

        async System.Threading.Tasks.Task ShowInstalledPlugins()
        {
            try { ModelPluginList.ItemsSource = await ModelPlugins.Read(App.Config); }
            catch (Exception ex) { PluginNotice.Text = "Couldn't read installed plugins: " + ex.Message; }
        }

        void ManagePlugin_Click(object sender, RoutedEventArgs e)
        {
            var button = (FrameworkElement)sender;
            var plugin = (Plugin)button.DataContext;
            var url = (string)button.Tag == "claude" ? plugin.ClaudeUrl : plugin.ChatGptUrl;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { PluginNotice.Text = ex.Message; }
        }

        void UsePlugin_Click(object sender, RoutedEventArgs e)
        {
            var button = (FrameworkElement)sender;
            var plugin = (Plugin)button.DataContext;
            var tool = (string)button.Tag;
            var pane = PluginPane(tool);
            if (pane == null)
            {
                pane = AddPane();
                if (pane == null) { PluginNotice.Text = AgentLimit.BlockedMessage(panes.Count, MaxPanes); return; }
                pane.StartWithAgent(tool, null, null);
            }
            ShowPane(pane);
            pane.InsertPlugin(plugin);
        }
    }

    public partial class ChatPane
    {
        internal void InsertPlugin(Plugin plugin)
        {
            var text = Input.Text;
            var previous = Plugin.FromPrompt(text);
            Input.Text = plugin.Prefix + (previous == null ? text : text.Substring(previous.Prefix.Length));
            Input.CaretIndex = Input.Text.Length;
            Input.Focus();
        }
    }
}
