using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // A chat as sync needs it: whether its text is on the hub, and where to find it again (7.4). SentUtc: when all of it was.
    internal sealed record ChatToCopy(string Uid, string Provider, string SessionId, DateTime ActiveUtc, string Load, long Next, DateTime? SentUtc)
    {
        // The hub had everything after the chat was last used.
        public bool Complete => SentUtc is DateTime at && at >= ActiveUtc;
    }

    // What the chats table is told about an open chat. Folder is only used to find its project; it isn't stored.
    public sealed record ChatRow(string Uid, string Provider)
    {
        public string Name { get; init; }        // your own name for it; null = named after its model
        public string Model { get; init; }
        public string Title { get; init; }       // ChatRow.TitleOf its first message
        public string SessionId { get; init; }   // the CLI's id for it, to find its transcript again. Never synced
        public string Folder { get; init; }
        public long? TaskId { get; init; }
        public long? AgentId { get; init; }      // its row in agents

        const int MaxTitle = 160;
        static readonly Regex TaskLine = new(@"^Task [A-Z]{2,5}-\d{3,} \(tracked in SkreetOs's task queue\)\.\s*", RegexOptions.Compiled);

        // A chat's title: its first message on one line, without what SkreetOs adds: your saved facts (some CLIs keep them in the
        // transcript), the task line, and the attached files, whose paths are this computer's. A long one ends at a whole word, because half a key no longer looks like one to
        // the check for keys (docs/SYNC.md 4.5).
        public static string TitleOf(string message)
        {
            var text = message ?? "";
            var facts = text.IndexOf(ContextStore.InjectedEnd, StringComparison.Ordinal);
            if (facts >= 0) text = text.Substring(facts + ContextStore.InjectedEnd.Length).TrimStart();
            foreach (var added in new[] { "\n\nAttached files:", "\n\n🖼 " })
                if (text.IndexOf(added, StringComparison.Ordinal) is var at && at >= 0) text = text.Substring(0, at);
            text = Regex.Replace(TaskLine.Replace(text, ""), @"\s+", " ").Trim();
            if (text.Length > MaxTitle) text = text.Substring(0, Math.Max(0, text.LastIndexOf(' ', MaxTitle)));
            return text == "" ? null : text;
        }
    }

    // The chats held in SkreetOs (a chat pane, or an agent on Linux), each with an id that outlives restarts, new CLI sessions and
    // closing. The id is saved with the pane (PaneState.ChatId). Chat text isn't stored here.
    public sealed partial class SkreetStore
    {
        // Adds the chat, or brings its row up to date, and marks it open. used: a message is being sent, or a turn just ended.
        public void SaveChat(ChatRow c, bool used = false)
        {
            if (!SyncReady) return;   // HeldBack says why
            if (!IsUid(c.Uid)) throw new ArgumentException("Not a chat id.");
            Db.InTransaction(() =>
            {
                long? task = c.TaskId, project = null;
                if (task != null && (project = Db.Scalar("SELECT project_id FROM tasks WHERE id=?", task) as long?) == null) task = null;
                if (project == null && !string.IsNullOrWhiteSpace(c.Folder))
                    project = Db.Scalar("SELECT id FROM projects WHERE folder=?", Platform.TrimEnd(System.IO.Path.GetFullPath(c.Folder))) as long?;
                var now = DateTime.UtcNow;
                // What isn't known right now (a chat reopened from history has no task here) doesn't erase what was.
                if (Db.Exec("UPDATE chats SET name=?, model=COALESCE(?, model), title=COALESCE(title, ?), session_id=COALESCE(?, session_id), task_id=COALESCE(?, task_id), " +
                            "project_id=COALESCE(?, project_id), active_at=CASE WHEN ? THEN ? ELSE active_at END, closed_at=NULL WHERE uid=?",
                            c.Name, c.Model, c.Title, c.SessionId, task, project, used, now, c.Uid) == 0)
                    Db.Exec("INSERT INTO chats(uid, name, provider, model, title, session_id, task_id, project_id, created_at, active_at) VALUES(?,?,?,?,?,?,?,?,?,?)",
                            c.Uid, c.Name, c.Provider, c.Model, c.Title, c.SessionId, task, project, now, now);
                if (c.AgentId is long agent) Db.Exec("UPDATE agents SET chat_uid=? WHERE id=? AND chat_uid IS NOT ?", c.Uid, agent, c.Uid);
                return 0;
            });
        }

        // Its pane was closed, or shows another chat now. A chat that never had a message has no row, and needs none.
        public void CloseChat(string uid)
        {
            if (SyncReady) Db.Exec("UPDATE chats SET closed_at=? WHERE uid=? AND closed_at IS NULL", DateTime.UtcNow, uid);
        }

        // After a start: chats that didn't come back (SkreetOs was killed before it saved them) closed when they were last used.
        public void CloseChatsExcept(IEnumerable<string> open)
        {
            if (!SyncReady) return;
            var keep = open.ToHashSet();
            Db.InTransaction(() =>
            {
                foreach (var uid in Db.Query("SELECT uid FROM chats WHERE closed_at IS NULL").Select(r => (string)r["uid"]).Where(u => !keep.Contains(u)))
                    Db.Exec("UPDATE chats SET closed_at=active_at WHERE uid=?", uid);
                return 0;
            });
        }

        // Every chat used since then, the last used first.
        internal List<ChatToCopy> ChatsToCopy(DateTime since) => Db.Query("SELECT uid, provider, session_id, active_at, sent_load, sent_next, sent_at FROM chats WHERE active_at >= ? AND uid IS NOT NULL ORDER BY active_at DESC", since)
            .Select(r => new ChatToCopy((string)r["uid"], (string)r["provider"], r["session_id"] as string, Util.Date((string)r["active_at"]) ?? default, r["sent_load"] as string, r["sent_next"] as long? ?? 0, Util.Date(r["sent_at"] as string))).ToList();

        // Where a chat's own history is.
        internal (string Provider, string SessionId, DateTime Active)? SessionOf(string uid) => Db.Query("SELECT provider, session_id, active_at FROM chats WHERE uid=?", uid)
            .Select(r => ((string, string, DateTime)?)((string)r["provider"], r["session_id"] as string, Utc(r["active_at"]))).FirstOrDefault();

        // all: when it was read, if the hub now has everything of it. Null while more is to come. Only while the person's yes stands: an answer
        // that comes in after they turned it off mustn't bring the marks back.
        internal void SentText(string uid, string load, long next, DateTime? all) =>
            Db.Exec("UPDATE chats SET sent_load=?, sent_next=?, sent_at=? WHERE uid=? AND EXISTS (SELECT 1 FROM sync_binding WHERE chat_text='yes')", load, next, all, uid);

        // The chat a CLI session belongs to, or null: reopening it from history continues the same chat.
        public string ChatUidFor(string provider, string sessionId) =>
            !SyncReady || string.IsNullOrEmpty(sessionId) ? null
                : Db.Scalar("SELECT uid FROM chats WHERE provider=? AND session_id=? ORDER BY active_at DESC, id DESC LIMIT 1", provider, sessionId) as string;

        // The id of a saved pane's chat. Panes saved by a build without chat ids are found by their session, else get a new one.
        public static string ChatUidOf(PaneState p)
        {
            if (IsUid(p.ChatId)) return p.ChatId;
            string found = null;
            Try(s => found = s.ChatUidFor(p.Tool, p.SessionId));
            return found ?? NewUid();
        }
    }
}
