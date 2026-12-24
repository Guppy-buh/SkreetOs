using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // An agent the phone asked for. Task: null = a new one. The model and the permission mode are this computer's own saved ones: neither the phone
    // nor the hub can say anything about them.
    internal sealed record PhoneLaunch(TaskItem Task, string Folder, string Prompt, string Title, string Priority, string Provider, bool Worktree, IReadOnlyList<string> Files, bool StartWaiting = false);

    // The app's side of it: MainWindow (MainWindow.Sync.cs), the Linux app (WebHost.cs), a pretend one in tests. Everything but On is only called
    // on the thread On runs things on, which is where the chats are.
    internal interface ICommandHost
    {
        Task<T> On<T>(Func<T> run);
        // Sends it, or queues it behind the running turn. Null: taken, and from then on c.Begin, c.Sent and c.NotSent say what becomes of it.
        string Send(string chatUid, string text, IReadOnlyList<string> files, PhoneCommand c);
        CommandEnd Stop(string chatUid, Guid turn);                       // only that turn
        CommandEnd Answer(string approval, ApprovalChoice choice);
        void Read(string chatUid);
        CommandEnd AskOrchestrator(string text);
        CommandEnd ClearOrchestrator();                                   // refused while it's thinking
        CommandEnd Move(long task, TaskState to);                         // as the person, with whatever goes with it. Inside a transaction
        Task<CommandEnd> Launch(PhoneLaunch what, PhoneCommand c);        // c.Begin after its own checks
        void Filed(long task, string prompt, bool named, bool ranked);    // a new task without an agent: what a helper model may still fill in
        void Changed();                                                   // tasks or questions are different in the database
        void DropEnded();                                                 // take queued messages whose c.Over is true out of their queues
    }

    // Where a command's files come from: the connection it came over, or the hub's own folder.
    internal sealed record CommandLine(Func<SyncFile, CancellationToken, Task<(Stream Bytes, IDisposable Line)>> Open, CancellationToken Stop);

    // One command while this computer has it. Begin: saved as started, so it never runs a second time.
    internal sealed class PhoneCommand(SyncCommands owner, string id, CommandLine line)
    {
        public string Id { get; } = id;
        public SyncCommand What { get; internal set; }
        public DateTime SentUtc { get; internal set; }     // on the hub's clock
        public string From { get; internal set; }          // the PC it was asked on (only on a hub); null = a phone
        internal string Control;
        internal long Until;                               // on this computer's own steady clock
        internal CommandLine Line = line;
        internal CommandEnd End;
        internal bool Started, Handed;
        internal readonly List<string> Fetched = new();

        public bool Over { get { lock (this) return End != null; } }
        // Under its lock.
        internal void DeleteFiles() { foreach (var file in Fetched) RemoteUploads.Delete(file); Fetched.Clear(); }

        // It's its turn. False: it may not start any more, and it has ended.
        public bool Begin()
        {
            CommandEnd no;
            // Whoever asks has taken it out of a queue already, so it has to end here even when the database is busy or full.
            try { no = owner.TryBegin(this); }
            catch (InvalidOperationException) { no = new CommandEnd(CommandState.NotSent, "SkreetOs's database there was busy or full just then, so this didn't start."); }
            if (no == null) return true;
            owner.Finish(this, no);
            return false;
        }

        // Why something that has begun, but waits its turn once more, may not go on. Null: it may.
        public string Halted() => owner.Halted(this);

        public void Sent() => owner.Finish(this, CommandEnd.Done("Sent"));
        // Only counts while it hasn't begun, or when it's sure that nothing went out.
        public void NotSent(string why) => owner.Finish(this, new CommandEnd(CommandState.NotSent, why));
    }

    // Carries out what the phone asks of this computer (docs/SYNC.md 7.6), on a PC and on the hub for its own things.
    // Every command is checked here again, whatever the hub said: the person's yes, its lifetime, its exact form, and this computer's own data.
    // At most once: an id is saved as started before anything happens and with its result after that, for 30 days. One that comes again gets
    // the same answer. When a result couldn't be saved it stays "started", and after a restart that's Unknown, never a second try.
    internal sealed class SyncCommands
    {
        public const int MostViews = 4;
        const int Tries = 3, Silent = 12;   // a file that arrives wrong, and one that can't be asked for: about a minute and a half
        const string PcOff = "The hub doesn't take commands from that PC any more";
        internal const string NotAllowed = "This computer doesn't take commands from your phone. Allow it there first: Settings → Connections → SkreetOs hub → Allow control from my phone.";

        readonly SkreetStore store;
        readonly ICommandHost host;
        readonly string me;
        readonly Func<string> control;
        readonly RemoteUploads uploads;
        readonly ConcurrentDictionary<string, PhoneCommand> held = new();
        readonly Dictionary<string, Task> lines = new();
        readonly SemaphoreSlim viewing = new(MostViews, MostViews);
        volatile bool closing;

        public Func<long> Ticks { get; init; } = () => Environment.TickCount64;
        // On the hub: the name of the PC whose yes this is, null when it doesn't stand any more. A command from a PC carries that yes as its control,
        // and the phones' carry the hub's own ("own").
        public Func<string, string> PcOf { get; init; } = _ => null;
        public TimeSpan Again { get; init; } = TimeSpan.FromSeconds(2);
        // How a command ended, also one that ended before. On any thread, after it was saved.
        public event Action<string, CommandEnd> Ended;

        internal const string Own = "own";   // the hub's phones need no other yes for its own things

        // control: the yes that counts right now, null = none. host: null = nothing can be carried out here.
        public SyncCommands(SkreetStore store, ICommandHost host, string me, Func<string> control, string uploadFolder = null)
        {
            (this.store, this.host, this.me) = (store, host, me);
            this.control = () => host == null ? null : control();
            uploads = new RemoteUploads(uploadFolder);
            store.CommandsFromBefore();
        }

        bool Allowed(string given) => given != null && host != null && (control() == given || PcOf(given) != null);

        // Why one may not go on whose yes is gone. what: "before this could start".
        static string Off(PhoneCommand c, string what) => (c.From != null ? PcOff : "Control from the phone was turned off there") + what;

        // SkreetOs is closing: what's still queued hasn't been sent, but isn't over either. The hub sends it again after the start.
        // Their files go: they're fetched again then.
        public void Close()
        {
            closing = true;
            foreach (var c in held.Values) lock (c) if (!c.Started) c.DeleteFiles();
        }

        // A yes is gone: this computer's, or on the hub the one for a PC. What had begun goes on; the rest that counted on it is over, wherever it waits.
        public void Withdraw()
        {
            try { foreach (var c in held.Values.Where(c => c.Control != null && !Allowed(c.Control))) Finish(c, new CommandEnd(CommandState.NotSent, Off(c, " before this could start.")), waiting: true); }
            catch (InvalidOperationException) { }   // the database is busy: each still asks when its turn comes (TryBegin)
            if (host != null) _ = host.On(() => { host.DropEnded(); return 0; });
        }

        // ---------------- one command ----------------
        // Returns at once. Throws only when this computer's database can't be read, or the message isn't one at all; then nothing happened.
        public void Take(JsonElement m, CommandLine line)
        {
            var id = Util.Str(m, "id");
            if (!SkreetStore.IsUid(id)) throw SyncRules.Refusal(SyncCode.Malformed);
            PhoneCommand c;
            while (!held.TryAdd(id, c = new PhoneCommand(this, id, line)))
                if (held.TryGetValue(id, out var had)) { lock (had) had.Line = line; return; }   // it's here already, and says so itself when it ends
            // Whoever ends one saves that before it leaves `held`, so nothing slips between these two.
            CommandEnd before, no = null;
            string yes;
            bool allowed;
            try
            {
                (before, yes, c.From) = (store.CommandResult(id), control(), PcOf(Util.Str(m, "control")));
                allowed = Allowed(c.Control = Util.Str(m, "control"));
            }
            catch { Drop(c); throw; }
            if (before != null) { Drop(c); Ended?.Invoke(id, before); return; }

            c.SentUtc = Util.Date(Util.Str(m, "sent")) ?? DateTime.UtcNow;
            if (Util.Str(m, "target") != me) no = CommandEnd.Refused(SyncRules.Say(SyncCode.NoTarget));
            else if (yes == null) no = CommandEnd.Refused(NotAllowed);
            else if (!allowed) no = CommandEnd.Refused(c.Control != null && yes == Own ? PcOff + "." : "Control from the phone was turned off there since this was sent.");
            else if (!Util.Has(m, "args", out _)) no = new CommandEnd(CommandState.Expired, "Its time ran out before it could start there.");
            else
            {
                try { c.What = SyncCommand.FromWire(m, out var why); no = c.What == null ? CommandEnd.Refused(why) : null; }
                catch (InvalidOperationException) { no = CommandEnd.Refused("That command isn't written right."); }
                if (c.What != null) c.Until = Ticks() + Math.Clamp(Util.Num(m, "ttl"), 0, (long)(c.What.Life ?? SyncCommand.Now).TotalMilliseconds);
            }
            if (no != null) { Finish(c, no); return; }
            // Messages to one chat go in the order they came, also when the first has files to fetch. Stopping doesn't wait for them.
            if (c.What.Name is "chat.send" || c.What.Name.StartsWith("task.", StringComparison.Ordinal)) InLine(c.What.About, () => Run(c));
            else _ = Task.Run(() => Run(c));
        }

        void Drop(PhoneCommand c) => held.TryRemove(new KeyValuePair<string, PhoneCommand>(c.Id, c));

        void InLine(string about, Func<Task> run)
        {
            lock (lines)
            {
                var before = lines.GetValueOrDefault(about, Task.CompletedTask);
                var mine = Task.Run(async () => { await before; await run(); });   // run never throws
                lines[about] = mine;
                mine.ContinueWith(_ => { lock (lines) if (lines.GetValueOrDefault(about) == mine) lines.Remove(about); });
            }
        }

        // Null: it's saved as started and goes ahead. The yes is read in the same transaction, so turning it off comes before or after, never between.
        internal CommandEnd TryBegin(PhoneCommand c)
        {
            lock (c)
            {
                if (c.End != null) return c.End;
                if (c.Started) return CommandEnd.Refused("This was started already.");
                CommandEnd Not(string why) => new(c.What.Name == "chat.send" ? CommandState.NotSent : CommandState.Expired, why);
                bool handed = c.Handed;
                c.Handed = false;   // unless it starts, it won't get to the chat after all, so its files go. Also when the database is busy
                if (closing) return Not("SkreetOs is closing there.");
                if (Ticks() >= c.Until) return Not("Its time ran out before it could start there.");
                var no = store.Db.InTransaction(() => !Allowed(c.Control) ? Not(Off(c, " before this could start."))
                    : store.StartCommand(c.Id) ? null : new CommandEnd(CommandState.Unknown, "This was started before, and it isn't known how that ended."));
                if (no == null) (c.Started, c.Handed) = (true, handed);
                return no;
            }
        }

        internal string Halted(PhoneCommand c) => !Allowed(c.Control) ? (c.From != null ? PcOff : "Control from the phone was turned off") + ", so its agent didn't start" : Ticks() >= c.Until ? "Its time ran out before its agent could start" : null;

        // The first end counts. Closing: only what really happened is saved, because the rest comes again.
        // waiting: only one that hasn't started, wherever it waits.
        internal void Finish(PhoneCommand c, CommandEnd end, bool waiting = false)
        {
            lock (c)
            {
                if (c.End != null || closing && end.State != CommandState.Done || waiting && c.Started) return;
                c.End = end;
                if (!c.Handed || waiting) c.DeleteFiles();
            }
            if (!Save(c)) _ = Task.Run(async () => { do await Task.Delay(Again); while (!closing && !Save(c)); });
        }

        bool Save(PhoneCommand c)
        {
            try { store.EndCommand(c.Id, c.End); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { return false; }   // busy or full
            Drop(c);
            Ended?.Invoke(c.Id, c.End);
            return true;
        }

        async Task Run(PhoneCommand c)
        {
            try
            {
                if (c.What.Files.Count > 0 && !await Fetch(c)) return;
                if (await Do(c) is CommandEnd end) Finish(c, end);
            }
            catch (Exception)
            {
                Finish(c, c.Started ? new CommandEnd(CommandState.Unknown, "Something went wrong while SkreetOs was doing this. Check there before you send it again.")
                    : CommandEnd.Refused("SkreetOs couldn't do that there."));
            }
        }

        // Null: it says itself how it ends.
        async Task<CommandEnd> Do(PhoneCommand c)
        {
            var w = c.What;
            // What isn't in the database: started, then done, and only then its result.
            Task<CommandEnd> Now(Func<CommandEnd> act) => host.On(() => c.Begin() ? act() : null);
            switch (w.Name)
            {
                case "chat.send":
                    return await host.On(() =>
                    {
                        if (c.Over) return null;
                        c.Handed = true;   // its files belong to the chat from here on, also when it goes back into the box there
                        var no = host.Send(w["chat"], w["text"] ?? "", c.Fetched.ToList(), c);
                        c.Handed = no == null;
                        return no == null ? null : CommandEnd.Refused(no);
                    });
                case "chat.stop": return await Now(() => host.Stop(w["chat"], SyncId.FromDatabase(w["turn"])));
                case "chat.read": return await Now(() => { host.Read(w["chat"]); return CommandEnd.Done("Read"); });
                case "approval.answer":
                    return await Now(() => host.Answer(w["approval"], w["choice"] switch { "allow" => ApprovalChoice.AllowOnce, "stop" => ApprovalChoice.DenyAndStop, _ => ApprovalChoice.Deny }));
                case "orchestrator.send": return await Now(() => host.AskOrchestrator(w["text"]));
                case "orchestrator.clear": return await Now(() => host.ClearOrchestrator());
                case "need.resolve":
                    return await Change(c, () => store.IdOfUid("needs_you", w["need"]) is not long need ? CommandEnd.Refused("That isn't there any more.")
                        : CommandEnd.Done(store.ResolveNeedsYou(need) ? "Done" : "That was already dealt with."));
                case "task.launch": return await Launch(c);
                case "task.create": return await Create(c);
                default: return await Change(c, () => OnTask(w));
            }
        }

        const string NoTask = "That task isn't on that computer any more.";

        // The change, that it was started and its result are saved together, or not at all.
        async Task<CommandEnd> Change(PhoneCommand c, Func<CommandEnd> change) => await host.On(() =>
        {
            CommandEnd end = null;
            try
            {
                end = store.Db.InTransaction(() =>
                {
                    if (TryBegin(c) is CommandEnd no) return no;
                    var how = change();
                    store.EndCommand(c.Id, how);
                    return how;
                });
            }
            catch (InvalidOperationException) { end = CommandEnd.Refused("SkreetOs's database there couldn't save it, so nothing was changed."); }
            host.Changed();
            return end;
        });

        CommandEnd OnTask(SyncCommand w)
        {
            if (store.IdOfUid("tasks", w["task"]) is not long id || store.GetTask(id) is not TaskItem t) return CommandEnd.Refused(NoTask);
            CommandEnd Since(string how) => CommandEnd.Refused($"{t.Key} {how} since you saw it, so nothing was changed.");
            switch (w.Name)
            {
                case "task.move":
                    var to = Enum.Parse<TaskState>(w["to"]);
                    return t.Status.ToString() != w.Expect ? Since("moved to " + TaskRules.StatusName(t.Status))
                        : host.Move(id, to);
                case "task.priority":
                    if (t.Priority != w.Expect) return Since($"was set to {t.Priority} priority");
                    store.SetPriority(id, w["priority"]);
                    return CommandEnd.Done($"{t.Key} has {w["priority"]} priority now");
                case "task.pin":
                    if ((t.Pinned ? "true" : "false") != w.Expect) return Since(t.Pinned ? "was pinned" : "was unpinned");
                    store.SetPinned(id, w.On("pinned"));
                    return CommandEnd.Done(t.Key + (w.On("pinned") ? " is pinned" : " isn't pinned any more"));
                case "task.rename":
                    // What the phone saw is the copy, where keys and paths are hidden.
                    if (SyncText.TaskText(t.Title, title: true) != w.Expect) return Since("was renamed");
                    store.Rename(id, w["title"]);
                    return CommandEnd.Done($"Renamed {t.Key}");
                default: return CommandEnd.Refused("This SkreetOs doesn't know that command.");
            }
        }

        async Task<CommandEnd> Launch(PhoneCommand c)
        {
            if (store.IdOfUid("tasks", c.What["task"]) is not long id || store.GetTask(id) is not TaskItem t) return CommandEnd.Refused(NoTask);
            var prompt = string.IsNullOrWhiteSpace(t.Prompt) ? t.Title : t.Prompt;
            if (!c.What.Anyway && SecretFilter.Find(prompt) != null) return CommandEnd.Refused($"{t.Key}'s prompt looks like it holds a key, so its agent wasn't started from the phone. Start it there, or take the key out.");
            if ((TaskWorktrees.Problem(t) ?? Trouble(t.ProjectFolder)) is string why) return CommandEnd.Refused(why);
            if (!c.What.On("startWaiting") && TaskDependencies.Problem(t) is string waits) return CommandEnd.Refused(waits + " Nothing was started.");
            return await await host.On(() => host.Launch(new PhoneLaunch(t, t.WorkFolder, prompt, null, null, c.What["provider"], false, Array.Empty<string>(), c.What.On("startWaiting")), c));
        }

        async Task<CommandEnd> Create(PhoneCommand c)
        {
            var w = c.What;
            if (store.IdOfUid("projects", w["project"]) is not long project || store.ProjectFolder(project) is not string folder) return CommandEnd.Refused("That project isn't on that computer any more.");
            if (Trouble(folder) is string why) return CommandEnd.Refused(why);
            string title = string.IsNullOrWhiteSpace(w["title"]) ? null : Util.OneLine(w["title"], 160), priority = w["priority"];
            if (w.On("launch"))
            {
                c.Handed = true;
                var end = await await host.On(() => host.Launch(new PhoneLaunch(null, folder, w["prompt"], title, priority, w["provider"], w.On("worktree"), c.Fetched.ToList()), c));
                c.Handed = c.Started;
                return end;
            }
            long made = 0;
            var filed = await Change(c, () =>
            {
                (made, var key) = store.CreateTask(project, title ?? Util.OneLine(w["prompt"], 70), priority ?? "medium");
                store.SetPrompt(made, w["prompt"]);
                if (w.On("worktree")) store.OweWorktree(made, true);   // made with its first agent
                return CommandEnd.Done("Created " + key);
            });
            if (filed.State == CommandState.Done) await host.On(() => { host.Filed(made, w["prompt"], title != null, priority != null); return 0; });
            return filed;
        }

        static string Trouble(string folder) => !Directory.Exists(folder) ? "Its project folder isn't on that computer any more." : Profiles.Refusal(folder);

        // ---------------- its files ----------------
        // True: all of them are here, whole. False: it ended. While there's no connection it waits here for the next one, in its place in the
        // line, so what was written after it doesn't overtake it.
        async Task<bool> Fetch(PhoneCommand c)
        {
            int tries = 0, silent = 0;
            var files = c.What.Files;
            if (!uploads.HasRoom(files.Sum(f => f.Size))) { Finish(c, CommandEnd.Refused("That computer is too low on disk space for the files.")); return false; }
            for (int i = 0; i < files.Count && !c.Over;)
            {
                var (f, line) = (files[i], c.Line);
                bool whole = false, lost = false;
                try
                {
                    var (bytes, connection) = await line.Open(f, line.Stop);
                    using (connection)
                    await using (bytes)
                        if (await uploads.Save("hub", c.What["chat"] ?? c.Id, f.Name, bytes, f.Size, TimeSpan.FromSeconds(30), line.Stop) is RemoteUploads.Upload saved)
                        {
                            uploads.Take("hub", c.What["chat"] ?? c.Id, new[] { saved.Id });
                            if (whole = saved.Sha256 == f.Sha256) lock (c) c.Fetched.Add(saved.Path);
                            else RemoteUploads.Delete(saved.Path);
                        }
                }
                catch (FileNotFoundException) { Finish(c, CommandEnd.Refused("The hub doesn't have its files any more. Send it again.")); return false; }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or TimeoutException or UnauthorizedAccessException) { lost = true; }
                if (whole) { i++; tries = silent = 0; continue; }
                if (line.Stop.IsCancellationRequested)
                {
                    while (ReferenceEquals(Volatile.Read(ref c.Line), line) && !c.Over)
                    {
                        if (closing) return false;
                        if (Ticks() >= c.Until) { Finish(c, new CommandEnd(CommandState.NotSent, "Its time ran out before its files got there.")); return false; }
                        await Task.Delay(100);
                    }
                    tries = silent = 0;
                    continue;
                }
                // The network may be gone well before the connection notices (45 s), and that isn't the file's fault.
                if (lost && ++silent < Silent) { await Task.Delay(Again * Math.Min(silent, 5)); continue; }
                if (lost || ++tries >= Tries) { Finish(c, CommandEnd.Refused("Its files didn't arrive whole, so nothing was sent. Try again.")); return false; }
                await Task.Delay(Again);
            }
            // Turned off while they came: whatever is here goes.
            lock (c) { if (c.End != null) c.DeleteFiles(); return c.End == null; }
        }

        // ---------------- a task's changes ----------------
        // view {id, view: changes | diff, task, file, control} → view.result {id, changes | diff | problem}. Only to look at, and kept nowhere (7.9). Blocks.
        static readonly HashSet<string> ViewFields = new() { "type", "profileId", "id", "view", "task", "file", "control" };

        public object View(string profileId, JsonElement m)
        {
            var id = Util.Str(m, "id");
            object No(string problem) => new { type = "view.result", profileId, id, problem };
            bool Yes() => Allowed(Util.Str(m, "control"));
            // Asked again once it's read: that can take a while, and the answer may be no by then.
            object IfAllowed(object answer) => Yes() ? answer : No(NotAllowed);
            string what = Util.Str(m, "view"), file = Util.Str(m, "file");
            if (m.EnumerateObject().Any(p => !ViewFields.Contains(p.Name)) || what is not ("changes" or "diff") || what == "diff" != RemoteDiffs.IsId(file)) return No("This SkreetOs doesn't know that request.");
            if (!viewing.Wait(0)) return No("That computer is busy showing other changes. Try again in a moment.");
            try
            {
                if (!Yes()) return No(NotAllowed);
                var task = store.IdOfUid("tasks", Util.Str(m, "task")) is long t ? store.GetTask(t) : null;
                if (what == "changes")
                {
                    if (RemoteDiffs.List(task) is not RemoteChanges all) return No("That task has no worktree of its own any more.");
                    return IfAllowed(Fit(all.Changes.Count, n => new { type = "view.result", profileId, id, changes = all with { Changes = all.Changes.Take(n).ToList() } }));
                }
                if (RemoteDiffs.Diff(task, file) is not RemoteDiff diff) return No("That file isn't one of the task's changes any more.");
                return IfAllowed(Fit(diff.Lines?.Count ?? 0, n => new { type = "view.result", profileId, id, diff = diff with { Lines = diff.Lines?.Take(n).ToList(), More = diff.More || n < diff.Lines?.Count } }));
            }
            catch (InvalidOperationException) { return No("SkreetOs couldn't read that there. Try again in a moment."); }
            finally { viewing.Release(); }
        }

        // As much of it as fits in one message: outside plain ASCII a character takes up to six bytes.
        static object Fit(int all, Func<int, object> with)
        {
            for (int n = all; ; n /= 2)
            {
                var message = with(n);
                if (n == 0 || JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web).Length <= SyncRules.MaxMessage - 1024) return message;
            }
        }
    }
}
