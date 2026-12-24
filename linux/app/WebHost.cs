using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // What MainWindow is in the Windows app: the tasks, the agents and the orchestrator, behind the web interface
    // (IRemoteHost, src/Remote/RemoteServer.cs). Everything runs on the main loop.
    internal sealed class WebHost : IRemoteHost, IOrchestratorHost, ICommandHost, ILocalChats
    {
        const int ShownMessages = 60, ShownClosedTasks = 30, KeptAgents = 24;
        // Agent numbers start over with each launch. This keeps an old link from reaching another agent.
        readonly string launchId = Guid.NewGuid().ToString("N").Substring(0, 8);

        readonly MainLoop loop;
        readonly AgentServices services;
        readonly List<Agent> agents = new();
        readonly TaskLaunchQueue launches;
        readonly Orchestrator orchestrator;
        List<TaskItem> open = new(), closed = new();
        RemoteOptions options;
        DateTime optionsAt;
        int nextNumber = 1;

        // True while only this computer can connect: then any folder may be typed in, not just known ones.
        public bool LocalOnly { get; set; } = true;
        internal IReadOnlyList<Agent> Agents => agents;
        // How this SkreetOs's automatic updates are doing. Off unless a hub's updater started it (HubUpdates.cs).
        internal Func<UpdateStatus> Updates { get; set; } = () => new(UpdateState.Off);
        RemoteUpdate UpdateNow() => Updates() is UpdateStatus u ? new(MainUpdates.InstalledVersion, u.State.ToString(), u.Label, u.Detail, u.CheckedUtc) : null;
        internal bool IdleForUpdate => !launches.Busy && !orchestrator.Busy && restoring.Count == 0 && services.ActiveHelpers == 0 &&
            agents.All(a => !a.Busy && a.Queued == 0);

        static SkreetStore Store => SkreetStore.Shared;
        static AppConfig Config => App.Config;

        // Call on the main loop: the orchestrator and the launch queue carry on there.
        public WebHost(AgentServices services, Func<string, string, string, string, int, Task<System.Text.Json.JsonElement?>> ask = null)
        {
            this.services = services;
            loop = services.Loop;
            launches = new TaskLaunchQueue(new LaunchSteps { File = FileTask, NeedsWorktree = NeedsWorktree, MakeWorktree = MakeWorktree, Launch = StartAgent });
            orchestrator = new Orchestrator(this, ask) { Provider = Config.Orchestrator?.Provider ?? "auto", Watching = Config.Orchestrator?.Watch == true };
            Approvals.Requested += r => loop.Post(() =>
            {
                // No agent to ask for: Claude's own rule applies now, not in 4½ minutes.
                if (!agents.Any(a => a.Owns(r))) Approvals.CancelForToken(r.Token);
            });
            Refresh();
            Restore();
        }

        // ---------------- tasks ----------------
        void Refresh()
        {
            SkreetStore.Try(s => { open = s.ListTasks(false); closed = s.ListTasks(true); });
        }

        // Every couple of seconds: other changes to the database, and scheduled agents that are due.
        public void Tick()
        {
            Refresh();
            launches.Prune(TimeSpan.FromMinutes(3), DateTime.UtcNow);
            // Its task is closed and it isn't working: there is nothing left to do in it.
            var done = agents.Where(a => !a.Busy && a.TaskId is long id && closed.Any(t => t.Id == id)).ToList();
            foreach (var a in done) Remove(a);
            if (done.Count > 0) SaveAgents();
            RunDueSchedules();
        }

        TaskItem TaskById(long id) => open.Concat(closed).FirstOrDefault(t => t.Id == id);
        TaskItem TaskByKey(string key) => string.IsNullOrWhiteSpace(key) ? null
            : open.Concat(closed).FirstOrDefault(t => string.Equals(t.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

        bool Move(long id, TaskState to, bool byUser)
        {
            bool moved = false;
            SkreetStore.Try(s => moved = Domain.IsClosed(to) ? s.CloseTask(id, to, byUser) != null : s.MoveTask(id, to, byUser));
            Refresh();
            return moved;
        }

        // ---------------- launching: the same steps as MainWindow.Tasks.cs ----------------
        static SkreetStore NeedStore() => Store ?? throw new InvalidOperationException("SkreetOs's history database couldn't be opened, so tasks can't be saved.");

        async Task FileTask(LaunchJob job)
        {
            var r = job.Request;
            var store = NeedStore();
            // Before filing anything, so a task that can't have its worktree isn't left behind.
            if (r.Launch && (job.TaskId ?? r.TaskId) is long old && TaskWorktrees.Problem(store.GetTask(old)) is string gone) throw new WorktreeMissingException(gone);
            if (job.MakesWorktree && job.Repo == null)
            {
                var (repo, problem) = await Task.Run(() => TaskWorktrees.Look(r.Folder));
                job.Repo = repo ?? throw new InvalidOperationException(problem + (r.TaskId == null ? " Untick the worktree box." : ""));
            }
            long id;
            if ((job.TaskId ?? r.TaskId) is long existing) id = existing;
            else
            {
                var title = r.Title ?? Util.OneLine(r.Prompt, 70);
                // With what to do, or not at all: a task without it would start its agent on the title alone.
                (id, var key) = store.Db.InTransaction(() => { var made = store.CreateTask(store.ProjectFor(r.Folder), title, r.Priority ?? "medium"); store.SetPrompt(made.Item1, r.Prompt); return made; });
                (job.TaskId, job.TaskKey) = (id, key);   // from here on it's there, whatever goes wrong next: never told as if nothing was filed
                if (services.Helpers && (r.Title == null || r.Priority == null)) _ = services.Track(NameTask(id, r.Prompt, r.Title == null ? title : null, r.Priority != null));
            }
            job.TaskId = id;
            store.SetPrompt(id, r.Prompt);
            var task = store.GetTask(id) ?? throw new InvalidOperationException("That task isn't in the database any more.");
            job.TaskKey = task.Key;
            if (r.Launch && task.IsClosed) store.MoveTask(id, TaskState.InProgress, byUser: true);   // starting an agent reopens it
            Refresh();
        }

        bool NeedsWorktree(LaunchJob job) => job.MakesWorktree && job.TaskId is long id && Store?.GetTask(id) is { Worktree: null };

        async Task MakeWorktree(LaunchJob job)
        {
            var (repo, key) = (job.Repo, job.TaskKey);
            if (job.Worktree == null || !Directory.Exists(job.Worktree.Value.Path))
            {
                try { job.Worktree = await Task.Run(() => Git.CreateWorktree(repo, key)); }
                catch (Exception ex) { throw new InvalidOperationException("Couldn't make its worktree: " + ex.Message, ex); }
            }
            var w = job.Worktree.Value;
            NeedStore().SetWorktree(job.TaskId.Value, w.Path, w.Branch, w.BaseBranch, w.BaseCommit);
            Refresh();
        }

        Task StartAgent(LaunchJob job)
        {
            var r = job.Request;
            if (!r.Launch) return Task.CompletedTask;
            var task = NeedStore().GetTask(job.TaskId ?? 0) ?? throw new InvalidOperationException("That task isn't in the database any more.");
            if (Launch(task, r.Provider, r.Model, r.Effort, r.Permission, r.Prompt, byUser: true, r.Files, r.PhoneUtc, r.PcName) is string problem) throw new InvalidOperationException(problem);
            return Task.CompletedTask;
        }

        // Starts an agent on a task. Returns why it couldn't, or null.
        string Launch(TaskItem t, string provider, string model, string effort, string permission, string prompt, bool byUser, IReadOnlyList<string> files = null, DateTime? phone = null, string pc = null)
        {
            int working = agents.Count(a => a.Busy), most = AgentLimit.Resolve(Config.MaxAgents);
            if (working >= most) return $"{working} agents are working, which is the most allowed. Try again when one finishes, or raise MaxAgents in {AppConfig.FilePath}.";
            string folder;
            try { folder = TaskRules.AgentFolder(t); }
            catch (WorktreeMissingException ex) { return ex.Message; }
            long? row = null;
            SkreetStore.Try(s =>
            {
                row = s.AddAgent(t.Id, provider, model, effort, permission, folder, t.Title);
                if (t.Status != TaskState.InProgress) s.MoveTask(t.Id, TaskState.InProgress, byUser);
            });
            var agent = Add(new Agent(services, provider)
            {
                Number = nextNumber++, Name = t.Key, Tool = provider, Folder = folder, Permission = permission, Model = model, Effort = effort, TaskId = t.Id, RowId = row
            });
            var problem = agent.Send(TaskRules.TaskPrompt(t, prompt), files, phone, pc: pc);
            if (problem != null) Remove(agent);
            while (agents.Count > KeptAgents && agents.Where(a => !a.Busy).MinBy(a => a.UsedUtc) is Agent oldest) Remove(oldest);
            SaveAgents();
            Refresh();
            return problem;
        }

        async Task NameTask(long id, string prompt, string placeholder, bool keepPriority)
        {
            try
            {
                if (await HelperModels.NameTask(prompt) is not var (title, priority, summary)) return;
                SkreetStore.Try(s =>
                {
                    if (s.GetTask(id) is not TaskItem t) return;
                    s.Rename(id, placeholder != null && t.Title == placeholder ? title : t.Title, summary);
                    if (!keepPriority && t.Priority == "medium") s.SetPriority(id, priority);
                });
                Refresh();
            }
            catch (Exception) { }   // naming is a nicety: the task keeps its placeholder
        }

        void RunDueSchedules()
        {
            List<ScheduleItem> due = null;
            SkreetStore.Try(s => due = s.ClaimDue(DateTime.UtcNow));   // claimed first, so a crash can't start one twice
            foreach (var d in due ?? new())
            {
                TaskItem t = null;
                SkreetStore.Try(s => t = s.GetTask(d.TaskId));
                if (t == null || t.IsClosed) continue;
                bool owed = launches.OwesWorktree(t.Id), kept = owed || TaskWorktrees.IsMissing(t);
                if ((owed ? TaskWorktrees.NotMade(t) : Launch(t, d.Provider, d.Model, d.Effort, d.Permission, t.Prompt, byUser: false)) is not string problem)
                {
                    // It runs, but not unnoticed. There are no alerts here besides these cards.
                    if (TaskDependencies.ScheduleNote(t) is string note) SkreetStore.Try(s => s.AddNeedsYou(t.Id, t.Key, "SkreetOs", "review", note));
                    continue;
                }
                SkreetStore.Try(s =>
                {
                    // A repeating one has its next time: added each time, they'd all start at once when the worktree is back.
                    if (d.Repeat == "none" || !kept) s.AddSchedule(t.Id, DateTime.UtcNow.AddMinutes(5), "none", d.Provider, d.Model, d.Effort, d.Permission);
                    s.AddNeedsYou(t.Id, t.Key, "SkreetOs", "blocked", (kept ? "Its scheduled agent couldn't start. " : "Its scheduled agent couldn't start, so SkreetOs tries again every 5 minutes: ") + problem);
                });
            }
        }

        // ---------------- agents ----------------
        Agent Add(Agent a)
        {
            a.TurnFinished += TurnFinished;
            a.NeedsPermission += (agent, text) => Notice(agent, "approval", text);
            agents.Add(a);
            return a;
        }

        void Remove(Agent a)
        {
            agents.Remove(a);
            SkreetStore.Try(s => s.CloseChat(a.ChatUid));
        }

        void TurnFinished(Agent a)
        {
            // A clean finish puts the task in QA for you to check.
            if (a.TaskId is long id && !a.Failed && !a.Stopped) SkreetStore.Try(s => s.MoveTask(id, TaskState.Qa, byUser: false));
            Notice(a, a.Failed ? "error" : "turn_done", a.Chat.Messages.LastOrDefault(m => !m.IsUser && m.HasText)?.Text ?? (a.Failed ? "The turn failed." : "Finished."));
            SaveAgents();
            Refresh();
        }

        void Notice(Agent a, string kind, string text) =>
            orchestrator.Notice(new AttentionEvent(kind, a.TaskId, a.TaskId is long id ? TaskById(id)?.Key : null, a.Name, Util.OneLine(text, 600), DateTime.UtcNow));

        void SaveAgents()
        {
            Config.Panes = agents.Where(a => a.Chat.SessionId != null).Select(a => a.Save()).ToList();
            SaveConfig();
        }

        static void SaveConfig()
        {
            try { Config.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("SkreetOs couldn't save its settings: " + ex.Message); }
        }

        void Restore()
        {
            foreach (var p in Config.Panes.Where(p => Providers.IsChat(p.Tool) && ChatRunner.IsSessionId(p.SessionId)))
            {
                if (p.TaskId is long id && open.All(t => t.Id != id)) continue;
                var a = Add(new Agent(services, p.Tool, p.SessionId)
                {
                    Number = nextNumber++, Name = p.Name ?? Providers.Or(p.Tool).Speaker, Tool = p.Tool, Folder = p.Folder, Permission = p.Permission,
                    Model = p.Model, Effort = p.Effort, TaskId = p.TaskId, RowId = p.AgentId, ChatUid = SkreetStore.ChatUidOf(p)
                });
                _ = a.LoadHistory(Config);
            }
            SkreetStore.Try(s => s.CloseChatsExcept(agents.Select(a => a.ChatUid)));
        }

        // SkreetOs is closing: no CLI may be left running with nobody to answer it.
        public void StopAll() { foreach (var a in agents) a.Stop(); }

        string IdOf(Agent a) => launchId + "-" + a.Number;
        Agent AgentById(string id) => agents.FirstOrDefault(a => IdOf(a) == id);

        // ---------------- folders and providers ----------------
        static string FullFolder(string folder)
        {
            folder = folder?.Trim();
            if (string.IsNullOrEmpty(folder)) return null;
            if (folder == "~" || folder.StartsWith("~/", StringComparison.Ordinal)) folder = Path.Combine(Platform.Home, folder.Substring(1).TrimStart('/'));
            try { return Path.IsPathFullyQualified(folder) ? Platform.TrimEnd(Path.GetFullPath(folder)) : null; }
            catch (ArgumentException) { return null; }
        }

        List<string> KnownFolders() =>
            new[] { Config.Tasks.Folder, Config.ChatFolder }.Concat(Config.Tasks.Projects).Concat(open.SelectMany(t => new[] { t.ProjectFolder, t.WorkFolder })).Concat(agents.Select(a => a.Folder))
                .Select(FullFolder).Where(f => f != null && Directory.Exists(f)).Distinct(Platform.PathComparer).ToList();

        // To pick from: the projects, not the worktrees tasks have in them.
        List<string> ProjectChoices() => KnownFolders().Where(f => !Git.IsSameOrUnder(f, Git.WorktreeRoot)).ToList();

        string KnownFolder(string folder) => FullFolder(folder) is string want ? KnownFolders().FirstOrDefault(f => f.Equals(want, Platform.PathComparison)) : null;

        // For you: any folder there is, while only this computer can connect.
        string YourFolder(string folder) => KnownFolder(folder) ?? (LocalOnly && FullFolder(folder) is string f && Directory.Exists(f) ? f : null);

        string ProviderOr(string id)
        {
            bool Ready(string p) => Providers.IsChat(p) && services.Availability(p) == null;
            id = id?.Trim().ToLowerInvariant();
            if (Ready(id)) return id;
            var usual = Config.Tasks.Provider ?? "claude";
            return Ready(usual) ? usual : Providers.All.FirstOrDefault(p => Ready(p.Id))?.Id ?? usual;
        }

        // Looks on disk for folders and CLIs, so at most twice a minute, or when a new folder came in.
        RemoteOptions Options()
        {
            if (options != null && DateTime.UtcNow - optionsAt < TimeSpan.FromSeconds(30)) return options;
            optionsAt = DateTime.UtcNow;
            var folders = ProjectChoices();
            return options = new RemoteOptions(folders, folders.FirstOrDefault(),
                Providers.All.Where(p => services.Availability(p.Id) == null).Select(p => new RemoteProvider(p.Id, p.Name)).ToList(), ProviderOr(null), LocalOnly);
        }

        // ---------------- IRemoteHost ----------------
        static RemoteResult Did(string message) => new(true, message);
        static RemoteResult Couldnt(string why) => new(false, why);
        static readonly RemoteResult NoTask = Couldnt("That task isn't in SkreetOs any more."), NoAgent = Couldnt("That agent isn't open in SkreetOs any more.");

        RemoteTaskAgent AgentLine(AgentItem row)
        {
            var name = Providers.Get(row.Provider)?.Speaker ?? row.Provider;
            if (agents.FirstOrDefault(a => a.RowId == row.Id) is not Agent a) return new($"{name} · {row.Activity ?? "not open"}", null, null);
            var what = a.Busy ? a.Activity : Tones.Label(a.Tone) + (a.StatusPhrase != null ? " · " + a.StatusPhrase : "");
            return new($"{name} · {what}", a.Tone.ToString(), IdOf(a));
        }

        static string ScheduleText(ScheduleItem s) =>
            "Starts " + s.FireUtc.ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture) + (s.Repeat is null or "none" ? "" : ", " + s.Repeat);

        Task<RemoteState> IRemoteHost.State() => loop.Do(() =>
        {
            Dictionary<long, string> taskUids = new(), needUids = new();
            if (ShowUids) SkreetStore.Try(s => (taskUids, needUids) = (s.Uids("tasks"), s.Uids("needs_you")));
            var tasks = open.Concat(closed.Take(ShownClosedTasks)).Select(t => new RemoteTask(
                t.Id, t.Key, t.Title, t.Status.ToString(), t.Priority, t.Pinned, t.ProjectName, t.Branch, t.NextSchedule is ScheduleItem next ? ScheduleText(next) : null,
                Enum.GetValues<TaskState>().Where(to => Domain.CanMove(t.Status, to, byUser: true)).Select(to => to.ToString()).ToList(), t.Agents.Select(AgentLine).ToList(), taskUids.GetValueOrDefault(t.Id), TaskDependencies.Line(t))).ToList();
            var list = agents.Select(a => new RemoteAgent(
                IdOf(a), a.Name, a.Provider.Name, a.LastPrompt, a.Tone.ToString(), Tones.Label(a.Tone), a.Activity, a.Folder, a.TaskId,
                a.TaskId is long id ? TaskById(id)?.Key : null, a.Queued,
                $"{a.Chat.Messages.Count}.{a.Chat.Messages.LastOrDefault()?.Text?.Length}.{a.Chat.Messages.LastOrDefault()?.Tools.Count}", ShowUids ? a.ChatUid : null, ShowUids ? a.TurnId?.ToString("N") : null)).ToList();
            var approvals = (from r in Approvals.Pending
                             let a = agents.FirstOrDefault(a => a.Owns(r))
                             where a != null && !a.DecidesPermissionsItself
                             select new RemoteApproval(r.Id, IdOf(a), a.Name, r.Tool, r.Summary, r.Detail, r.Folder, r.Risk.ToString(), r.RiskReason, a.Tool == "claude", r.ExpiresUtc)).ToList();
            return new RemoteState(tasks, list,
                orchestrator.OpenNeedsYou().Select(n => new RemoteNeed(n.Id, n.TaskId, n.TaskKey, n.Agent, n.Reason, n.Text, n.CreatedUtc, needUids.GetValueOrDefault(n.Id))).ToList(), approvals,
                new RemoteOrchestrator(orchestrator.Busy, orchestrator.Watching,
                    orchestrator.History.TakeLast(ShownMessages).Select(m => new RemoteMessage(m.Role, null, m.Text, null, m.AtUtc)).ToList()), Options(), UpdateNow());
        });

        async Task<RemoteTaskDetail> IRemoteHost.TaskDetail(long taskId)
        {
            if (await loop.Do(() => TaskById(taskId)) is not TaskItem t) return null;
            var lost = !TaskWorktrees.IsMissing(t) ? null
                : await Task.Run(() => new RemoteLostWorktree(TaskWorktrees.ArchiveFor(t) is { } a ? $"{a.Contents}, from {a.ArchivedUtc.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture)}" : null));
            return new RemoteTaskDetail(t.Id, t.Prompt, t.Summary, t.WorkFolder, lost);
        }

        // The way out for a task whose worktree folder is gone. Restoring reads a whole archive, so not on the main loop.
        readonly HashSet<long> restoring = new();
        Task<RemoteResult> IRemoteHost.FixWorktree(long taskId, string use) => loop.Do(async () =>
        {
            if (NeedStore().GetTask(taskId) is not TaskItem t) return NoTask;
            if (!TaskWorktrees.IsMissing(t)) return Couldnt($"{t.Key}'s worktree isn't missing any more.");
            if (agents.Any(a => a.TaskId == t.Id && a.Busy) || launches.Starting(t.Id)) return Couldnt($"{t.Key}'s agent is still working.");
            if (!restoring.Add(t.Id)) return Couldnt($"{t.Key}'s worktree is already being restored.");
            try
            {
                var store = NeedStore();
                if (use == "project")
                {
                    if (!TaskWorktrees.UseProjectFolder(store, t.Id)) return Couldnt("Nothing was changed: its worktree may be back.");
                    Refresh();
                    return Did($"{t.Key} works in its project folder now");
                }
                if (use != "archive") return Couldnt("Choose the archive or the project folder.");
                var r = await Task.Run(() => TaskWorktrees.ArchiveFor(t) is { } a ? WorktreeArchive.RestoreTask(store, t, a.Path) : null);
                Refresh();
                return r == null ? Couldnt($"There's no archive of {t.Key}'s worktree to restore.") : r.Ok ? Did($"Restored {t.Key}'s worktree on {r.Branch}") : Couldnt(r.Problem);
            }
            finally { restoring.Remove(t.Id); }
        });

        // Whether a new task in this folder can have a worktree. Only for folders a task may go in: it isn't a way to look around the disk.
        async Task<RemoteWorktreeChoice> IRemoteHost.WorktreeFor(string folder)
        {
            if (await loop.Do(() => YourFolder(folder)) is not string known) return new(false, "Pick a project folder first.");
            var problem = await Task.Run(() => TaskWorktrees.Look(known).Problem);
            return new(problem == null || TaskWorktrees.Unsure(problem), problem);   // not sure: it stays ticked, so it isn't taken for a no
        }

        async Task<RemoteChanges> IRemoteHost.TaskChanges(long taskId)
        {
            var task = await loop.Do(() => TaskById(taskId));
            return await Task.Run(() => RemoteDiffs.List(task));
        }

        async Task<RemoteDiff> IRemoteHost.TaskDiff(long taskId, string fileId)
        {
            var task = await loop.Do(() => TaskById(taskId));
            return await Task.Run(() => RemoteDiffs.Diff(task, fileId));
        }

        Task<IReadOnlyList<RemoteMessage>> IRemoteHost.AgentMessages(string agentId) => loop.Do(() =>
        {
            if (AgentById(agentId) is not Agent a) return null;
            if (!a.Busy) a.Unread = false;   // you're looking at it
            return (IReadOnlyList<RemoteMessage>)a.Chat.Messages.TakeLast(ShownMessages).Select(TaskChats.Message).ToList();
        });

        Task<RemoteFolders> IRemoteHost.AgentFolders(string agentId) =>
            loop.Do(() => AgentById(agentId) is Agent a ? new RemoteFolders(a.Folder, a.TaskId is long id ? TaskById(id)?.Worktree : null) : null);

        // ---------------- a task's earlier chats (src/TaskChats.cs) ----------------
        // Its history on disk is read off the main loop, by one reader at a time (it keeps a list of sessions).
        readonly SyncChats.Transcripts histories = new(() => App.Config);
        readonly object reading = new();

        // The orchestrator chat as kept in the database (up to 1000 messages), else what it holds itself.
        List<RemoteMessage> OrchestratorSaid()
        {
            List<OrchestratorMessage> kept = null;
            SkreetStore.Try(s => kept = s.OrchestratorMessages(1000));
            return (kept ?? orchestrator.History.ToList()).Select(m => new RemoteMessage(m.Role, null, Util.Clip(m.Text, RemoteServer.MaxText), null, m.AtUtc)).ToList();
        }

        // A store that can't be read is a failure the phone shows, not an empty list.
        (TaskItem Task, List<RemotePastChat> Lines, List<PastChat> Chats) PastChats(long taskId)
        {
            if (TaskById(taskId) is not TaskItem t) return default;
            var chats = NeedStore().ChatsOfTask(t.Id);
            var lines = chats.Select(c => TaskChats.Line(c, agents.FirstOrDefault(a => a.ChatUid == c.Id || c.AgentRow != null && a.RowId == c.AgentRow) is Agent a ? IdOf(a) : null)).ToList();
            if (TaskChats.OrchestratorLine(t.Key, TaskChats.About(t.Key, OrchestratorSaid())) is RemotePastChat o) lines.Add(o);
            return (t, lines.OrderByDescending(c => c.ActiveUtc).ToList(), chats);
        }

        Task<IReadOnlyList<RemotePastChat>> IRemoteHost.TaskChats(long taskId) => loop.Do(() => (IReadOnlyList<RemotePastChat>)PastChats(taskId).Lines);

        async Task<RemoteTranscript> IRemoteHost.TaskTranscript(long taskId, string chatId)
        {
            var (task, line, chat, open, said) = await loop.Do(() =>
            {
                var (t, lines, chats) = PastChats(taskId);
                var l = lines?.FirstOrDefault(x => x.Id == chatId);
                var c = chats?.FirstOrDefault(x => x.Id == chatId);
                // An open agent's own messages are the newest, also the ones it hasn't written to disk yet.
                var live = l?.AgentId != null && AgentById(l.AgentId) is Agent a ? a.Chat.Messages.Where(m => m.HasText || m.HasTools).Select(TaskChats.Message).ToList() : null;
                return (t, l, c, live, chatId == TaskChats.Orchestrator && t != null ? TaskChats.About(t.Key, OrchestratorSaid()) : null);
            });
            if (task == null || line == null) return null;
            if (said != null) return TaskChats.Transcript(line, said);
            if (open != null) return TaskChats.Transcript(line, open);
            var read = chat?.SessionId == null ? null : await Task.Run(() => { lock (reading) return histories.Read(chat.Provider, chat.SessionId); });
            return read == null
                ? TaskChats.Transcript(line, null, $"This chat's history isn't on this computer any more: {line.Tool ?? "its CLI"} keeps it, and it couldn't be found or read.")
                : TaskChats.Transcript(line, read.Select(TaskChats.Message).ToList());
        }

        Task<RemoteResult> IRemoteHost.CreateTask(RemoteNewTask r) => loop.Do(async () =>
        {
            if (YourFolder(r.Folder) is not string folder)
                return Couldnt(LocalOnly ? "That folder doesn't exist. Type its full path, such as ~/projects/app." : "Pick a project folder SkreetOs already knows. Add one with: run-linux.sh --folder DIR");
            // Not said: its own worktree, if the folder can have one. Also for a task that starts later.
            var why = r.Worktree == null ? await Task.Run(() => TaskWorktrees.Look(folder).Problem) : null;
            if (TaskWorktrees.Unsure(why)) return Couldnt(why);
            bool own = r.Worktree ?? why == null;
            return await Submit(r.Launch, r.Provider, (provider, prefs) => new NewTaskRequest
            {
                Prompt = r.Prompt, Folder = folder, Title = string.IsNullOrWhiteSpace(r.Title) ? null : Util.OneLine(r.Title, 160), Priority = TaskRules.NormalPriority(r.Priority),
                Launch = r.Launch, Worktree = own, Provider = provider, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission, Files = r.Files, PhoneUtc = DateTime.UtcNow
            });
        });

        Task<RemoteResult> IRemoteHost.CreateProject(string name) => loop.Do(() =>
        {
            var (folder, problem) = ProjectFolders.Create(Config.Tasks, name);
            if (folder == null) return Couldnt(problem);
            SaveConfig();
            options = null;
            return new(true, "Made " + folder, Folder: folder);
        });

        Task<RemoteResult> IRemoteHost.LaunchTask(long taskId, string provider, string prompt, bool startWaiting) => loop.Do(async () =>
        {
            if (TaskById(taskId) is not TaskItem t) return NoTask;
            if (agents.Any(a => a.TaskId == t.Id && a.Busy)) return Couldnt($"{t.Key}'s agent is still working.");
            if (TaskWorktrees.Problem(t) is string gone) return Couldnt(gone);
            if (!startWaiting && TaskDependencies.Problem(NeedStore().GetTask(t.Id)) is string waits) return new(false, waits, Waiting: true);
            return await Submit(true, provider, (id, prefs) => new NewTaskRequest
            {
                TaskId = t.Id, Prompt = string.IsNullOrWhiteSpace(prompt) ? t.Prompt ?? t.Title : prompt, Folder = t.WorkFolder, OwedWorktree = true, StartWaiting = startWaiting,
                Launch = true, Provider = id, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission
            });
        });

        // A worktree of a big repository takes a while: after 20 s the page is told it's still going.
        async Task<RemoteResult> Submit(bool launch, string provider, Func<string, LaunchPrefs, NewTaskRequest> request)
        {
            provider = string.IsNullOrWhiteSpace(provider) ? ProviderOr(null) : provider;
            if (!Providers.IsChat(provider)) return Couldnt("SkreetOs doesn't know that agent.");
            if (launch && services.Availability(provider) is string problem) return Couldnt(problem);
            var job = Enqueue(request(provider, Config.Tasks.For(provider)));
            if (await Task.WhenAny(job.Completion, Task.Delay(TimeSpan.FromSeconds(20))) != job.Completion) return Did("Still starting. It shows up here when it's ready.");
            if (await job.Completion)
                return launch ? new(true, $"Started an agent on {job.TaskKey}", agents.LastOrDefault(a => a.TaskId == job.TaskId) is Agent a ? IdOf(a) : null) : Did($"Created {job.TaskKey}");
            launches.Dismiss(job.Id);
            // Its task began to wait after the page's own look (LaunchTask): the same question.
            if (job.Waiting && job.Request.TaskId != null) return new(false, job.Error, Waiting: true);
            return Couldnt((job.Error ?? "It couldn't be started").TrimEnd('.') + "." + (job.TaskKey != null ? $" {job.TaskKey} is saved; start its agent from there" + (job.Request.Files?.Count > 0 ? ", then add the photos in its chat." : ".") : ""));
        }

        LaunchJob Enqueue(NewTaskRequest r)
        {
            if (r.TaskId == null && r.Folder != Config.Tasks.Folder) { Config.Tasks.Folder = r.Folder; SaveConfig(); options = null; }
            return launches.Enqueue(r);
        }

        Task<RemoteResult> IRemoteHost.MoveTask(long taskId, string to) => loop.Do(() =>
        {
            if (TaskById(taskId) is not TaskItem t) return NoTask;
            if (TaskRules.ParseState(to) is not TaskState state) return Couldnt("Unknown column.");
            return Move(taskId, state, byUser: true) ? Did($"Moved {t.Key} to {TaskRules.StatusName(state)}") : Couldnt(Domain.CantMove(t.Key, t.Status, state, byUser: true));
        });

        Task<RemoteResult> IRemoteHost.SendToAgent(string agentId, string text, IReadOnlyList<string> files) => loop.Do(() =>
        {
            if (AgentById(agentId) is not Agent a) return NoAgent;
            bool waits = a.Busy;
            return a.Send(text, files, DateTime.UtcNow) is string problem ? Couldnt(problem) : Did(waits ? "Queued: it goes out after this turn" : "Sent");
        });

        Task<RemoteResult> IRemoteHost.StopAgent(string agentId) => loop.Do(() =>
        {
            if (AgentById(agentId) is not Agent a) return NoAgent;
            if (!a.Busy) return Couldnt($"{a.Name} isn't working.");
            a.Stop();
            return Did("Stopping " + a.Name);
        });

        Task<RemoteResult> IRemoteHost.SendToOrchestrator(string text) => loop.Do(() =>
        {
            if (orchestrator.Busy) return Couldnt("The orchestrator is still thinking. Try again in a moment.");
            _ = Ask(text);
            return Did("Sent");
        });

        Task<RemoteResult> IRemoteHost.ClearOrchestrator() => loop.Do(() =>
        {
            if (orchestrator.Busy) return Couldnt("The orchestrator is still thinking. Try again in a moment.");
            orchestrator.Clear();
            return Did("Chat cleared");
        });

        async Task Ask(string text)
        {
            try { await orchestrator.SendAsync(text); Refresh(); }
            catch (Exception ex) { orchestrator.Note("✗ The orchestrator failed: " + ex.Message); }
        }

        Task<RemoteResult> IRemoteHost.ResolveNeed(long id) => loop.Do(() =>
        {
            bool done = false;
            SkreetStore.Try(s => done = s.ResolveNeedsYou(id));
            return done ? Did("Done") : Couldnt("That was already dealt with.");
        });

        Task<RemoteResult> IRemoteHost.AnswerApproval(string id, ApprovalChoice choice) => loop.Do(() =>
            Approvals.Pending.FirstOrDefault(r => r.Id == id) is ApprovalRequest r && agents.FirstOrDefault(a => a.Owns(r)) is { DecidesPermissionsItself: false } a && a.Answer(r, choice)
                ? Did(choice == ApprovalChoice.AllowOnce ? "Allowed once" : "Denied") : Couldnt("That request has already ended."));

        // ---------------- ICommandHost ----------------
        // The hub's own tasks and agents, asked for by uid the way a PC's are (src/Sync/SyncCommands.cs, which has checked it).
        // True once PCs are let in: then the page also gets this computer's uids.
        public bool ShowUids { get; set; }

        Task<T> ICommandHost.On<T>(Func<T> run) => loop.Do(run);
        Agent AgentOf(string chat) => agents.FirstOrDefault(a => a.ChatUid == chat);

        string ICommandHost.Send(string chat, string text, IReadOnlyList<string> files, PhoneCommand c) =>
            AgentOf(chat) is Agent a ? a.Send(text, files, c.SentUtc, c) : "That chat isn't open on the hub any more. Start a new agent.";

        CommandEnd ICommandHost.Stop(string chat, Guid turn)
        {
            if (AgentOf(chat) is not Agent a || a.TurnId != turn) return CommandEnd.Refused("That turn has already ended, so nothing was stopped.");
            a.Stop();
            return CommandEnd.Done("Stopping " + a.Name);
        }

        CommandEnd ICommandHost.Answer(string approval, ApprovalChoice choice)
        {
            if (Approvals.Pending.FirstOrDefault(r => r.Id == approval) is not ApprovalRequest r || agents.FirstOrDefault(a => a.Owns(r)) is not { DecidesPermissionsItself: false } a) return CommandEnd.Refused("That request has already ended.");
            if (choice == ApprovalChoice.DenyAndStop && a.Tool != "claude") return CommandEnd.Refused("That agent can only be allowed or denied from here.");
            return a.Answer(r, choice) ? CommandEnd.Done(choice switch { ApprovalChoice.AllowOnce => "Allowed once", ApprovalChoice.DenyAndStop => "Denied, and stopped", _ => "Denied" }) : CommandEnd.Refused("That request has already ended.");
        }

        void ICommandHost.Read(string chat) { if (AgentOf(chat) is { Busy: false } a) a.Unread = false; }

        CommandEnd ICommandHost.AskOrchestrator(string text)
        {
            if (orchestrator.Busy) return CommandEnd.Refused("The orchestrator is still thinking. Try again in a moment.");
            _ = Ask(text);
            return CommandEnd.Done("Sent");
        }

        CommandEnd ICommandHost.ClearOrchestrator()
        {
            if (orchestrator.Busy) return CommandEnd.Refused("The orchestrator is still thinking. Try again in a moment.");
            orchestrator.Clear();
            Refresh();
            return CommandEnd.Done("Chat cleared");
        }

        CommandEnd ICommandHost.Move(long task, TaskState to)
        {
            var t = NeedStore().GetTask(task);
            return Move(task, to, byUser: true) ? CommandEnd.Done($"Moved {t.Key} to {TaskRules.StatusName(to)}") : CommandEnd.Refused(Domain.CantMove(t.Key, t.Status, to, byUser: true));
        }

        async Task<CommandEnd> ICommandHost.Launch(PhoneLaunch l, PhoneCommand c)
        {
            if (l.Task != null && agents.Any(a => a.TaskId == l.Task.Id && a.Busy)) return CommandEnd.Refused($"{l.Task.Key}'s agent is still working.");
            if (l.Task != null && launches.Starting(l.Task.Id)) return CommandEnd.Refused($"An agent is already being started on {l.Task.Key}.");
            var provider = l.Provider ?? ProviderOr(null);
            if (!Providers.IsChat(provider)) return CommandEnd.Refused("SkreetOs there doesn't know that agent.");
            if (services.Availability(provider) is string problem) return CommandEnd.Refused(problem);
            if (!c.Begin()) return null;
            var prefs = Config.Tasks.For(provider);
            var job = launches.Enqueue(new NewTaskRequest
            {
                TaskId = l.Task?.Id, Prompt = l.Prompt, Folder = l.Folder, Title = l.Title, Priority = l.Priority, Launch = true, Worktree = l.Worktree, OwedWorktree = l.Task != null, Provider = provider,
                Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission, Files = l.Files, PhoneUtc = c.SentUtc, PcName = c.From, Halted = c.Halted, StartWaiting = l.StartWaiting
            });
            if (await job.Completion) return CommandEnd.Done("Started an agent on " + job.TaskKey);
            launches.Dismiss(job.Id);
            var why = (job.Error ?? "It couldn't be started").TrimEnd('.') + ".";
            // A new task is there by now, so asking for it again would make a second one.
            return l.Task == null && job.TaskKey != null ? CommandEnd.Done($"{job.TaskKey}{SyncCommand.NoAgent}{why} Start it from the task.") : CommandEnd.Refused(why);
        }

        void ICommandHost.Filed(long task, string prompt, bool named, bool ranked)
        {
            if (services.Helpers && (!named || !ranked)) _ = services.Track(NameTask(task, prompt, named ? null : Util.OneLine(prompt, 70), ranked));
        }

        void ICommandHost.Changed() => Refresh();
        void ICommandHost.DropEnded() { foreach (var a in agents) a.DropEnded(); }

        // ---------------- ILocalChats ----------------
        // What the profile's PCs see of this computer's own chats (src/Sync/SyncPeers.cs).
        readonly SyncChats.Transcripts transcripts = new(() => App.Config);
        IReadOnlyList<ChatMessage> ILocalChats.Transcript(string provider, string sessionId) => transcripts.Read(provider, sessionId);
        Task<T> ILocalChats.Look<T>(Func<LocalNow, T> look) => loop.Do(() => look(new LocalNow(
            agents.Select(a => new LocalChat(a.ChatUid, a.Chat, a.Tone.ToString(), a.Activity, a.Busy, a.TurnId, a.Queued)).ToList(),
            (from r in Approvals.Pending
             let a = agents.FirstOrDefault(a => a.Owns(r))
             where a != null && !a.DecidesPermissionsItself
             select new LocalApproval(r, a.ChatUid, a.Tool == "claude")).ToList(), orchestrator.Busy, orchestrator.Watching)));

        // ---------------- IOrchestratorHost ----------------
        string IOrchestratorHost.Snapshot()
        {
            Refresh();
            var sb = new StringBuilder();
            sb.AppendLine("Now: " + DateTime.Now.ToString("ddd d MMM yyyy HH:mm", CultureInfo.InvariantCulture));
            sb.AppendLine("Default project folder: " + (Config.Tasks.Folder ?? "(none)"));
            sb.AppendLine("Default framework: " + ProviderOr(null) + " (available: " + string.Join(", ", Providers.All.Where(p => services.Availability(p.Id) == null).Select(p => p.Id)) + ")");
            sb.AppendLine("Known folders: " + string.Join(" | ", ProjectChoices().Take(8)));
            sb.AppendLine().AppendLine($"Open tasks ({open.Count}):");
            foreach (var t in open.Take(40))
            {
                var a = agents.LastOrDefault(a => a.TaskId == t.Id);
                sb.AppendLine($"- {t.Key} [{TaskRules.StatusName(t.Status)}, {t.Priority}] {t.Title} · {t.ProjectName} · " +
                    (a == null ? "no open agent" : $"agent {a.Name}: {(a.Busy ? "working" : Tones.Label(a.Tone))}" + (a.Detail is string d ? " (" + d + ")" : "")) + (t.Branch != null ? " · branch " + t.Branch : "") + (TaskWorktrees.IsMissing(t) ? " · worktree folder missing" : "") + TaskDependencies.ForOrchestrator(t));
                if (!string.IsNullOrWhiteSpace(t.Summary)) sb.AppendLine("  " + Util.OneLine(t.Summary, 200));
            }
            var needs = orchestrator.OpenNeedsYou();
            if (needs.Count > 0)
            {
                sb.AppendLine().AppendLine("Open NEEDS-YOU items (already raised; don't repeat them):");
                foreach (var n in needs.Take(15)) sb.AppendLine($"- {n.TaskKey ?? "-"} | {n.Reason} | {Util.OneLine(n.Text, 160)}");
            }
            return sb.ToString();
        }

        async Task<string> IOrchestratorHost.Execute(OrchestratorAction a)
        {
            try
            {
                if (a.Type == OrchestratorActions.CreateTask) return await CreateFor(a);
                if (a.Type == OrchestratorActions.SetDependencies)
                {
                    var set = TaskDependencies.Execute(Store, a);
                    Refresh();
                    return set;
                }
                if (TaskByKey(a.TaskKey) is not TaskItem t) return "✗ No task " + a.TaskKey;
                var provider = ProviderOr(a.Provider);
                var prefs = Config.Tasks.For(provider);
                var agent = agents.LastOrDefault(x => x.TaskId == t.Id);
                switch (a.Type)
                {
                    case OrchestratorActions.LaunchAgent:
                        if (agent?.Busy == true) return $"✗ {t.Key}'s agent is still working";
                        if (TaskWorktrees.Problem(t) is string gone) return "✗ " + gone;
                        if (a.StartAnyway != true && TaskDependencies.Problem(NeedStore().GetTask(t.Id)) is string waits) return "✗ Not started: " + waits;
                        var job = Enqueue(new NewTaskRequest
                        {
                            TaskId = t.Id, Prompt = string.IsNullOrWhiteSpace(a.Prompt) ? t.Prompt ?? t.Title : a.Prompt, Folder = t.WorkFolder, OwedWorktree = true, StartWaiting = a.StartAnyway == true,
                            Launch = true, Provider = provider, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission
                        });
                        return await job.Completion ? $"✓ Started an agent on {t.Key}" : $"✗ Couldn't start an agent on {t.Key}: {job.Error}";
                    case OrchestratorActions.MessageAgent:
                        if (agent == null) return $"✗ {t.Key} has no open agent (launch one instead)";
                        if (agent.Busy) return $"✗ {t.Key}'s agent is busy; not sent";
                        return agent.Send(a.Text) is string problem ? "✗ " + problem : $"✓ Sent to {t.Key}'s agent";
                    case OrchestratorActions.MoveTask:
                        if (TaskRules.ParseState(a.Status) is not TaskState to) return "✗ Unknown status " + a.Status;
                        // The orchestrator acts only on the person's messages, so it may reopen a closed task like they can.
                        return Move(t.Id, to, byUser: true) ? $"✓ Moved {t.Key} to {TaskRules.StatusName(to)}" : "✗ " + Domain.CantMove(t.Key, t.Status, to, byUser: true);
                    case OrchestratorActions.Schedule:
                        if (!DateTime.TryParse(a.When, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var when)) return "✗ Unreadable time " + a.When;
                        if (when.ToUniversalTime() < DateTime.UtcNow.AddMinutes(-1)) return "✗ That time has passed";
                        if (TaskWorktrees.Problem(t) is string missing) return "✗ Not scheduled: " + missing;
                        if (launches.OwesWorktree(t.Id)) return $"✗ Not scheduled: {t.Key} doesn't have its own worktree yet. Start an agent on it first.";
                        var store = NeedStore();
                        if (!string.IsNullOrWhiteSpace(a.Prompt)) store.SetPrompt(t.Id, a.Prompt);
                        store.AddSchedule(t.Id, when.ToUniversalTime(), "none", provider, prefs.Model, prefs.Effort, prefs.Permission);
                        Refresh();
                        return $"✓ {t.Key} scheduled for " + when.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);
                    default: return "✗ Unknown action " + a.Type;
                }
            }
            catch (Exception ex) { return "✗ " + a.Type + " failed: " + ex.Message; }
        }

        async Task<string> CreateFor(OrchestratorAction a)
        {
            if (string.IsNullOrWhiteSpace(a.Prompt) && string.IsNullOrWhiteSpace(a.Title)) return "✗ A task needs a prompt";
            // Only folders SkreetOs already works in: a model's answer must not point an agent at / or ~/.ssh.
            var folder = KnownFolder(a.Folder) ?? KnownFolder(Config.Tasks.Folder);
            if (folder == null) return "✗ No project folder to file it in. Create the first task in that folder yourself.";
            folder = TaskWorktrees.ProjectOf(folder, open);
            var own = await Task.Run(() => TaskWorktrees.ForOrchestrator(a.Worktree, folder));
            if (own.Refused != null) return "✗ Not filed: " + own.Refused;
            var provider = ProviderOr(a.Provider);
            var prefs = Config.Tasks.For(provider);
            bool launch = string.Equals(a.Status, "launch", StringComparison.OrdinalIgnoreCase);
            var job = Enqueue(new NewTaskRequest
            {
                Prompt = a.Prompt ?? a.Title, Folder = folder, Title = a.Title, Priority = TaskRules.NormalPriority(a.Priority), Launch = launch,
                Worktree = own.Own,   // also when it's for later: a launch or schedule on it then finds the worktree there
                Provider = provider, Model = prefs.Model, Effort = prefs.Effort, Permission = prefs.Permission
            });
            if (!await job.Completion) return job.TaskKey == null ? "✗ Couldn't file the task: " + job.Error : $"✗ {job.TaskKey} is filed, but no agent was started: {job.Error}";
            return $"✓ Created {job.TaskKey} · {Util.OneLine(a.Title ?? a.Prompt, 70)}" + (launch ? " · agent started" : "") + own.Note +
                   (KnownFolder(a.Folder) == null && !string.IsNullOrWhiteSpace(a.Folder) ? $" · in {folder} ({a.Folder} isn't a folder SkreetOs knows)" : "");
        }
    }
}
