using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SkreetOs
{
    // What an agent needs from outside. Tests replace the parts that start real CLIs.
    internal sealed class AgentServices
    {
        public delegate Task<int> TurnRunner(ChatSession chat, string prompt, TurnOptions o, Action<ChatMessage> onMessage, Action<string, string> onActivity,
                                             Action<string> onAlert, Action<Process> registerProcess, Func<bool> wasStopped, Action onLine);

        public MainLoop Loop { get; init; }
        public TurnRunner Run { get; init; } = ChatRunner.RunTurn;
        public Func<string, string> Availability { get; init; } = ChatRunner.Availability;
        internal int ActiveHelpers { get; private set; }
        internal async Task Track(Task helper)
        {
            ActiveHelpers++;
            try { await helper; }
            finally { ActiveHelpers--; }
        }

        public bool Helpers { get; init; } = true;     // small model calls: status phrases and task names
    }

    // One chat with one CLI: what a chat pane is in the Windows app (ChatPane.xaml.cs), without the window. Each message runs
    // the CLI once; messages sent meanwhile wait their turn. Use it from the main loop only.
    internal sealed class Agent
    {
        static readonly string[] ImageTypes = { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

        readonly AgentServices services;
        // From: the command a message from the phone came with, when that went through the sync list (Sync/SyncCommands.cs). Phone: when it was written there.
        // Pc: it came from that PC instead.
        sealed record Message(string Prompt, List<string> Images, DateTime? Phone, PhoneCommand From, string Pc);
        Queue<Message> queued = new();
        readonly HashSet<string> grantDirs = new(Platform.PathComparer);   // folders of attached files
        readonly HashSet<string> allowedLive = new(StringComparer.OrdinalIgnoreCase);   // tools you allowed during this turn
        Process process;
        RunTracker tracker;
        string hookToken;
        bool stopping, refused;

        public int Number { get; init; }
        public string Name { get; init; }
        public string Tool { get; init; }
        public string Folder { get; init; }
        public string Permission { get; init; }
        public string Model { get; init; }
        public string Effort { get; init; }
        public long? TaskId { get; init; }
        public long? RowId { get; init; }          // its row in the agents table
        public string ChatUid { get; init; } = SkreetStore.NewUid();   // its chat's lasting id (Store.Chats.cs)
        public ChatSession Chat { get; }

        public bool Busy { get; private set; }
        public bool Failed { get; private set; }
        public bool Unread { get; set; }
        public bool Stopped { get; private set; }   // the last turn was stopped by you
        public string LastPrompt { get; private set; }
        public string StatusPhrase { get; private set; }
        public DateTime UsedUtc { get; private set; } = DateTime.UtcNow;
        public int Queued => queued.Count;
        public ChatProvider Provider => Providers.Or(Tool);

        public event Action<Agent> TurnFinished;
        public event Action<Agent, string> NeedsPermission;

        public Agent(AgentServices services, string tool, string sessionId = null)
        {
            this.services = services;
            Tool = tool;
            Chat = new ChatSession { Tool = tool, SessionId = sessionId };
        }

        // Claude in Auto mode answers its own permission requests.
        public bool DecidesPermissionsItself => Tool == "claude" && (Permission ?? Provider.DefaultPermission) == "auto";
        public Guid? TurnId => Busy ? tracker?.Id : null;
        public bool Owns(ApprovalRequest r) => hookToken != null && r.Token == hookToken;

        public string Detail => tracker != null && !Domain.IsTerminal(tracker.State) ? tracker.Latest?.Detail : null;
        public string Activity => Busy ? Detail ?? StatusPhrase ?? Chat.Activity ?? "Working" : StatusPhrase;

        public AgentTone Tone =>
            Busy ? (!DecidesPermissionsItself && Approvals.Pending.Any(Owns) ? AgentTone.NeedsYou : AgentTone.Working)
            : Failed ? AgentTone.Error : refused ? AgentTone.NeedsYou : Unread ? AgentTone.Review : AgentTone.Idle;

        // Sends a message, or queues it while a turn runs. Returns why it couldn't, or null.
        public string Send(string text, IReadOnlyList<string> files = null, DateTime? phone = null, PhoneCommand from = null, string pc = null)
        {
            if (stopping) return Name + " is stopping. Try again in a moment.";
            if (!Busy && services.Availability(Tool) is string problem) return problem;
            if (TaskWorktrees.Problem(TaskId, Folder) is string gone) return gone;
            if (!Directory.Exists(Folder)) return "Its folder doesn't exist any more.";
            var (prompt, images) = Attach((text ?? "").Trim(), files ?? Array.Empty<string>());
            if (prompt == "") return "Write a message first.";
            var message = new Message(prompt, images, phone, from, from?.From ?? pc);
            if (Busy) queued.Enqueue(message);
            else if (from?.Begin() != false) _ = Work(message);
            return null;
        }

        (string Prompt, List<string> Images) Attach(string prompt, IReadOnlyList<string> files)
        {
            var images = new List<string>();
            if (files.Count == 0) return (prompt, images);
            var listed = new List<string>();
            foreach (var f in files)
            {
                if (Path.GetDirectoryName(f) is string d) grantDirs.Add(d);
                if (Provider.AttachesImages && ImageTypes.Contains(Path.GetExtension(f).ToLowerInvariant())) images.Add(f); else listed.Add(f);
            }
            if (listed.Count == 0) return (prompt == "" ? "See the attached image(s)." : prompt, images);
            return ((prompt == "" ? "Look at these files." : prompt) + "\n\nAttached files:\n" + string.Join("\n", listed.Select(f => "- " + f)), images);
        }

        // Messages whose time ran out, or that may not be sent any more.
        public void DropEnded() => queued = new(queued.Where(m => m.From?.Over != true));

        // The next one that may still go out, or null.
        Message Next()
        {
            while (queued.TryDequeue(out var m)) if (m.From?.Begin() != false) return m;
            return null;
        }

        public void Stop()
        {
            if (!Busy || stopping) return;
            stopping = true;
            Kill();
        }

        void Kill()
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }   // it just ended
        }

        async Task Work(Message message)
        {
            Busy = true;
            Failed = Stopped = Unread = refused = false;
            int code = -1;
            try
            {
                while (true)
                {
                    code = -1;
                    code = await Turn(message);
                    if (queued.Count == 0 || code != 0 || stopping || string.IsNullOrEmpty(Chat.SessionId)) break;
                    if (!Directory.Exists(Folder)) break;   // gone during the turn: the next one would start somewhere else
                    if (Next() is not Message next) break;
                    message = next;
                }
            }
            catch (Exception ex) { Note("Could not run the CLI: " + ex.Message); }
            finally
            {
                message.From?.NotSent("Its agent couldn't be started there.");   // says nothing once one was
                DropEnded();
                while (queued.TryDequeue(out var unsent))
                {
                    unsent.From?.NotSent("The turn it waited for was stopped or failed.");
                    Note("This message wasn't sent, because the agent stopped first or its folder is gone:\n\n" + unsent.Prompt);
                }
                Stopped = stopping;
                Failed = !stopping && code != 0;
                Unread = !stopping;
                if (stopping) refused = false;   // you stopped it, so you've dealt with it
                Busy = stopping = false;
                UsedUtc = DateTime.UtcNow;
            }
            TurnFinished?.Invoke(this);
        }

        async Task<int> Turn(Message message)
        {
            var (prompt, images, phone, from, pc) = message;
            var loop = services.Loop;
            refused = false;
            allowedLive.Clear();
            LastPrompt = prompt;
            Chat.Messages.Add(new ChatMessage
            {
                Role = "user", Ts = DateTime.UtcNow, PhoneUtc = phone, PcName = pc, Text = prompt + (images.Count > 0 ? "\n\nAttached files:\n" + string.Join("\n", images.Select(i => "- " + i)) : "")
            });
            var run = tracker = new RunTracker();
            run.Move(RunState.Starting);
            SaveChat();
            long? id = null;
            SkreetStore.Try(s => id = s.StartRun(Number, Tool, Chat.SessionId));
            // A follow-up puts the task back in progress (from QA or Backlog; closed tasks stay closed).
            if (TaskId is long task) SkreetStore.Try(s => s.MoveTask(task, TaskState.InProgress, byUser: false));
            run.Moved += (_, to) => { if (id is long r) SkreetStore.Try(s => s.UpdateRun(r, to, Chat.SessionId)); };
            hookToken = Tool is "claude" or "codex" ? StatusPipe.NewToken(e => loop.Post(() => OnHook(run, e))) : null;
            if (services.Helpers && App.Config.Helpers?.LiveStatus == true) _ = services.Track(NameStatus(prompt, run, id));
            int code = -1;
            try
            {
                code = await services.Run(Chat, prompt, new TurnOptions
                {
                    Folder = Folder, Permission = Permission ?? Provider.DefaultPermission, Model = Model, Effort = Effort, Images = images, HookToken = hookToken,
                    Context = Facts(), AddDirs = Provider.NeedsFileFolders ? grantDirs.Where(Directory.Exists).ToList() : new()
                },
                m => loop.Post(() => { m.ProjectFolder = Folder; Chat.Messages.Add(m); }),
                (_, _) => { },
                text => loop.Post(() => OnRefused(text)),
                p => { process = p; from?.Sent(); if (stopping) Kill(); },   // Stop was pressed while it was starting
                () => stopping,
                () => loop.Post(() => { if (run == tracker) run.Observe(new StatusObservation(ObservationSource.Stream, RunState.Running, DateTime.UtcNow)); }));
                if (code == 0) from?.Sent();
                return code;
            }
            finally
            {
                process = null;
                run.Finish(code, stopping);
                StatusPipe.Release(hookToken);   // also ends its permission requests
                hookToken = null;
                if (RowId is long row) SkreetStore.Try(s => s.UpdateAgent(row, Chat.SessionId));
                SaveChat();
            }
        }

        // Your saved facts for this folder and task (ContextStore.cs), as in the Windows app.
        string Facts()
        {
            if (!App.Config.ContextInject) return null;
            try
            {
                string key = null;
                if (TaskId is long id) SkreetStore.Try(s => key = s.GetTask(id)?.Key);
                var text = ContextStore.ForTarget(new ContextTarget(Folder, key, Tool)).Text;
                return text == "" ? null : text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        void OnHook(RunTracker run, HookEvent e)
        {
            if (run != tracker || StatusPipe.Reading(e) is not var (state, detail)) return;
            run.Observe(new StatusObservation(ObservationSource.Hook, state, DateTime.UtcNow, detail));
        }

        // Claude was refused something. A tool you allowed live this turn doesn't count: its first try is still listed.
        void OnRefused(string text)
        {
            if (Chat.Denials.All(d => allowedLive.Contains(d.Rule.Split('(')[0]))) return;
            refused = true;
            NeedsPermission?.Invoke(this, text);
        }

        public bool Answer(ApprovalRequest r, ApprovalChoice choice)
        {
            if (choice is ApprovalChoice.AllowOnce or ApprovalChoice.AllowSession && r.Tool != null) allowedLive.Add(r.Tool);
            return Approvals.Resolve(r.Id, choice);
        }

        async Task NameStatus(string prompt, RunTracker run, long? id)
        {
            string phrase = null;
            try { phrase = await HelperModels.StatusPhrase(prompt); } catch (Exception) { }   // a nicety: the agent works without it
            if (phrase == null || run != tracker) return;
            StatusPhrase = phrase;
            if (id is long r) SkreetStore.Try(s => s.SetRunPhrase(r, phrase));
            if (RowId is long row) SkreetStore.Try(s => s.UpdateAgent(row, activity: phrase));
        }

        void Note(string text) => Chat.Messages.Add(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = text, Ts = DateTime.UtcNow });

        // A turn is starting or has just ended.
        void SaveChat()
        {
            var row = new ChatRow(ChatUid, Tool)
            {
                Name = Name, Model = Model ?? Chat.Messages.LastOrDefault(m => !m.IsUser && !string.IsNullOrEmpty(m.Model))?.Model,
                Title = ChatRow.TitleOf(Chat.Messages.FirstOrDefault(m => m.IsUser)?.Text), SessionId = Chat.SessionId, Folder = Folder, TaskId = TaskId, AgentId = RowId
            };
            SkreetStore.Try(s => s.SaveChat(row, used: true));
        }

        // ---------------- across restarts ----------------
        public PaneState Save() => new()
        {
            Tool = Tool, SessionId = Chat.SessionId, ChatId = ChatUid, Folder = Folder, Permission = Permission, Model = Model, Effort = Effort, Name = Name, TaskId = TaskId, AgentId = RowId
        };

        // Shows the chat so far, from the CLI's own history. Reading it can take a while, so not on the main loop.
        public async Task LoadHistory(AppConfig config)
        {
            var session = Chat.SessionId;
            if (session == null || Scanner.ById(Tool) is not Source source) return;
            List<ChatMessage> messages = null;
            try
            {
                messages = await Task.Run(() =>
                {
                    var root = Scanner.RootOf(config, source);
                    return source.List(root).FirstOrDefault(s => s.Id == session) is SessionInfo found ? source.Get(root, found) : null;
                });
            }
            catch (Exception) { }   // an unreadable log: the chat still continues, it just starts empty here
            if (messages == null || Chat.Messages.Count > 0) return;
            foreach (var m in messages) Chat.Messages.Add(m);
            LastPrompt = messages.LastOrDefault(m => m.IsUser)?.Text;
        }
    }
}
