using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // The hub's list of what the phone asked for (docs/SYNC.md 7.6). It keeps each command until it could be passed on, on its own clock, and shows
    // what became of it; whether it runs is up to the computer it's for (SyncCommands), also when that's the hub itself. On the wire:
    //   control {on, grant}        PC → hub, first thing in a session and whenever the person changes it
    //   command {id, …}            hub → PC (SyncCommand.Wire). Again after each new connection, until there's a result
    //   result  {id, state, message}
    //   view    {id, …}            hub → PC, and view.result back: a task's changes, passed through and never kept
    // A PC may ask too, for the hub's own things only and after a yes given on the hub (docs/SYNC.md 19). Its commands go on the same list:
    //   order {id, target, command, grant, args, expect, anyway, files, draft}   PC → hub, answered with ordered {id, command | problem | secret}
    //   order.ask {id}                                                           what became of one whose answer got lost → ordered, unknown: true = it never got here
    //   orders {list}                                                            hub → PC: its own commands and how far they are, whenever that changed
    // A command's text is deleted as soon as it has ended. Text the person sent although it looks like a key is only ever in memory.
    internal sealed class SyncHubCommands
    {
        const int MostOpen = 100, MostShown = 60;
        static readonly TimeSpan Shown = TimeSpan.FromHours(24), ViewWait = TimeSpan.FromSeconds(45);

        // One PC's session.
        internal sealed class Link(bool able)
        {
            public bool Able => able;   // its version knows commands
            public Func<object, SyncOrder, Func<bool>, Task<bool>> Send;
            public volatile string Control;
            public readonly TaskCompletionSource Told = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly SemaphoreSlim Wake = new(0);
            public readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> Views = new();
        }

        readonly SkreetStore store;
        readonly string profileId, me;
        readonly Func<DateTime> now;
        readonly Action changed;
        readonly ConcurrentDictionary<string, Link> links = new();
        readonly ConcurrentDictionary<string, string> live = new();   // the args of commands that aren't written down
        readonly ConcurrentDictionary<string, TaskCompletionSource> asking = new();
        readonly SemaphoreSlim viewing = new(SyncCommands.MostViews, SyncCommands.MostViews);
        readonly object adding = new(), own = new();
        SyncCommands here;
        CancellationToken stopping;
        volatile bool dirty = true;   // deleted text may still be in the database's files

        public RemoteUploads Files { get; }
        // Whether a phone is still paired with this hub. What one that isn't had waiting never goes out.
        public Func<string, bool> Paired { get; set; } = _ => true;
        public TimeSpan Wait { get; set; } = TimeSpan.FromSeconds(2.5);   // how long the phone waits to hear how it ended

        public SyncHubCommands(SkreetStore store, string profileId, string me, string folder, Func<DateTime> now, Action changed)
        {
            (this.store, this.profileId, this.me, this.now, this.changed) = (store, profileId, me, now, changed);
            Files = new RemoteUploads(folder);
            store.OverwriteDeleted();
        }

        // ---------------- the hub's own things ----------------
        // host: the hub's window, so to speak. Whatever was still open from before goes to it first.
        public void Serve(ICommandHost host, string uploadFolder = null)
        {
            here = new SyncCommands(store, host, me, () => SyncCommands.Own, uploadFolder) { PcOf = yes => store.AllowedBy(yes)?.Name };
            here.Ended += (id, end) => Result(me, id, end);
            _ = Task.Run(ForMe);
        }

        public void Start(CancellationToken stop)
        {
            stopping = stop;
            Files.KeepOnly(store.CommandFiles().Select(f => f.Path));
            Tick();
            if (here != null) _ = Task.Run(ForMe);
        }

        public void Closing() => here?.Close();

        void ForMe()
        {
            lock (own)
                try
                {
                    foreach (var row in store.OpenCommands(me))
                    {
                        if (Orphan(row) || Message(row) is not object message || row.State == CommandState.Waiting && !store.DeliverCommand(row.Id)) continue;
                        live.TryRemove(row.Id, out _);
                        here.Take(JsonSerializer.SerializeToElement(message, JsonSerializerOptions.Web), new CommandLine((f, _) => Task.FromResult(Open(f)), stopping));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or SyncRefusedException) { }   // busy: with the next one, or the next tick
        }

        (Stream, IDisposable) Open(SyncFile f) =>
            (System.IO.File.OpenRead((File(me, f.Id) ?? throw new FileNotFoundException()).Path), null);

        // ---------------- a PC's session ----------------
        public void Connected(string device, Link link) => links[device] = link;

        // It went away. What only made sense right then doesn't wait for it.
        public void Gone(string device, Link link)
        {
            foreach (var v in link.Views.Values) v.TrySetCanceled();
            if (!links.TryRemove(new KeyValuePair<string, Link>(device, link))) return;   // it's back already
            try { foreach (var c in store.OpenCommands(device).Where(c => c.State == CommandState.Waiting && (c.Live || !Waits(c)))) End(c.Id, CommandEnd.Refused("That computer went offline before this got there."), CommandState.Waiting); }
            catch (InvalidOperationException) { }   // Tick ends them when their minute is over
        }

        static bool Waits(CommandRow c) => c.Command is not ("chat.stop" or "approval.answer");

        // Everything that waits for it, before records and chat text get their turn. Ends only by failing or being stopped.
        public async Task Deliver(string device, Link link, CancellationToken stop)
        {
            await link.Told.Task.WaitAsync(stop);
            foreach (var row in store.OpenCommands(device).Where(r => r.State == CommandState.Delivered && r.Pc == null)) await link.Send(Message(row), SyncOrder.Command, null);
            while (true)
            {
                foreach (var row in store.OpenCommands(device).Where(r => r.State == CommandState.Waiting))
                {
                    stop.ThrowIfCancellationRequested();
                    if (row.Expires <= now()) { End(row.Id, OutOfTime, CommandState.Waiting); continue; }
                    if (Orphan(row)) continue;
                    if (row.Pc != null) { End(row.Id, CommandEnd.Refused(OnlyPhone), CommandState.Waiting); continue; }   // never on the list to begin with
                    if (link.Control == null || row.Control != link.Control) { End(row.Id, TurnedOff, CommandState.Waiting); continue; }
                    if (Message(row) is not object message) continue;
                    // From here on it can't be called back. Written down before it goes out, so it's never taken for one that didn't.
                    if (await link.Send(message, SyncOrder.Command, () => store.DeliverCommand(row.Id))) { live.TryRemove(row.Id, out _); changed(); }
                }
                await link.Wake.WaitAsync(stop);
            }
        }

        // Ends one whose phone was removed, or whose PC may not control the hub any more. True: it did.
        bool Orphan(CommandRow row) => row.State == CommandState.Waiting && (row.Pc != null
            ? !Stands(row.Pc, row.Control) && End(row.Id, new CommandEnd(CommandState.Cancelled, "This PC may not control the hub any more."), CommandState.Waiting)
            : row.Phone != null && !Paired(row.Phone) && End(row.Id, new CommandEnd(CommandState.Cancelled, "The phone that asked for this was removed from the hub."), CommandState.Waiting));

        // Whether that's the yes this PC has right now.
        bool Stands(string pc, string yes) => yes != null && store.AllowedOf(pc) == yes;

        // The yes for a PC was taken back, or it was removed: at once, for whatever hasn't started.
        public void Withdraw(string pc)
        {
            lock (adding)   // so one that's being added is seen here, or sees that the yes is gone
                try { foreach (var row in store.OpenCommands(me).Where(r => r.Pc == pc)) Orphan(row); }
                catch (InvalidOperationException) { }   // busy: the next tick, and it's asked again before it starts
            here?.Withdraw();
            Files.Forget(Sender(pc));
        }

        // Whose files they are: a PC's never pass for a phone's.
        internal static string Sender(string pc) => "pc:" + pc;

        static readonly CommandEnd OutOfTime = new(CommandState.Expired, "That computer wasn't connected in time."), TurnedOff = new(CommandState.Cancelled, "Control from your phone was turned off on that computer.");

        // As it's sent. Null: it waits for text that isn't there any more, and ends here.
        object Message(CommandRow row)
        {
            // Text that isn't written down doesn't wait here, but over there it may wait for a turn as long as any other.
            var left = row.Expires - now();
            if (row.Live && left > TimeSpan.Zero) left = row.Created + SyncCommand.Day - now();
            var kept = row.Live ? live.GetValueOrDefault(row.Id) : row.Args;
            if (row.State == CommandState.Waiting && kept == null) { End(row.Id, CommandEnd.Refused("The hub restarted before this got there. Send it again."), CommandState.Waiting); return null; }
            if (kept == null || left <= TimeSpan.Zero) return SyncCommand.Wire(profileId, row, null, null, null, default);
            var saved = JsonDocument.Parse(kept).RootElement;
            return SyncCommand.Wire(profileId, row, saved.GetProperty("args").GetRawText(), Util.Str(saved, "expect"), store.CommandFiles(row.Id).Select(f => new SyncFile(f.Id, f.Name, f.Size, f.Sha256)).ToList(), left);
        }

        // One message from a PC. True when it was about commands. current: runs what it's given while this is still the PC's connection.
        public bool Take(string device, Link link, JsonElement m, Action<Action> current)
        {
            switch (Util.Str(m, "type"))
            {
                case "control":
                    var grant = Util.Bool(m, "on") ? Util.Str(m, "grant") : null;
                    if (Util.Bool(m, "on") && !SkreetStore.IsUid(grant)) throw SyncRules.Refusal(SyncCode.Malformed);
                    current(() => { link.Control = grant; store.SetControlOf(device, grant); });
                    foreach (var c in store.OpenCommands(device).Where(c => c.State == CommandState.Waiting && c.Control != grant)) End(c.Id, TurnedOff, CommandState.Waiting);
                    link.Told.TrySetResult();
                    link.Wake.Release();
                    changed();
                    return true;
                case "result":
                    if (!SkreetStore.IsUid(Util.Str(m, "id")) || !Enum.TryParse<CommandState>(Util.Str(m, "state"), out var state) || state is CommandState.Waiting or CommandState.Delivered or CommandState.Cancelled || !Enum.IsDefined(state))
                        throw SyncRules.Refusal(SyncCode.Malformed);
                    current(() => { });
                    Result(device, Util.Str(m, "id"), new CommandEnd(state, Util.OneLine(SyncText.Clean(Util.Str(m, "message") ?? ""), 400)));
                    return true;
                case "view.result":
                    if (Util.Str(m, "id") is string view && link.Views.TryRemove(view, out var waiting)) waiting.TrySetResult(m);
                    return true;
                default: return false;
            }
        }

        // The owner's word. One about a command that wasn't for that computer is ignored.
        void Result(string device, string id, CommandEnd end)
        {
            try { if (store.Command(id)?.Target == device) End(id, end); }
            catch (InvalidOperationException) when (device == me) { }   // busy: ForMe asks again. A PC says it again after the next connection
        }

        // from: only if it's still in that state.
        bool End(string id, CommandEnd end, CommandState? from = null)
        {
            if (!store.FinishCommand(id, end, now(), from)) return false;
            live.TryRemove(id, out _);
            dirty = true;
            DeleteFiles(id);
            Wipe();
            if (asking.TryRemove(id, out var who)) who.TrySetResult();
            changed();
            return true;
        }

        void DeleteFiles(string command)
        {
            foreach (var f in store.CommandFiles(command))
            {
                RemoteUploads.Delete(f.Path);
                if (!System.IO.File.Exists(f.Path)) store.ForgetCommandFile(f.Id);   // else at the next tick
            }
        }

        void Wipe()
        {
            if (!dirty) return;
            dirty = false;   // first: whatever ends meanwhile asks for another one
            try { if (!store.WipeDeleted()) dirty = true; }
            catch (InvalidOperationException) { dirty = true; }
        }

        // A file only for the computer its command went to, and only until that has ended.
        public CommandFile File(string device, string id) => store.CommandFiles().FirstOrDefault(f => f.Id == id) is CommandFile f && store.Command(f.CommandId) is { State: CommandState.Delivered } c && c.Target == device ? f : null;

        // Every few seconds: what ran out of time, and what couldn't be cleaned up at once.
        public void Tick()
        {
            try
            {
                foreach (var c in store.OpenCommands()) Orphan(c);
                foreach (var c in store.OpenCommands().Where(c => c.Expires <= now()))
                    if (c.State == CommandState.Waiting) End(c.Id, Waits(c) ? OutOfTime : CommandEnd.Refused("That computer didn't take it in time."), CommandState.Waiting);
                    else if (live.TryRemove(c.Id, out _) | store.DropCommandText(c.Id)) { dirty = true; DeleteFiles(c.Id); }   // it went out; how it ended is still to come
                foreach (var gone in store.CommandFiles().Select(f => f.CommandId).Distinct().Where(id => store.Command(id) is not { Open: true })) DeleteFiles(gone);
                Wipe();
                if (here != null) ForMe();
            }
            catch (InvalidOperationException) { }
        }

        // That PC was removed or paired anew.
        public void Forget(string device)
        {
            var ids = store.OpenCommands(device).Select(c => c.Id).ToList();
            store.ForgetCommands(device);
            foreach (var id in ids) { live.TryRemove(id, out _); DeleteFiles(id); if (asking.TryRemove(id, out var who)) who.TrySetResult(); }
            dirty = true;
            Wipe();
            changed();
        }

        // ---------------- the phone ----------------
        public string ControlOf(string device)
        {
            if (device == me) return here == null ? "off" : "on";
            if (!links.TryGetValue(device, out var link) || link.Able && !link.Told.Task.IsCompleted) return store.ControlOf(device) != null ? "on" : "off";
            return !link.Able ? "update" : link.Control != null ? "on" : "off";
        }

        // What the phones asked for, or that PC.
        public IReadOnlyList<RemoteCommand> List(string pc = null) => store.RecentCommands(now() - Shown, MostShown, pc).Select(Show).ToList();

        static RemoteCommand Show(CommandRow c)
        {
            string text = null;
            if (c.Args != null && JsonDocument.Parse(c.Args).RootElement.GetProperty("args") is var a) text = Util.OneLine(SyncText.Clean(Util.Str(a, "text") ?? Util.Str(a, "title") ?? Util.Str(a, "prompt") ?? ""), 200);
            return new(c.Id, c.Target, c.Command, c.About, c.State.ToString(), c.Message, text == "" ? null : text, c.Created, c.Ended, c.Expires);
        }

        // ---------------- a PC ----------------
        internal const string OnlyPhone = "From a PC only the hub can be controlled. Your phone can control the other computers.",
            NotFromPc = "This PC may not control the hub. Allow it once on the hub's page on your phone: Tasks, then PCs that may control this hub.";
        // What a PC may ask of the hub. Not its orchestrator, which can start and change anything there by itself, and the yes doesn't say so.
        static readonly HashSet<string> FromPcs = new() { "chat.send", "chat.stop", "approval.answer", "task.launch", "task.create", "task.move", "task.priority", "task.pin", "task.rename", "need.resolve" };
        static readonly HashSet<string> OrderFields = new() { "type", "profileId", "id", "target", "command", "grant", "args", "expect", "anyway", "files", "draft" };

        // pc: the device whose session this came over, whatever the message says. current: whether that's still its connection.
        // Everything is asked on the hub's own data: the yes, that it's about the hub itself, and what's in it.
        public async Task<RemoteOrdered> OrderFrom(string pc, JsonElement m, Func<string, string> savedPrompt, Func<bool> current)
        {
            if (m.EnumerateObject().Any(p => !OrderFields.Contains(p.Name)) || m.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1) || !Util.Has(m, "args", out var args)) return new(null, "The hub doesn't know that request.", 400);
            if (Util.Str(m, "target") != me) return new(null, OnlyPhone, 403);
            var yes = Util.Str(m, "grant");
            if (!Stands(pc, yes)) return new(null, NotFromPc, 403);
            if (!FromPcs.Contains(Util.Str(m, "command") ?? "")) return new(null, "A PC can't ask that of the hub.", 403);
            var files = Util.Has(m, "files", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString() : "").ToList() : null;
            return await Order(new RemoteOrder(Util.Str(m, "id"), me, Util.Str(m, "command"), args, Util.Str(m, "expect"), Util.Bool(m, "anyway"), files, Util.Str(m, "draft"), Sender(pc)), "The hub", savedPrompt, (pc, yes, current));
        }

        // Its own command with that id, or null: it never got here, and nothing was done. An older connection can't add it any more: that looks
        // whether it's still current under the same lock. The same connection may still be at it (SyncHub.Session.Doing).
        public RemoteCommand Asked(string pc, string id) { lock (adding) return store.Command(id) is CommandRow c && c.Pc == pc ? Show(c) : null; }

        // A task's changes, for a PC that may control the hub. m: as SyncCommands.View takes it.
        public object ViewFrom(string pc, JsonElement m) => here != null && Stands(pc, Util.Str(m, "control")) ? here.View(profileId, m)
            : new { type = "view.result", profileId, id = Util.Str(m, "id"), problem = NotFromPc };

        public bool MayView(string pc, JsonElement m) => Stands(pc, Util.Str(m, "control"));

        // savedPrompt: what the hub's copy says a task was saved with; its keys are hidden there. from: the PC that asks, null = a phone.
        public async Task<RemoteOrdered> Order(RemoteOrder o, string name, Func<string, string> savedPrompt, (string Pc, string Yes, Func<bool> Current)? from = null)
        {
            static RemoteOrdered No(string why, int status = 409) => new(null, why, status);
            if (!SkreetStore.IsUid(o.Id)) return No("That command has no id.", 400);
            var target = o.Target;
            bool mine = target == me;
            if (name == null) return No(SyncRules.Say(SyncCode.NoTarget), 404);
            // Asked again: the answer got lost. Someone else's isn't shown.
            if (store.Command(o.Id) is CommandRow had) return had.Pc == from?.Pc ? new(Show(had)) : No("That command's id is taken.", 400);

            var files = o.Files ?? Array.Empty<string>();
            var about = Util.Str(o.Args, "chat");
            var place = o.Draft != null && RemoteUploads.IsDraft(o.Draft) ? o.Draft : about;
            IReadOnlyList<RemoteUploads.Upload> uploads = Array.Empty<RemoteUploads.Upload>();
            if (files.Count > 0 && (files.Count > RemoteUploads.MaxPerMessage || place == null || (uploads = Files.Take(o.Device, place, files)) == null)) return No("A file isn't on the hub any more. Add it again.");
            bool taken = false, added = false, alive = false;
            try
            {
                var what = SyncCommand.Read(o.Command, o.Args, o.Expect, o.Anyway, uploads.Select(u => new SyncFile(u.Id, Path.GetFileName(u.Path), u.Size, u.Sha256)).ToList(), out var why);
                if (what == null) return No(why, 400);
                var secret = what.Texts.Select(SecretFilter.Find).FirstOrDefault(h => h != null);
                if (secret == null && what.Name == "task.launch" && savedPrompt(what["task"]) is string prompt)
                    secret = SecretFilter.Find(prompt) ?? (SyncText.HasHidden(prompt) ? new SecretHit("This task's prompt looks like it contains a key or password.", "", 0, 0) : null);
                if (secret != null && !o.Anyway) return new(null, Secret: secret);
                bool keyed = secret != null;

                CommandRow row;
                lock (adding)   // so its yes can't change in between
                {
                    var link = mine ? null : links.GetValueOrDefault(target);
                    var control = mine ? here == null ? null : "own" : ControlOf(target) == "on" ? link?.Control ?? store.ControlOf(target) : null;
                    if (ControlOf(target) == "update") return No($"SkreetOs on {name} is too old to be used from here. Update it there.");
                    if (from is { } pc)
                    {
                        if (!pc.Current()) return No("The connection was replaced before this could be taken, so nothing was done.");
                        if (!Stands(pc.Pc, pc.Yes)) return No(NotFromPc, 403);
                        control = here == null ? null : pc.Yes;   // what's checked again when it starts
                    }
                    if (control == null) return No(mine ? "This hub isn't ready for that yet." : $"{name} doesn't take commands from your phone. Allow it on that PC: Settings → Connections → SkreetOs hub → Allow control from my phone.");
                    if (!mine && link == null)
                    {
                        if (what.Life == null) return No(what.Name == "chat.stop" ? $"{name} is offline, so nothing there can be stopped from here." : $"{name} is offline, so this can only be answered there.");
                        if (keyed) return No($"{name} is offline. Text that looks like a key is only passed on while it's connected, and never kept, so nothing was sent.");
                    }
                    if (store.OpenCommands(target).Count >= MostOpen) return No($"Too much is waiting for {name} already. Cancel something first.");
                    var kept = JsonSerializer.Serialize(new { args = what.Args(), expect = what.Expect }, JsonSerializerOptions.Web);
                    var at = now();
                    row = new CommandRow(0, o.Id, target, what.Name, what.About, keyed ? null : kept, keyed, control, CommandState.Waiting, null, at, at + (keyed ? SyncCommand.Now : what.Life ?? SyncCommand.Now), null, from == null ? o.Device : null, from?.Pc);
                    alive = keyed && live.TryAdd(o.Id, kept);
                    asking[o.Id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!store.AddCommand(row, uploads.Select(u => new CommandFile(u.Id, o.Id, Path.GetFileName(u.Path), u.Path, u.Size, u.Sha256)))) return store.Command(o.Id) is CommandRow twin && twin.Pc == from?.Pc ? new(Show(twin)) : No("That command's id is taken.", 400);
                    (taken, added) = (true, true);
                    // It may have gone away, or changed its mind, since it was looked up.
                    if (!mine && (keyed || what.Life == null) && !links.ContainsKey(target)) End(o.Id, CommandEnd.Refused($"{name} went offline before this got there."), CommandState.Waiting);
                }
                var done = asking.GetValueOrDefault(o.Id)?.Task ?? Task.CompletedTask;
                changed();
                if (mine) _ = Task.Run(ForMe); else Wake(target);
                await Task.WhenAny(done, Task.Delay(Wait));
                asking.TryRemove(o.Id, out _);
                return store.Command(o.Id) is CommandRow now2 ? new(Show(now2)) : No("That computer was removed from the hub.", 404);
            }
            finally
            {
                if (!taken) Files.Return(uploads);
                if (from is { } who && !Stands(who.Pc, who.Yes)) Files.Forget(Sender(who.Pc));   // they weren't there to be deleted when the yes was taken back
                if (alive && !added) live.TryRemove(o.Id, out _);
            }
        }

        void Wake(string device) { if (links.TryGetValue(device, out var link)) link.Wake.Release(); }

        public bool Cancel(string id) => store.Command(id) is { Pc: null } && End(id, new CommandEnd(CommandState.Cancelled, "You cancelled this."), CommandState.Waiting);

        // ---------------- a task's changes ----------------
        // Straight from the PC to the phone. The answer is never written down, also not when it can't be read.
        public async Task<(JsonElement? Answer, string Problem)> View(string device, string name, string task, string file)
        {
            if (!links.TryGetValue(device, out var link)) return (null, $"{name} is offline, so its changes can't be shown.");
            if (!link.Able) return (null, $"SkreetOs on {name} is too old to show its changes here. Update it there.");
            if (link.Control is not string control) return (null, $"{name} doesn't show its changes on your phone yet. Allow it on that PC: Settings → Connections → SkreetOs hub → Allow control from my phone.");
            if (!viewing.Wait(0)) return (null, "Other changes are still being fetched. Try again in a moment.");
            var id = SkreetStore.NewUid();
            var answer = link.Views[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                if (links.GetValueOrDefault(device) != link) return (null, $"{name} went offline, so its changes can't be shown.");
                await link.Send(new { type = "view", profileId, id, view = file == null ? "changes" : "diff", task, file, control }, SyncOrder.Live, null);
                var m = await answer.Task.WaitAsync(ViewWait);
                return Util.Str(m, "problem") is string problem ? (null, Util.OneLine(problem, 400)) : (m, null);
            }
            catch (TimeoutException) { return (null, $"{name} took too long. Try again in a moment."); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException) { return (null, $"{name} went offline, so its changes can't be shown."); }
            finally { link.Views.TryRemove(id, out _); viewing.Release(); }
        }
    }
}
