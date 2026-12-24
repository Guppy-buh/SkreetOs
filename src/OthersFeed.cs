using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace SkreetOs
{
    // One other computer with what belongs to it, ready to draw.
    internal sealed record OtherSide(RemoteComputer Computer, IReadOnlyList<RemoteOtherTask> Open, IReadOnlyList<RemoteOtherTask> Closed, IReadOnlyList<RemoteOtherChat> Chats,
                                     IReadOnlyList<RemoteOtherNeed> Needs, IReadOnlyList<RemoteOtherApproval> Approvals, IReadOnlyList<RemoteCommand> Commands, int Working)
    {
        public string Uid => Computer.Uid;
        public int Waiting => Needs.Count + Approvals.Count;
    }

    // IOtherComputers.State sorted by computer: the hub first, then the PCs by name. Made off the window's thread. What didn't change is the same
    // object as before, so drawing can tell in an instant, also with thousands of tasks.
    internal sealed class OthersModel
    {
        public RemoteOthers State { get; private init; }
        public IReadOnlyList<OtherSide> Sides { get; private init; } = Array.Empty<OtherSide>();
        readonly Dictionary<string, RemoteOtherTask> tasks = new();
        readonly Dictionary<string, RemoteOtherChat> chats = new();
        readonly Dictionary<string, RemoteOtherNeed> needs = new();
        readonly Dictionary<string, RemoteOtherApproval> approvals = new();
        readonly Dictionary<string, RemoteCommand> commands = new();

        public OtherSide Side(string uid) => Sides.FirstOrDefault(s => s.Uid == uid);
        public OtherSide Hub => Sides.FirstOrDefault(s => s.Computer.Hub);
        public RemoteOtherTask Task(string uid) => tasks.GetValueOrDefault(uid ?? "");
        public RemoteOtherChat Chat(string uid) => chats.GetValueOrDefault(uid ?? "");
        public RemoteOtherNeed Need(string uid) => needs.GetValueOrDefault(uid ?? "");
        public RemoteOtherApproval Approval(string id) => approvals.GetValueOrDefault(id ?? "");
        public RemoteCommand Command(string id) => commands.GetValueOrDefault(id ?? "");

        public static OthersModel Build(RemoteOthers state, OthersModel before)
        {
            var m = new OthersModel { State = state, Sides = new List<OtherSide>() };
            // Never this PC itself, should it be in there: its own things are in the app already.
            var computers = (state?.Computers ?? Array.Empty<RemoteComputer>()).Where(c => !c.Here).ToList();
            ILookup<string, T> By<T>(IReadOnlyList<T> all, Func<T, string> owner) => (all ?? Array.Empty<T>()).ToLookup(owner);
            var tasks = By(state?.Tasks, t => t.Owner);
            var chats = By(state?.Chats, c => c.Owner);
            var needs = By(state?.Needs, n => n.Owner);
            var approvals = By(state?.Approvals, a => a.Owner);
            var commands = By(state?.Commands, c => c.Owner);
            var sides = (List<OtherSide>)m.Sides;
            foreach (var c in computers.OrderByDescending(c => c.Hub).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Uid, StringComparer.Ordinal))
            {
                var had = before?.Side(c.Uid);
                var own = tasks[c.Uid].Select(t => Keep(before?.Task(t.Uid), t, Same)).ToList();
                foreach (var t in own) m.tasks[t.Uid] = t;
                var theirs = chats[c.Uid].Select(t => Keep(before?.Chat(t.Uid), t, (a, b) => a == b)).ToList();
                foreach (var t in theirs) m.chats[t.Uid] = t;
                var wants = needs[c.Uid].Select(t => Keep(before?.Need(t.Uid), t, (a, b) => a == b)).ToList();
                foreach (var t in wants) m.needs[t.Uid] = t;
                var asks = approvals[c.Uid].Select(t => Keep(before?.Approval(t.Id), t, (a, b) => a == b)).ToList();
                foreach (var t in asks) m.approvals[t.Id] = t;
                var asked = commands[c.Uid].Select(t => Keep(before?.Command(t.Id), t, (a, b) => a == b)).ToList();
                foreach (var t in asked) m.commands[t.Id] = t;
                sides.Add(new OtherSide(had != null && SameComputer(had.Computer, c) ? had.Computer : c,
                    List(had?.Open, own.Where(t => !OthersText.Closed(t.Status))), List(had?.Closed, own.Where(t => OthersText.Closed(t.Status))),
                    List(had?.Chats, theirs), List(had?.Needs, wants), List(had?.Approvals, asks), List(had?.Commands, asked), theirs.Count(t => t.Tone == "Working")));
            }
            return m;
        }

        static T Keep<T>(T old, T now, Func<T, T, bool> same) where T : class => old != null && same(old, now) ? old : now;
        static IReadOnlyList<T> List<T>(IReadOnlyList<T> old, IEnumerable<T> now) where T : class
        {
            var list = now.ToList();
            return old != null && old.Count == list.Count && !list.Where((t, i) => !ReferenceEquals(t, old[i])).Any() ? old : list;
        }

        static bool Equal<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) => ReferenceEquals(a, b) || a != null && b != null && a.SequenceEqual(b);

        // A record compares its lists by which list it is, and State makes new ones each time.
        static bool Same(RemoteOtherTask a, RemoteOtherTask b) =>
            a.Uid == b.Uid && a.Title == b.Title && a.Status == b.Status && a.Priority == b.Priority && a.Pinned == b.Pinned && a.Key == b.Key && a.Owner == b.Owner && a.Project == b.Project &&
            a.Branch == b.Branch && a.Schedule == b.Schedule && a.Waits == b.Waits && a.WaitsIfReopened == b.WaitsIfReopened && a.Worktree == b.Worktree && Equal(a.Agents, b.Agents) && Equal(a.Moves, b.Moves);

        static bool SameComputer(RemoteComputer a, RemoteComputer b) =>
            a with { Projects = null, Providers = null } == b with { Projects = null, Providers = null } && Equal(a.Projects, b.Projects) && Equal(a.Providers, b.Providers);
    }

    // Brings IOtherComputers to the window. It asks off the window's thread, one question at a time and at most a few times a second, and only while
    // somebody looks: `wanted` says whether the page, the task rail or the New task sheet shows any of it.
    internal sealed class OthersFeed
    {
        static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(350), Again = TimeSpan.FromSeconds(3);

        readonly Dispatcher ui;
        readonly Func<bool> wanted;
        bool stale = true, loading, paired;
        int posted;

        public IOtherComputers From { get; }
        public OthersModel Now { get; private set; }
        public bool Paired => paired;
        public event Action Updated;          // on the window's thread
        // Whether the question if the profile's other PCs may show this PC's chat messages is still open. From this PC's own database.
        public bool ChatsUnasked { get; private set; }
        internal Func<bool> Unasked = () => SkreetStore.Shared is SkreetStore s && s.ChatText() == ChatTextAnswer.Yes && s.ChatTextForOthers() == null;
        public TimeSpan Took { get; private set; }   // the last question, for the checks

        public OthersFeed(IOtherComputers from, Dispatcher ui, Func<bool> wanted)
        {
            (From, this.ui, this.wanted) = (from, ui, wanted);
            from.Changed += Heard;
        }

        // On any thread, and often: a chat that's writing says so many times a second.
        void Heard()
        {
            if (Interlocked.Exchange(ref posted, 1) == 0) ui.BeginInvoke(DispatcherPriority.Background, new Action(() => { Volatile.Write(ref posted, 0); stale = true; Look(); }));
        }

        // Something may have come into view, or changed.
        public void Look()
        {
            var now = From.Paired;
            if (now != paired || !now && Now != null)
            {
                paired = now;
                stale = true;
                if (!now) (Now, ChatsUnasked) = (null, false);
                Updated?.Invoke();
            }
            if (paired && stale && !loading && wanted()) _ = Load();
        }

        // What's shown may have aged without a word: ask again. It's the same object when nothing changed.
        public void Check() { stale = true; Look(); }

        async Task Load()
        {
            loading = true;
            try
            {
                while (stale && paired && wanted())
                {
                    stale = false;
                    var before = Now;
                    OthersModel next = null;
                    var pause = Pause;
                    bool open = ChatsUnasked;
                    try
                    {
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        next = await Task.Run(() =>
                        {
                            try { open = Unasked(); } catch { }   // the database is busy: next time
                            return From.State() is var s && before != null && ReferenceEquals(s, before.State) ? before : OthersModel.Build(s, before);
                        });
                        Took = clock.Elapsed;
                    }
                    catch (Exception)   // the copies are busy, or damaged: what's shown stays, and it's asked again
                    {
                        stale = true;
                        pause = Again;
                    }
                    if (!From.Paired) break;   // unpaired meanwhile: nothing of it may show up again
                    bool news = next != null && next != before || open != ChatsUnasked;
                    (Now, ChatsUnasked) = (next ?? Now, open);
                    if (news) Updated?.Invoke();
                    await Task.Delay(pause);
                }
            }
            finally { loading = false; }
            if (!From.Paired) Look();
        }
    }
}
