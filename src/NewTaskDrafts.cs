using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkreetOs
{
    // What the New task sheet asks for. MainWindow.Tasks.cs files the task and launches or schedules its agent.
    public sealed class NewTaskRequest
    {
        public string Prompt { get; init; }
        public string Folder { get; init; }
        public string Title { get; init; }          // null = a helper model names it
        public string Priority { get; init; }       // null = automatic
        public long? TaskId { get; init; }          // an existing task to add the agent to; null = a new task
        public bool Launch { get; init; }
        public string Provider { get; init; }
        public string Model { get; init; }          // null = the CLI's default
        public string Effort { get; init; }
        public string Permission { get; init; }
        public DateTime? StartUtc { get; init; }    // null = now
        public string Repeat { get; init; } = "none";
        public bool Worktree { get; init; }         // give the task its own git worktree (if it hasn't one)
        public bool WorktreeLater { get; init; }    // filed without an agent: its first one gets the worktree then
        public bool OwedWorktree { get; init; }     // not started from the sheet, so nobody chose: it makes the worktree the task is owed, looked up when its turn comes
        public System.Collections.Generic.IReadOnlyList<string> Files { get; init; }   // photos and files for its first message; null = none
        public DateTime? PhoneUtc { get; init; }    // asked for from the phone, then; null = here
        public string PcName { get; init; }         // not from the phone but from this PC (only on a hub)
        internal Func<string> Halted { get; init; }  // asked before each step: why it may not go on, null = it may. A retry is yours, so it isn't asked
        public bool UseProjectFolder { get; init; } // you chose the project folder for a task whose worktree is gone (TaskWorktrees.cs)
        public IReadOnlyList<long> WaitsOn { get; init; }   // a new task: the tasks it waits for (TaskDependencies.cs); null = none
        public bool StartWaiting { get; init; }     // you were told that the task still waits on others, and start it anyway
        public string RestoreArchive { get; init; } // restore this archived worktree instead (WorktreeRestore.cs); null = none
    }

    // Everything typed or picked in the New task sheet, so closing it (Esc, Cancel, a click outside) or a failed launch
    // never loses it. NewTaskSheet captures and restores it; NewTaskDraftStore keeps it until a launch succeeds.
    public sealed class NewTaskDraft
    {
        public string Prompt { get; set; }
        public string Title { get; set; }
        public string Folder { get; set; }
        public string Priority { get; set; }
        public bool Launch { get; set; } = true;
        public bool? OwnWorktree { get; set; }     // what you picked yourself for the worktree box; null = it follows the folder
        public bool SkipRestore { get; set; }      // you unticked "Restore its archived worktree"
        public string Provider { get; set; }
        public string Model { get; set; }          // the model box's text; null = Default
        public string Effort { get; set; }
        public string Permission { get; set; }
        public bool Later { get; set; }
        public DateTime? Day { get; set; }
        public string Time { get; set; }
        public string Repeat { get; set; }
        public bool Advanced { get; set; }
        public List<long> WaitsOn { get; set; }    // the tasks a new task waits for; null = none
        public long? ForTaskId { get; set; }       // "Start an agent on" this task; null = a new task
        [JsonIgnore] public long? JobId { get; set; }   // the launch job it came back from (this session only)

        [JsonIgnore] public bool IsEmpty => string.IsNullOrWhiteSpace(Prompt) && string.IsNullOrWhiteSpace(Title);

        public NewTaskDraft Copy() => (NewTaskDraft)MemberwiseClone();
    }

    // Drafts by sheet context (a new task, or "Start an agent on" a task), plus the drafts of submissions still
    // launching. Saved to new-task-drafts.json on every change, so a restart mid-launch doesn't lose them either.
    //   { "Drafts": { "new": {…}, "42": {…} }, "Pending": [ {…} ] }
    public sealed class NewTaskDraftStore
    {
        readonly string path;
        readonly Dictionary<string, NewTaskDraft> drafts = new();
        readonly Dictionary<long, NewTaskDraft> pending = new();   // launch job id → its draft, until it succeeds

        sealed class FileShape
        {
            public Dictionary<string, NewTaskDraft> Drafts { get; set; }
            public List<NewTaskDraft> Pending { get; set; }
        }

        public static string DefaultPath => Path.Combine(AppConfig.Dir, "new-task-drafts.json");

        // path: null = keep it in memory only.
        public NewTaskDraftStore(string path)
        {
            this.path = path;
            Load();
        }

        static string Key(long? taskId) => taskId?.ToString(CultureInfo.InvariantCulture) ?? "new";

        public NewTaskDraft Get(long? taskId) => drafts.TryGetValue(Key(taskId), out var d) ? d.Copy() : null;

        // Keeps what the sheet held when it was dismissed; an empty sheet clears its draft.
        public void Put(NewTaskDraft d)
        {
            if (d == null) return;
            if (d.IsEmpty) drafts.Remove(Key(d.ForTaskId));
            else drafts[Key(d.ForTaskId)] = d.Copy();
            Save();
        }

        public void Remove(long? taskId)
        {
            if (drafts.Remove(Key(taskId))) Save();
        }

        // The sheet submitted d as launch job jobId: it leaves the sheet's slot (so the next New task starts clean)
        // and is held as pending until the job succeeds.
        public void Submitted(long jobId, NewTaskDraft d)
        {
            if (d == null) return;
            drafts.Remove(Key(d.ForTaskId));
            if (d.JobId is long old) pending.Remove(old);   // an edited failed job, replaced by this one
            var held = d.Copy();
            held.JobId = jobId;
            pending[jobId] = held;
            Save();
        }

        // Job jobId failed. Its draft goes back into the sheet (under its task if the job had already filed one) unless
        // something else is being drafted there; it stays pending either way, so it's kept until success or dismissal.
        // Returns the draft to restore from the failed row's Edit button.
        public NewTaskDraft Failed(long jobId, long? filedTaskId)
        {
            if (!pending.TryGetValue(jobId, out var d)) return null;
            if (filedTaskId != null) d.ForTaskId = filedTaskId;
            var key = Key(d.ForTaskId);
            if (!drafts.TryGetValue(key, out var there) || there.IsEmpty || there.JobId == jobId) drafts[key] = d.Copy();
            Save();
            return d.Copy();
        }

        // Job jobId launched: its draft is done with, wherever it is.
        public void Succeeded(long jobId)
        {
            bool changed = pending.Remove(jobId);
            foreach (var key in drafts.Where(kv => kv.Value.JobId == jobId).Select(kv => kv.Key).ToList()) { drafts.Remove(key); changed = true; }
            if (changed) Save();
        }

        // The failed row was dismissed: stop tracking it as pending, but keep any text that went back into the sheet.
        public void Dismissed(long jobId)
        {
            bool changed = pending.Remove(jobId);
            foreach (var d in drafts.Values.Where(d => d.JobId == jobId)) { d.JobId = null; changed = true; }
            if (changed) Save();
        }

        public int PendingCount => pending.Count;

        void Load()
        {
            if (path == null || !File.Exists(path)) return;
            try
            {
                var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path));
                foreach (var (k, d) in shape?.Drafts ?? new())
                    if (d != null && !d.IsEmpty) drafts[k] = d;
                // Submissions that were still launching when SkreetOs last closed: back into the sheet where there's room.
                // (A job that had filed its task left the prompt on the task as well.)
                bool moved = false;
                foreach (var d in shape?.Pending ?? new())
                {
                    if (d == null || d.IsEmpty) continue;
                    var key = Key(d.ForTaskId);
                    if (!drafts.ContainsKey(key)) { drafts[key] = d; moved = true; }
                }
                if (moved || (shape?.Pending?.Count ?? 0) > 0) Save();
            }
            catch { }   // a damaged file is just an empty draft
        }

        void Save()
        {
            if (path == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                if (drafts.Count == 0 && pending.Count == 0) { if (File.Exists(path)) File.Delete(path); return; }
                var shape = new FileShape { Drafts = drafts, Pending = pending.Values.ToList() };
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(shape, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        }
    }
}
