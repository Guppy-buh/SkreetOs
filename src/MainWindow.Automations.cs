using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace SkreetOs
{
    public partial class MainWindow
    {
        AgentAutomation editingAutomation;
        CancellationTokenSource automationCancellation;
        bool automationReady;

        void InitAutomations()
        {
            if (App.Snapshot) return;
            foreach (var run in (App.Config.AgentAutomations ??= new()).SelectMany(a => a.History ??= new())
                         .Where(r => r.Status == "Running"))
            {
                run.Status = "Interrupted";
                run.Finished = DateTimeOffset.Now;
                run.Output = "SkreetOs closed before the run finished.";
            }
        }

        DirectoryEntry[] RunnableAgents() => DirectoryEntries().Where(r => r.Id != null && File.Exists(r.Definition.FilePath))
            .DistinctBy(r => r.Key).ToArray();

        void ShowAutomationEditor(DirectoryEntry preferred = null, AgentAutomation edit = null)
        {
            CloseDrawer();
            Tabs.SelectedItem = AgentsTab;
            AutomationsTab.IsSelected = true;
            var entries = RunnableAgents();
            editingAutomation = edit;
            AutomationEditorTitle.Text = edit == null ? "New automation" : "Edit automation";
            AutomationAgent.ItemsSource = entries;
            var key = edit == null ? preferred?.Key : AgentProfiles.Key(edit.Tool, edit.Agent);
            AutomationAgent.SelectedItem = entries.FirstOrDefault(row => row.Key == key) ??
                (key == null ? entries.FirstOrDefault() : null);
            AutomationName.Text = edit?.Name ?? (preferred == null ? "" : preferred.Definition.Name + " check");
            var folder = panes.LastOrDefault()?.CurrentFolder ?? App.Config.ChatFolder;
            AutomationFolder.Text = edit?.Folder ?? (Directory.Exists(folder) ? folder : UserHome);
            AutomationPrompt.Text = edit?.Prompt ?? "";
            AutomationInterval.Text = edit?.IntervalMinutes.ToString() ?? "0";
            AutomationEnabled.IsChecked = edit?.Enabled ?? false;
            AutomationError.Text = entries.Length == 0 ? "Create an agent in the Directory first." : "";
            AutomationEditor.Visibility = Visibility.Visible;
            AutomationName.Focus();
        }

        void NewAutomation_Click(object sender, RoutedEventArgs e) => ShowAutomationEditor();
        void CreateAgentAutomation(object sender, RoutedEventArgs e) => ShowAutomationEditor((DirectoryEntry)((Button)sender).DataContext);
        void BrowseAutomationFolder(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Select the automation’s working folder" };
            if (Directory.Exists(AutomationFolder.Text)) dialog.InitialDirectory = AutomationFolder.Text;
            if (dialog.ShowDialog(this) == true) AutomationFolder.Text = dialog.FolderName;
        }

        void CancelAutomation_Click(object sender, RoutedEventArgs e)
        {
            AutomationEditor.Visibility = Visibility.Collapsed;
            editingAutomation = null;
        }

        void SaveAutomation_Click(object sender, RoutedEventArgs e)
        {
            var name = AutomationName.Text.Trim();
            var prompt = AutomationPrompt.Text.Trim();
            var folder = AutomationFolder.Text.Trim();
            if (AutomationAgent.SelectedItem is not DirectoryEntry agent || !File.Exists(agent.Definition.FilePath))
                AutomationError.Text = "Select an available agent.";
            else if (name == "" || prompt == "")
                AutomationError.Text = "Enter a name and a prompt.";
            else if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                AutomationError.Text = "Select an existing folder.";
            else if (!int.TryParse(AutomationInterval.Text, out var minutes) || minutes < 0 || minutes > 10080)
                AutomationError.Text = "Enter an interval from 0 to 10,080 minutes.";
            else if (editingAutomation?.Status == "Running")
                AutomationError.Text = "Wait for the active run to finish before editing.";
            else
            {
                var automation = new AgentAutomation
                {
                    Name = name, Tool = agent.Tool, Agent = agent.Id, Folder = folder, Prompt = prompt,
                    IntervalMinutes = minutes, Enabled = minutes > 0 && AutomationEnabled.IsChecked == true,
                    NextRun = minutes > 0 ? DateTimeOffset.Now.AddMinutes(minutes) : default
                };
                var list = App.Config.AgentAutomations ??= new();
                var index = editingAutomation == null ? -1 : list.IndexOf(editingAutomation);
                if (index >= 0)
                {
                    automation.Id = editingAutomation.Id;
                    automation.History = editingAutomation.History;
                    list[index] = automation;
                }
                else list.Add(automation);

                try { App.Config.Save(); }
                catch (Exception ex)
                {
                    if (index >= 0) list[index] = editingAutomation;
                    else list.Remove(automation);
                    AutomationError.Text = "Could not save the automation. " + ex.Message;
                    return;
                }
                CancelAutomation_Click(sender, e);
                AgentSearch.Clear();
                RenderAutomations(automation.Id);
            }
        }

        void EditAutomation_Click(object sender, RoutedEventArgs e)
        {
            if (AutomationGrid.SelectedItem is AgentAutomation automation && automation.Status != "Running")
                ShowAutomationEditor(edit: automation);
        }

        void ToggleAutomation_Click(object sender, RoutedEventArgs e)
        {
            if (AutomationGrid.SelectedItem is not AgentAutomation automation || automation.IntervalMinutes == 0) return;
            var previous = automation.NextRun;
            automation.Enabled = !automation.Enabled;
            if (automation.Enabled) automation.NextRun = DateTimeOffset.Now.AddMinutes(automation.IntervalMinutes);
            try { App.Config.Save(); }
            catch (Exception ex)
            {
                automation.Enabled = !automation.Enabled;
                automation.NextRun = previous;
                MessageBox.Show(this, ex.Message, "Update schedule");
            }
            RenderAutomations(automation.Id);
        }

        void RenderAutomations(string selectedId = null)
        {
            if (AutomationGrid == null) return;
            selectedId ??= (AutomationGrid.SelectedItem as AgentAutomation)?.Id;
            var term = AutomationsTab.IsSelected ? AgentSearch.Text.Trim() : "";
            var entries = (App.Config.AgentAutomations ?? new())
                .Where(a => $"{a.Name} {a.Agent} {a.Provider} {a.Folder} {a.Prompt} {a.Status}"
                    .Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            AutomationGrid.ItemsSource = entries;
            AutomationGrid.SelectedItem = entries.FirstOrDefault(a => a.Id == selectedId) ?? entries.FirstOrDefault();
            AutomationsTab.Header = $"Automations ({entries.Count})";
        }

        void AutomationSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AutomationDetail == null || e.Source != AutomationGrid) return;
            var automation = AutomationGrid.SelectedItem as AgentAutomation;
            AutomationDetail.DataContext = automation;
            AutomationDetail.Visibility = automation == null ? Visibility.Collapsed : Visibility.Visible;
            AutomationRuns.ItemsSource = automation?.History;
            AutomationRuns.SelectedIndex = AutomationRuns.Items.Count > 0 ? 0 : -1;
        }

        void RunAutomation_Click(object sender, RoutedEventArgs e)
        {
            if (AutomationGrid.SelectedItem is not AgentAutomation automation) return;
            if (automationCancellation != null)
            {
                MessageBox.Show(this, "Another automation is still running.", "Run automation");
                return;
            }
            RunAutomation(automation);
        }

        void CheckAutomations()
        {
            if (App.Snapshot || !automationReady || automationCancellation != null || ((App)Application.Current).Exiting) return;
            var due = App.Config.AgentAutomations?.Where(a => a.Enabled && a.IntervalMinutes > 0 && a.NextRun <= DateTimeOffset.Now)
                .OrderBy(a => a.NextRun).FirstOrDefault();
            if (due != null) RunAutomation(due);
        }

        async void RunAutomation(AgentAutomation automation)
        {
            if (App.Snapshot || automationCancellation != null) return;
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            automationCancellation = stop;
            var now = DateTimeOffset.Now;
            var history = automation.History ??= new();
            var run = new AgentAutomationRun { Started = now, Status = "Running" };
            history.Insert(0, run);
            if (history.Count > 12) history.RemoveRange(12, history.Count - 12);
            if (automation.IntervalMinutes > 0) automation.NextRun = now.AddMinutes(automation.IntervalMinutes);
            var chat = new ChatSession { Tool = automation.Tool, AgentName = automation.Agent };
            var output = new System.Text.StringBuilder();
            CancellationTokenRegistration termination = default;

            void Append(string text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                lock (output)
                {
                    var room = 16000 - output.Length;
                    if (room <= 0) return;
                    output.Append(text.AsSpan(0, Math.Min(text.Length, room))).AppendLine();
                }
            }

            try
            {
                App.Config.Save();
                RenderAutomations();
                if (!Directory.Exists(automation.Folder)) throw new InvalidOperationException("The working folder is unavailable.");
                if (!RunnableAgents().Any(a => a.Tool == automation.Tool && a.Id == automation.Agent))
                    throw new InvalidOperationException("The selected agent definition is unavailable.");
                if (ChatRunner.Availability(automation.Tool) is string missing) throw new InvalidOperationException(missing);
                var exit = await ChatRunner.RunTurn(chat, automation.Prompt,
                    new TurnOptions { Folder = automation.Folder, Unattended = true },
                    message => Append(message.Text), (_, _) => { }, Append, process =>
                    {
                        termination = stop.Token.Register(() =>
                        {
                            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                            catch (InvalidOperationException) { }
                            catch (System.ComponentModel.Win32Exception) { }
                        });
                    }, () => stop.IsCancellationRequested);
                run.Status = stop.IsCancellationRequested ? "Timed out" : exit == 0 ? "Completed" : $"Failed ({exit})";
                if (exit == 0) RecordAgentUse(automation.Tool, automation.Agent);
            }
            catch (Exception ex)
            {
                run.Status = stop.IsCancellationRequested ? "Interrupted" : "Failed";
                Append(ex.Message);
            }
            finally
            {
                termination.Dispose();
                run.Finished = DateTimeOffset.Now;
                if (automation.Enabled && automation.IntervalMinutes > 0)
                    automation.NextRun = run.Finished.Value.AddMinutes(automation.IntervalMinutes);
                run.SessionId = chat.SessionId;
                lock (output) run.Output = output.Length > 0 ? output.ToString().TrimEnd() : "No output was returned.";
                automationCancellation = null;
                try { App.Config.Save(); }
                catch (Exception ex) { AddAlert(null, "error", "Could not save automation history. " + ex.Message); }
                RenderAutomations();
                ForceFullRefresh();
            }
        }

        internal void StopAutomations() => automationCancellation?.Cancel();
    }
}
