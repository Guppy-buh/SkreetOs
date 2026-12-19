using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace SkreetOs
{
    public partial class MainWindow
    {
        sealed record DirectoryEntry(AgentDefinition Definition, string Tool, string Id, string[] Starters)
        {
            public string Key => AgentProfiles.Key(Tool, Id);
            public string Summary => Definition.Where + (string.IsNullOrWhiteSpace(Definition.Model) ? "" : "  ·  " + Definition.Model);
            public Visibility ChatVisibility => Id == null ? Visibility.Collapsed : Visibility.Visible;
            public Visibility StartersVisibility => Id != null && Starters.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            public string Label => $"{Definition.Name} ({(Tool == "codex" ? "Codex (GPT)" : "Claude Code")})";
        }

        IEnumerable<DirectoryEntry> DirectoryEntries() => agentDefs.Select(d =>
        {
            var tool = d.Where == "Codex" ? "codex" : "claude";
            var id = ChatPane.AgentId(d);
            var starters = App.Config.AgentStarters?.GetValueOrDefault(AgentProfiles.Key(tool, id));
            return new DirectoryEntry(d, tool, id, starters ?? Array.Empty<string>());
        });

        void Directory_Loaded(object sender, RoutedEventArgs e) => RenderDirectory();

        void DirectoryChanged(object sender, RoutedEventArgs e)
        {
            if (DirectoryResults != null) RenderDirectory();
        }

        void RenderDirectory()
        {
            var query = AgentSearch.Text.Trim();
            var mine = MyAgents.IsChecked == true;
            var all = AllAgents.IsChecked == true;
            var rows = DirectoryEntries();
            if (mine)
                rows = rows.Where(r => r.Definition.Where is "Claude Code (yours)" or "Codex");
            else if (!all)
            {
                var recent = (App.Config.RecentAgents ?? new())
                    .Concat((App.Config.RecentClaudeAgents ?? new()).Select(id => AgentProfiles.Key("claude", id)))
                    .Distinct().ToList();
                rows = rows.Where(r => r.Id != null && recent.Contains(r.Key))
                           .DistinctBy(r => r.Key).OrderBy(r => recent.IndexOf(r.Key));
            }

            var matches = rows.Where(r =>
                $"{r.Definition.Name} {r.Definition.Description} {r.Definition.Where} {r.Definition.Model} {r.Definition.FilePath}"
                    .Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            DirectoryResults.ItemsSource = matches;
            DirectoryEmpty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = query != "" ? "No matching agents" : all ? "No local agents found" :
                mine ? "You haven’t created any agents yet" : "No recently used agents";
            EmptyDetail.Text = query != "" ? "Try another name, description or source." :
                all ? "Create a Codex or Claude Code agent to get started." :
                mine ? "Your personal Claude and Codex definitions will appear here." :
                "Agents appear here after you use them in chat or an automation.";
            EmptyAction.Content = query != "" ? "Clear search" : "Create agent";
            BrowseAgents.Visibility = all ? Visibility.Collapsed : Visibility.Visible;
        }

        void RecordAgentUse(string tool, string id)
        {
            if (!ChatRunner.IsAgentId(id) || App.Snapshot || (tool == "codex" && id == "Subagent")) return;
            var recent = App.Config.RecentAgents ??= new();
            if (App.Config.RecentClaudeAgents is { } legacy)
            {
                foreach (var name in legacy)
                {
                    var key = AgentProfiles.Key("claude", name);
                    if (!recent.Contains(key)) recent.Add(key);
                }
                legacy.Clear();
            }
            var entry = AgentProfiles.Key(tool, id);
            recent.Remove(entry);
            recent.Insert(0, entry);
            if (recent.Count > 30) recent.RemoveRange(30, recent.Count - 30);
            if (DirectoryTab.IsSelected) RenderDirectory();
        }

        void BrowseDirectory(object sender, RoutedEventArgs e)
        {
            AgentSearch.Clear();
            AllAgents.IsChecked = true;
        }

        void EmptyAction_Click(object sender, RoutedEventArgs e)
        {
            if (AgentSearch.Text.Trim() != "") AgentSearch.Clear();
            else ShowCreator(sender, e);
        }

        void OpenAgentFile(object sender, RoutedEventArgs e) => OpenAgentDefinition(((DirectoryEntry)((Button)sender).DataContext).Definition);

        void OpenAgentDefinition(AgentDefinition definition)
        {
            try
            {
                var path = definition.FilePath;
                if (!File.Exists(path)) throw new FileNotFoundException("This definition is no longer available.");
                Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path }, UseShellExecute = false });
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Open agent"); }
        }

        void StartAgentChat(object sender, RoutedEventArgs e) => OpenAgentChat((DirectoryEntry)((Button)sender).DataContext, null);

        void StartAgentStarter(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            if (button.Tag is DirectoryEntry entry) OpenAgentChat(entry, (string)button.DataContext);
        }

        void OpenAgentChat(DirectoryEntry row, string starter)
        {
            if (row.Id == null) return;
            if (!File.Exists(row.Definition.FilePath))
            {
                MessageBox.Show(this, "The agent file is no longer available.", "Start chat");
                return;
            }
            var pane = AddPane();
            if (pane == null)
            {
                MessageBox.Show(this, AgentLimit.BlockedMessage(panes.Count, MaxPanes), "Start chat");
                return;
            }
            CloseDrawer();
            pane.StartWithAgent(row.Tool, row.Id, starter);
            Tabs.SelectedItem = ChatTab;
            SavePanes(force: true);
        }

        string DraftTool => NewAgentProvider.SelectedIndex == 1 ? "claude" : "codex";
        static string UserHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string[] DraftStarters() => NewAgentStarters.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct().ToArray();

        void AgentDraftChanged(object sender, RoutedEventArgs e)
        {
            if (AgentPreviewStarters == null) return;
            var codex = DraftTool == "codex";
            var model = NewAgentModel.Text.Trim();
            if (model == "") model = codex ? "GPT-6.3 Astra · medium" : "Inherit from Claude Code";
            AgentModelLabel.Text = codex ? "Model (defaults to GPT-6.3 Astra)" : "Model (optional, e.g. sonnet)";
            AgentPreviewName.Text = NewAgentName.Text.Trim() is { Length: > 0 } name ? name : "Untitled agent";
            AgentPreviewProvider.Text = (codex ? "Codex (GPT)" : "Claude Code") + "  ·  " + model;
            AgentPreviewDescription.Text = NewAgentDescription.Text.Trim();
            AgentPreviewStarters.ItemsSource = DraftStarters().Take(6);
            AgentPreviewPath.Text = AgentProfiles.Folder(UserHome, DraftTool);
        }

        void ShowCreator(object sender, RoutedEventArgs e)
        {
            Creator.Visibility = Visibility.Visible;
            CreatorError.Text = "";
            AgentDraftChanged(sender, e);
            Creator.BringIntoView();
            NewAgentName.Focus();
        }

        void CancelCreator(object sender, RoutedEventArgs e)
        {
            Creator.Visibility = Visibility.Collapsed;
            NewAgentName.Clear();
            NewAgentDescription.Clear();
            NewAgentInstructions.Clear();
            NewAgentModel.Clear();
            NewAgentStarters.Clear();
        }

        void SaveAgent(object sender, RoutedEventArgs e)
        {
            var tool = DraftTool;
            var name = NewAgentName.Text.Trim();
            var description = NewAgentDescription.Text.Trim();
            var model = NewAgentModel.Text.Trim();
            var instructions = NewAgentInstructions.Text.Trim();
            if (!AgentProfiles.IsNameValid(name))
                CreatorError.Text = "Use a lowercase name starting with a letter, with letters, digits and hyphens.";
            else if (description == "" || instructions == "")
                CreatorError.Text = "Enter both a description and instructions.";
            else if (model != "" && !ChatRunner.IsModelId(model))
                CreatorError.Text = "Enter a valid model identifier or leave the model blank.";
            else if (DraftStarters().Length > 6)
                CreatorError.Text = "Enter up to six starter prompts.";
            else
            {
                var existing = Scanner.AgentDefinitions(App.Config);
                if (existing.Any(d => d.Where == (tool == "codex" ? "Codex" : "Claude Code (yours)") &&
                    string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    CreatorError.Text = "This provider already has an agent with that name.";
                    return;
                }
                var folder = AgentProfiles.Folder(UserHome, tool);
                var path = Path.Combine(folder, name + (tool == "codex" ? ".toml" : ".md"));
                string temp = null;
                try
                {
                    Directory.CreateDirectory(folder);
                    temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                    File.WriteAllText(temp, AgentProfiles.Serialize(tool, name, description, instructions, model));
                    File.Move(temp, path);
                }
                catch (Exception ex)
                {
                    CreatorError.Text = File.Exists(path) ? "This file already exists. Choose another name." : ex.Message;
                    return;
                }
                finally
                {
                    try { if (temp != null) File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                var key = AgentProfiles.Key(tool, name);
                var starters = App.Config.AgentStarters ??= new();
                starters[key] = DraftStarters();
                try { App.Config.Save(); }
                catch (Exception ex) { MessageBox.Show(this, "Agent saved. Starter prompts could not be persisted. " + ex.Message, "Save agent"); }
                agentRevision++;
                agentDefs = Scanner.AgentDefinitions(App.Config);
                foreach (var pane in panes) pane.UpdateAgents(agentDefs);
                CancelCreator(sender, e);
                AgentSearch.Clear();
                MyAgents.IsChecked = true;
                RenderDirectory();
                ApplyAgentFilter();
                var created = DirectoryEntries().FirstOrDefault(entry => entry.Key == key);
                if (created != null && sender is Button { Tag: "automation" }) ShowAutomationEditor(created);
            }
        }
    }
}
