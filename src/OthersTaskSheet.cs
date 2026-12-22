using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SkreetOs
{
    // New task on the hub (docs/SYNC.md 19): the sheet's "Where". Only there while this PC is paired, and always This PC when the sheet opens: nothing
    // goes to the hub unless you pick it. The hub files the task and starts its agent with its own project, model and permission mode.
    // What was found to hold a key never goes into the drafts file; it waits here, in memory, until the app closes.
    public partial class NewTaskSheet
    {
        // A new task for the hub as you filled it in.
        internal sealed record HubTask(string Prompt, string Title, string Priority, bool Launch, bool Worktree, string Project, string Provider);

        OthersFeed others;
        internal OthersFeed Others { get => others; set { others = value; others.Updated += HubChanged; } }
        internal Func<SecretHit, bool> AskSecret;                      // tests put their own in
        internal Action<string, string, HubTask> NotTaken;             // it failed after the sheet was closed: the page says so

        string hub;                 // the hub's id while it's picked, or null = this PC
        string hubProject, hubProvider;
        bool hubSending;
        int hubTurn;                // goes up when the sheet opens, so a late answer doesn't close another one
        readonly HashSet<string> keys = new();                          // what looked like a key in a text for the hub. In memory only
        readonly Dictionary<string, HubTask> hubSent = new();           // by order: taken by the hub, but it may still say no
        readonly Dictionary<string, (HubTask Task, DateTime AtUtc)> hubLost = new();   // by order: the answer got lost, so it may be filed
        internal bool Waits => hubLost.Count > 0;   // as OthersPage.Waits
        internal Action Known;      // what became of one of these is known now, also when the hub's list didn't change
        readonly List<HubTask> hubGoing = new();   // sent, and no answer yet: also when the sheet was closed meanwhile
        NewTaskDraft unsaved;       // a draft with a key in it
        bool forHub;                // the hub was picked since the sheet opened, or its text was for the hub before
        HubTask kept;               // what the draft was, when it was for the hub

        internal const int MostTitle = 160;
        bool OnHub => hub != null;
        RemoteComputer Hub => others is { Paired: true } ? others.Now?.Hub?.Computer : null;

        void OpenWhere()
        {
            hubTurn++;
            hub = null;
            hubSending = false;
            forHub = forTask == null && unsaved != null && unsaved.Prompt == PromptBox.Text;
            others?.Look();
            FillWhere();
        }

        // The hub came, went, or allows something else now.
        void HubChanged()
        {
            if (!others.Paired) { hubSent.Clear(); hubLost.Clear(); keys.Clear(); unsaved = null; kept = null; }
            FindLost();
            foreach (var id in hubSent.Keys.Where(id => others.Now?.Command(id) is { State: "Done" }).ToList()) hubSent.Remove(id);
            if (IsOpen) FillWhere();
        }

        // The hub's list says what became of an order whose answer got lost. Once it's known that the task was filed, the same text here is done with:
        // nobody should file it twice.
        void FindLost()
        {
            foreach (var (id, (task, at)) in hubLost.ToList())
            {
                if (others.Now?.Command(id) is not RemoteCommand c) { if (DateTime.UtcNow - at > OthersPage.GiveUp) hubLost.Remove(id); continue; }
                if (OthersText.Lost(c)) continue;
                hubLost.Remove(id);
                bool shown = IsOpen && OnHub && !hubSending && Filled() == task;
                if (!OthersText.Taken(c)) { hubSent[id] = task; if (shown) ShowProblem(OthersText.Said(c, Hub?.Name ?? "the hub")); continue; }
                if (OthersText.OnItsWay(c)) hubSent[id] = task;
                Filed(task);
            }
        }

        void FillWhere()
        {
            if (forTask != null || others is not { Paired: true }) { hub = null; WhereRow.Visibility = Visibility.Collapsed; UpdateLaunch(); return; }
            WhereRow.Visibility = Visibility.Visible;
            var c = Hub;
            // It isn't there any more while it's picked: say so, and never quietly file the task here instead.
            var problem = c == null ? null : OthersText.Problem(c);
            OthersPage.Refill(WhereChips, $"{c?.Uid}/{c?.Name}/{problem != null}/{hub}", () =>
            {
                var here = Chip("Where", "This PC", null, !OnHub, "On this PC, in one of its folders");
                here.Uid = "here";
                here.Checked += (_, _) => PickWhere(null);
                var chips = new List<UIElement> { here };
                if (c != null || OnHub)
                {
                    var there = Chip("Where", c?.Name ?? "The hub", c?.Uid ?? hub, OnHub, "On the hub, which goes on when this PC is off");
                    there.Uid = "there";
                    there.IsEnabled = problem == null && c != null || OnHub;
                    there.Checked += (_, _) => PickWhere(c.Uid);
                    chips.Add(there);
                }
                return chips;
            });
            var projects = c?.Projects ?? Array.Empty<RemoteProject>();
            var providers = c?.Providers ?? Array.Empty<RemoteProvider>();
            if (projects.All(p => p.Uid != hubProject)) hubProject = projects.FirstOrDefault()?.Uid;
            if (providers.All(p => p.Id != hubProvider)) hubProvider = null;
            var listed = string.Join("|", projects.Select(p => p.Uid + "/" + p.Name));
            if (ProjectBox.Tag as string != listed)
            {
                ProjectBox.Tag = listed;
                ProjectBox.Items.Clear();
                foreach (var p in projects) ProjectBox.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Uid });
            }
            ProjectBox.SelectedItem = ProjectBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == hubProject);
            OthersPage.Refill(HubProviders, hubProvider + "|" + string.Join("|", providers.Select(p => p.Id + "/" + p.Name)), () => providers.Prepend(new RemoteProvider(null, "As set on the hub")).Select(p =>
            {
                var chip = Chip("HubProvider", p.Name, p.Id, p.Id == hubProvider, null);
                chip.Uid = "provider " + p.Id;
                chip.Checked += (_, _) => hubProvider = p.Id;
                return (UIElement)chip;
            }));
            WhereNote.Text = c == null ? (OnHub ? "The hub isn't there any more, so this can't be sent to it. Pick This PC, or try again later." : others.Now == null ? "" : "No hub is known here yet.")
                : problem != null ? c.Name + ": " + problem
                : !OnHub ? "" : projects.Count == 0 ? $"{c.Name} has no projects yet. Start one there first."
                : "It's filed on the hub and runs there, with the model and permission mode saved on it.";
            WhereNote.Visibility = WhereNote.Text == "" ? Visibility.Collapsed : Visibility.Visible;
            UpdateLaunch();
        }

        void PickWhere(string uid)
        {
            if (hub == uid || hubSending) return;
            hub = uid;
            forHub |= uid != null;
            ShowProblem(null);
            FillWhere();
            UpdateRoute();
        }

        void Project_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (ProjectBox.SelectedItem is ComboBoxItem { Tag: string p }) hubProject = p;
        }

        // What shows for the hub instead of this PC's own choices. True when the hub is picked.
        bool UpdateHub()
        {
            var own = OnHub ? Visibility.Collapsed : Visibility.Visible;
            var its = OnHub ? Visibility.Visible : Visibility.Collapsed;
            FolderPanel.Visibility = own;
            ProjectPanel.Visibility = its;
            HubLaunch.Visibility = OnHub && LaunchCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PromptHint.Text = OnHub ? "What should be done?" : "What should be done? Naming a task key (like ABC-012) adds this to that task.";
            PromptBox.IsReadOnly = TitleBox.IsReadOnly = hubSending;
            WhereRow.IsEnabled = !hubSending;
            if (!OnHub) { SubmitBtn.IsEnabled = true; return false; }
            LaunchPanel.Visibility = Visibility.Collapsed;
            DetailsRow.IsEnabled = PriorityRow.IsEnabled = !hubSending;
            SubmitBtn.Content = hubSending ? "Sending…" : LaunchCheck.IsChecked == true ? "Create and launch on the hub" : "Create task on the hub";
            SubmitBtn.IsEnabled = !hubSending && OthersText.Usable(Hub) && hubProject != null;
            return true;
        }

        HubTask Filled() => new((PromptBox.Text ?? "").Trim(), Util.OneLine(TitleBox.Text ?? "", int.MaxValue), PriorityChips.Children.OfType<RadioButton>().FirstOrDefault(c => c.IsChecked == true)?.Tag as string,
            LaunchCheck.IsChecked == true, HubWorktree.IsChecked == true, hubProject, hubProvider);

        async void SubmitToHub()
        {
            if (hubSending) return;   // a double click, or Ctrl+Enter again
            var c = Hub;
            var t = Filled();
            if (t.Prompt == "") { ShowProblem("Write what the task is about."); PromptBox.Focus(); return; }
            if (t.Prompt.Length > RemoteServer.MaxText) { ShowProblem($"This is too long for the hub: {t.Prompt.Length:N0} characters, and the most is {RemoteServer.MaxText:N0}."); PromptBox.Focus(); return; }
            // Never shortened here: what's cut off could be what shows that it holds a key.
            if (t.Title.Length > MostTitle) { ShowProblem(OthersText.LongTitle(t.Title)); TitleBox.Focus(); return; }
            if (!OthersText.Usable(c)) { ShowProblem(OthersText.Problem(c)); return; }
            if (t.Project == null) { ShowProblem($"{c.Name} has no projects yet. Start one there first."); return; }

            FindLost();
            if (!IsOpen) return;   // it was filed after all
            if (hubLost.Values.Select(l => l.Task).Concat(hubGoing).Any(l => l.Prompt == t.Prompt && l.Project == t.Project)) { ShowProblem(OthersText.AskedAlready); return; }

            var args = new Dictionary<string, object> { ["project"] = t.Project, ["prompt"] = t.Prompt, ["launch"] = t.Launch };
            if (t.Title != "") args["title"] = t.Title;
            if (t.Priority != null) args["priority"] = t.Priority;
            if (t.Launch) args["worktree"] = t.Worktree;
            if (t.Launch && t.Provider != null) args["provider"] = t.Provider;
            var order = new OtherOrder(c.Uid, "task.create", args);

            int turn = hubTurn;
            bool Here() => IsOpen && hubTurn == turn;
            ShowProblem(null);
            hubSending = true;
            hubGoing.Add(t);
            UpdateLaunch();
            RemoteOrdered r = null;
            string problem = null;
            SecretHit edit = null;
            bool lost = false;
            try
            {
                r = await Task.Run(() => others.From.Order(order));
                if (r?.Secret is SecretHit hit)
                {
                    Flag(t);
                    // Closed meanwhile: nobody to ask, so it isn't sent.
                    bool anyway = Here() && (AskSecret != null ? AskSecret(hit) : SecretWarning.Ask(Window.GetWindow(this), hit, OthersText.KeepsTask));
                    if (anyway) r = await Task.Run(() => others.From.Order(order with { Anyway = true }));
                    else (edit, problem) = (hit, "Not sent. Change the text, then send it again.");
                }
            }
            catch (Exception e) { problem = "That didn't work: " + e.Message; }
            finally { hubGoing.Remove(t); }

            if (problem == null)
            {
                lost = r is { Command: null, Lost: not null };   // the connection ended before the hub answered: it may be filed already
                if (lost && others.Paired) hubLost[r.Lost] = (t, DateTime.UtcNow);
                if (r?.Command is not RemoteCommand done) problem = r?.Problem ?? r?.Secret?.Message ?? "That didn't work. Try again.";
                else if (OthersText.Bad(done)) problem = OthersText.Said(done, c.Name);
                else if (OthersText.OnItsWay(done)) hubSent[done.Id] = t;
            }
            if (!others.Paired) hubSent.Clear(); else others.Check();   // the hub's list has it by now
            if (Here())
            {
                hubSending = false;
                if (problem == null) { unsaved = null; Drafts.Remove(null); Close(keepDraft: false); return; }
                UpdateLaunch();
                ShowProblem(problem);
                if (lost) Lately();
                if (edit == null) return;
                var box = SecretFilter.Find(PromptBox.Text) == null && SecretFilter.Find(TitleBox.Text) != null ? TitleBox : PromptBox;
                box.Focus();
                if (SecretFilter.Find(box.Text) is SecretHit at) box.Select(at.Index, at.Length);
            }
            else if (lost) Lately();
            else if (problem == null) Filed(t);
            else if (problem != null && others.Paired) NotTaken?.Invoke(c.Uid, problem, t);
        }

        // The hub has it, and the sheet was closed and filled in again meanwhile: the same isn't left there to be filed once more.
        void Filed(HubTask t)
        {
            bool draft = kept == t;
            if (draft && (!IsOpen || forTask != null)) { kept = null; unsaved = null; Drafts.Remove(null); }   // its draft too, but only the very same one
            if (!IsOpen || forTask != null || hubSending) return;
            if (!OnHub) { if (draft && Same(t)) ShowProblem(OthersText.FiledAlready); return; }   // the draft came back, for this PC by now
            var now = Filled();
            if (now.Prompt != t.Prompt || now.Project != t.Project) return;
            if (now != t) { ShowProblem(OthersText.FiledAlready); return; }
            unsaved = null;
            Drafts.Remove(null);
            Close(keepDraft: false);
        }

        bool Same(HubTask t) => Filled() is var now && now.Prompt == t.Prompt && now.Title == t.Title;

        // The list may have said it before the answer was given up on.
        void Lately() { FindLost(); Known?.Invoke(); }

        // "Edit and send again" for a task the hub said no to. You asked for that one, so the sheet opens with the hub picked.
        internal Action Again(string order) => hubSent.TryGetValue(order, out var t) ? () => { hubSent.Remove(order); OpenFor(t); } : null;

        internal void OpenFor(HubTask t)
        {
            if (IsOpen) Close();
            Open(restore: new NewTaskDraft { Prompt = t.Prompt, Title = t.Title, Priority = t.Priority, Launch = t.Launch, Worktree = App.Config.Tasks.Worktree });
            (hubProject, hubProvider) = (t.Project ?? hubProject, t.Provider);
            HubWorktree.IsChecked = t.Worktree;
            PickWhere(Hub?.Uid ?? "");   // also when it can't be used right now: then the sheet says why, and never sends it to this PC instead
            FillWhere();
        }

        // ---------------- a text with a key in it ----------------
        void Flag(HubTask t)
        {
            var found = new[] { t.Prompt, t.Title }.Select(x => (Text: x, Hit: SecretFilter.Find(x))).Where(x => x.Hit != null).ToList();
            foreach (var (text, h) in found) keys.Add(text.Substring(h.Index, h.Length));
            if (found.Count == 0) keys.Add(t.Prompt);   // the hub sees something this PC doesn't: then none of it is written down
        }

        // A text that looks like it holds a key and was meant for the hub isn't written down, also when This PC is picked by now. Nor is one that was
        // flagged, wherever it would go next. A title is looked at as it's sent, too: without the extra spaces it can look like one all at once.
        bool MayKeep(NewTaskDraft d) =>
            !new[] { d.Prompt, d.Title, Util.OneLine(d.Title ?? "", int.MaxValue) }.Any(x => !string.IsNullOrEmpty(x) && (forHub && SecretFilter.Find(x) != null || keys.Any(k => k != "" && x.Contains(k, StringComparison.Ordinal))));

        // Filed on this PC after all, for a task that's there already: its title isn't used, and nobody was asked about a key in it.
        NewTaskDraft ForHere(NewTaskDraft d, bool titled)
        {
            if (!titled && !MayKeep(new NewTaskDraft { Title = d.Title })) d.Title = "";
            return d;
        }

        // Also its folder, start and the rest: a draft you changed for this PC is another one.
        bool Unchanged(NewTaskDraft d) => (unsaved ?? Drafts.Get(null)) is NewTaskDraft had && JsonSerializer.Serialize(had) == JsonSerializer.Serialize(d);

        void KeepDraft(NewTaskDraft d)
        {
            if (d.ForTaskId != null) { Drafts.Put(d); return; }   // the draft of a new task stays what it was
            kept = hubSending ? null : OnHub ? Filled() : Unchanged(d) ? kept : null;   // only looked at: still the one that was for the hub
            if (hubSending) { unsaved = null; Drafts.Remove(null); return; }   // on its way: if it isn't taken, the page has it (NotTaken)
            if (MayKeep(d)) { unsaved = null; Drafts.Put(d); return; }
            unsaved = d.Copy();
            Drafts.Remove(null);
        }
    }
}
