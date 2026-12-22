using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SkreetOs
{
    // A changed file in the list.
    internal sealed class OthersFile
    {
        public RemoteChange Of { get; init; }
        int Cut => Of.Path.TrimEnd('/').LastIndexOf('/');
        public string Path => Of.Path;
        public string Name => Of.Path.Substring(Cut + 1);
        public string Folder => Of.OldPath != null ? "  was " + Of.OldPath : Cut > 0 ? "  " + Of.Path.Substring(0, Cut) : "";
        public string Kind => OthersText.Title(Of.Kind);
        public string Counts => Of.Note ?? $"+{Of.Added} −{Of.Removed}";
        public Brush Ink => OthersLook.Res(Of.Kind switch { "added" => "Good", "deleted" => "Danger", _ => "Muted" });
        public string Spoken => $"{Kind}, {Of.Path}, {Of.Note ?? $"{Of.Added} added, {Of.Removed} removed"}";
        public override string ToString() => Spoken;
    }

    // What the agent of one of the hub's tasks changed. Only to read: reviewing and merging happen on the hub.
    public partial class OthersPage
    {
        string changesOf;        // the task whose changes are shown instead of it
        string changesFile;
        int changesAsk;          // which question an answer belongs to

        void Changes_Click(object sender, RoutedEventArgs e)
        {
            if (OpenTask is not RemoteOtherTask { Worktree: true } t || !OthersText.Usable(Computer(t.Owner))) return;
            changesOf = t.Uid;
            changesFile = null;
            ChangesTitle.Text = "Changes of " + t.Key;
            ClearChanges("Loading…");
            RenderDetail();
            ChangesView.UpdateLayout();
            ChangesBack.Focus();
            LoadChanges();
        }

        void ClearChanges(string note)
        {
            ShowText(ChangesInfo, null);
            ShowText(ChangesProblem, null);
            ChangesFiles.ItemsSource = null;
            ChangesDiff.ItemsSource = null;
            ShowText(ChangesNote, note);
        }

        async void LoadChanges()
        {
            var (task, ask) = (changesOf, ++changesAsk);
            ChangesAgain.IsEnabled = false;
            RemoteChanges c = null;
            string problem = null;
            try { (c, problem) = await Task.Run(() => feed.From.TaskChanges(task)); }
            catch (Exception e) { problem = e.Message; }
            if (changesAsk != ask || changesOf != task) return;
            ChangesAgain.IsEnabled = true;
            problem ??= c?.Problem;
            ShowText(ChangesProblem, problem);
            if (c == null) { if (ChangesFiles.Items.Count == 0) ShowText(ChangesNote, null); return; }   // what was read before stays
            var listed = c.Changes ?? Array.Empty<RemoteChange>();
            ShowText(ChangesInfo, c.Files == 0 ? null : $"{(c.Files == 1 ? "1 file" : c.Files + " files")}  +{c.Added} −{c.Removed}{(c.Branch == null ? "" : "  " + c.Branch + (c.BaseBranch == null ? "" : " → " + c.BaseBranch))}"
                + (c.Files > listed.Count ? $"\nThe first {listed.Count} files are listed. See the rest on the hub." : ""));
            var files = listed.Select(x => new OthersFile { Of = x }).ToList();
            var pick = files.FirstOrDefault(f => f.Of.Id == changesFile) ?? files.FirstOrDefault();
            changesFile = null;   // its diff is read again too
            ChangesFiles.ItemsSource = files;
            if (pick != null) { ChangesFiles.SelectedItem = pick; return; }
            ChangesDiff.ItemsSource = null;
            ShowText(ChangesNote, problem == null ? "No changes yet." : null);
        }

        async void ChangesFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (changesOf == null || ChangesFiles.SelectedItem is not OthersFile f || f.Of.Id == changesFile) return;
            var (task, id, ask) = (changesOf, f.Of.Id, changesAsk);
            changesFile = id;
            ChangesDiff.ItemsSource = null;
            ShowText(ChangesNote, "Loading…");
            RemoteDiff d = null;
            string problem = null;
            try { (d, problem) = await Task.Run(() => feed.From.TaskDiff(task, id)); }
            catch (Exception x) { problem = x.Message; }
            if (changesOf != task || changesFile != id || changesAsk != ask) return;
            var lines = (d?.Lines ?? Array.Empty<DiffLine>()).ToList();
            if (d?.More == true) lines.Add(new DiffLine("… This diff is long, so only the start is shown. See the rest on the hub.", "meta"));
            ChangesDiff.ItemsSource = lines;
            ShowText(ChangesNote, lines.Count > 0 ? null : problem ?? d?.Note ?? "Nothing to show for this file.");
        }

        void ChangesAgain_Click(object sender, RoutedEventArgs e) => LoadChanges();
        void ChangesBack_Click(object sender, RoutedEventArgs e) => CloseChanges();

        void CloseChanges(bool render = true)
        {
            if (changesOf == null) return;
            changesOf = changesFile = null;
            changesAsk++;
            ClearChanges(null);
            if (!render) return;
            RenderDetail();
            TaskView.UpdateLayout();
            ChangesBtn.Focus();
        }
    }
}
