using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // A task's earlier chats, for the phone (SKR-5003): each chat an agent had on it, and what the orchestrator said about it.
    // Served by RemoteServer.cs (GET /api/tasks/<id>/chats and /transcript), drawn by src\Web\app.js. Read-only: nothing here
    // continues a chat. No WPF, so the Linux app has it too.
    public static class TaskChats
    {
        public const string Orchestrator = "orchestrator";   // the id of the orchestrator's part in a task's list
        public const int MaxMessages = 200, MaxPreview = 140;
        const string AgentPrefix = "agent-";                 // an agent of the task from before chats had ids: "agent-<its row>"

        // What the phone may ask for: never a path or a CLI's session id, only an id from the task's own list.
        public static bool IsId(string id) => id == Orchestrator || SkreetStore.IsUid(id) || AgentRow(id) != null;

        internal static long? AgentRow(string id) =>
            id != null && id.StartsWith(AgentPrefix, StringComparison.Ordinal) && id.Length <= AgentPrefix.Length + 18 &&
            id.Skip(AgentPrefix.Length).All(char.IsAsciiDigit) && long.TryParse(id.AsSpan(AgentPrefix.Length), out var n) && n > 0 ? n : null;

        internal static string AgentId(long row) => AgentPrefix + row;

        // Whether a message names the task: "SKR-012", in any case, and not as part of "SKR-0123" or "XSKR-012".
        public static bool Names(string text, string key) =>
            !string.IsNullOrEmpty(text) && !string.IsNullOrWhiteSpace(key) &&
            Regex.IsMatch(text, @"(?<![A-Za-z0-9])" + Regex.Escape(key.Trim()) + @"(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // The orchestrator's messages about a task, oldest first: each that names it, and after a message of yours that does, the answers
        // to it up to your next message.
        public static List<RemoteMessage> About(string key, IEnumerable<RemoteMessage> messages)
        {
            var found = new List<RemoteMessage>();
            bool answering = false;
            foreach (var m in messages ?? Enumerable.Empty<RemoteMessage>())
            {
                bool names = Names(m.Text, key);
                if (m.Role == "user") answering = names;
                if (names || answering) found.Add(m);
            }
            return found;
        }

        // The orchestrator's line in a task's list, or null when it never talked about the task.
        public static RemotePastChat OrchestratorLine(string key, IReadOnlyList<RemoteMessage> about)
        {
            if (about == null || about.Count == 0) return null;
            var last = about.LastOrDefault(m => Names(m.Text, key)) ?? about[^1];
            return new RemotePastChat(Orchestrator, "orchestrator", "Orchestrator", null, Preview(last.Text),
                                      about[0].AtUtc ?? default, about[^1].AtUtc ?? default, null, about.Count);
        }

        // A chat's line: its name, else its model, else its CLI's; its first message as the preview.
        internal static RemotePastChat Line(PastChat c, string agentId)
        {
            var tool = Providers.Get(c.Provider)?.Name ?? c.Provider;
            var name = !string.IsNullOrWhiteSpace(c.Name) ? c.Name : !string.IsNullOrWhiteSpace(c.Model) ? c.Model : Providers.Get(c.Provider)?.Speaker ?? tool;
            return new RemotePastChat(c.Id, "agent", name, tool, Preview(c.Title), c.StartedUtc, c.ActiveUtc, agentId);
        }

        public static string Preview(string text) => string.IsNullOrWhiteSpace(text) ? null : Util.OneLine(text, MaxPreview);

        // As an open agent's messages go to the phone (linux/app/WebHost.cs): a tool call is its name and input, never what it returned.
        public static RemoteMessage Message(ChatMessage m) => new(
            m.IsUser ? "user" : "agent", m.IsUser ? m.PcName == null ? null : "You, from " + m.PcName : string.IsNullOrEmpty(m.Model) ? m.Speaker : m.Model,
            Util.Clip(m.Text, RemoteServer.MaxText),
            m.Tools.Select(t => Util.OneLine(t.Name + (string.IsNullOrEmpty(t.Input) ? "" : ": " + t.Input), 300)).ToList(), m.WrittenUtc?.ToUniversalTime());

        // The newest MaxMessages, saying how many earlier ones were left out.
        public static RemoteTranscript Transcript(RemotePastChat chat, IReadOnlyList<RemoteMessage> all, string problem = null)
        {
            all ??= Array.Empty<RemoteMessage>();
            int earlier = Math.Max(0, all.Count - MaxMessages);
            return new RemoteTranscript(chat, earlier, all.Skip(earlier).ToList(), problem);
        }
    }

    // One chat of a task as the database knows it. Id: the chat's uid, or TaskChats.AgentId of an agent row without one.
    internal sealed record PastChat(string Id, string Provider, string SessionId, string Name, string Model, string Title,
                                    DateTime StartedUtc, DateTime ActiveUtc, long? AgentRow);

    public sealed partial class SkreetStore
    {
        // A task's chats, the last used first: those in chats (Store.Chats.cs), and agents of it whose session was never saved as a chat
        // (from before chats were kept). An agent that never got a session had no conversation, so it isn't listed.
        internal List<PastChat> ChatsOfTask(long taskId)
        {
            var list = SyncReady
                ? Db.Query("SELECT c.uid, c.provider, c.session_id, c.name, c.model, c.title, c.created_at, c.active_at, " +
                           "(SELECT a.id FROM agents a WHERE a.chat_uid = c.uid ORDER BY a.id DESC LIMIT 1) AS agent FROM chats c WHERE c.task_id = ?", taskId)
                    .Select(r => new PastChat((string)r["uid"], (string)r["provider"], r["session_id"] as string, r["name"] as string, r["model"] as string,
                                              r["title"] as string, Utc(r["created_at"]), Utc(r["active_at"]), r["agent"] as long?)).ToList()
                : new List<PastChat>();
            var known = list.Where(c => c.SessionId != null).Select(c => (c.Provider, c.SessionId)).ToHashSet();
            var chats = list.Select(c => c.Id).ToHashSet();
            foreach (var r in Db.Query("SELECT * FROM agents WHERE task_id = ? AND provider_session_id IS NOT NULL ORDER BY id", taskId))
            {
                var (provider, session) = ((string)r["provider"], (string)r["provider_session_id"]);
                if (known.Contains((provider, session)) || (SyncReady && r["chat_uid"] is string uid && chats.Contains(uid))) continue;
                known.Add((provider, session));
                list.Add(new PastChat(TaskChats.AgentId((long)r["id"]), provider, session, null, r["model"] as string, r["title"] as string,
                                      Utc(r["created_at"]), Utc(r["updated_at"]), (long)r["id"]));
            }
            return list.OrderByDescending(c => c.ActiveUtc).ThenByDescending(c => c.StartedUtc).ToList();
        }
    }
}
