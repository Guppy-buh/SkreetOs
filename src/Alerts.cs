using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SkreetOs
{
    public enum TurnState { Unknown, Working, Finished, Waiting }

    // Reads the end of a session log to tell whether the agent finished its turn,
    // is still working, or stopped mid-turn waiting on a tool (often a permission prompt).
    public static class TurnProbe
    {
        public static TurnState Read(SessionInfo s)
        {
            try
            {
                if (s.Source == "opencode") return TurnState.Unknown;   // a database, not a log with lines
                if (string.IsNullOrEmpty(s.FilePath) || !File.Exists(s.FilePath)) return TurnState.Unknown;
                var lines = TailLines(s.FilePath, 256 * 1024);
                HashSet<string> answered = null;   // tool results at the end of a Claude log, waiting to be matched to their call
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(lines[i]); } catch { continue; }
                    using (doc)
                    {
                        var r = doc.RootElement;
                        if (r.ValueKind != JsonValueKind.Object) continue;
                        if (s.Source != "codex" && answered == null && ToolResultIds(r) is HashSet<string> ids)
                        {
                            answered = ids;   // look at the call these answer before deciding
                            continue;
                        }
                        var st = s.Source == "codex" ? Codex(r) : Claude(r);
                        if (st == TurnState.Unknown) continue;
                        if (answered != null)
                            // A subagent ends by handing its report back (SubagentHandback): the result of that call
                            // is its last line and no end_turn follows. Any other tool result: the model answers next.
                            return HandsBack(r, answered) ? TurnState.Finished : TurnState.Working;
                        return st;
                    }
                }
                if (answered != null) return TurnState.Working;
            }
            catch { }
            return TurnState.Unknown;
        }

        static TurnState Claude(JsonElement r)
        {
            var type = Util.Str(r, "type");
            if (type == "user") return TurnState.Working; // a prompt or tool result: the model answers next
            if (type != "assistant" || !r.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object) return TurnState.Unknown;
            var stop = Util.Str(m, "stop_reason");
            if (stop == "tool_use") return TurnState.Waiting;
            if (stop == "end_turn" || stop == "stop_sequence" || stop == "max_tokens" || stop == "refusal") return TurnState.Finished;
            return TurnState.Working; // streaming chunk without a stop reason yet
        }

        // The tool_use ids a Claude "user" line answers, when it's made only of tool results; else null.
        static HashSet<string> ToolResultIds(JsonElement r)
        {
            if (Util.Str(r, "type") != "user" || !r.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object ||
                !m.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.Array || c.GetArrayLength() == 0) return null;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in c.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object || Util.Str(part, "type") != "tool_result") return null;
                if (Util.Str(part, "tool_use_id") is string id) ids.Add(id);
            }
            return ids;
        }

        // True when this assistant line called SubagentHandback and that call is among the answered ones.
        static bool HandsBack(JsonElement r, HashSet<string> answered)
        {
            if (!r.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object ||
                !m.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.Array) return false;
            foreach (var part in c.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && Util.Str(part, "type") == "tool_use" &&
                    Util.Str(part, "name") == "SubagentHandback" && Util.Str(part, "id") is string id && answered.Contains(id))
                    return true;
            return false;
        }

        static TurnState Codex(JsonElement r)
        {
            if (Util.Str(r, "type") != "event_msg" || !r.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return TurnState.Unknown;
            var t = Util.Str(p, "type") ?? "";
            if (t == "task_complete" || t == "turn_aborted") return TurnState.Finished;
            if (t.EndsWith("approval_request")) return TurnState.Waiting;
            if (t == "task_started" || t == "user_message") return TurnState.Working;
            return TurnState.Unknown;
        }

        static List<string> TailLines(string path, int bytes)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, fs.Length - bytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[fs.Length - start];
            int read = 0;
            while (read < buf.Length) { var n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
            var lines = Encoding.UTF8.GetString(buf, 0, read).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("{")).ToList();
            if (start > 0 && lines.Count > 0) lines.RemoveAt(0); // first line may be cut off
            return lines;
        }
    }

    // Watches every scanned session between refreshes and reports what happened:
    // new chats, chats that finished, chats stuck waiting, finished subagents.
    // It also gives each Claude Code and Codex session a status tone (SessionInfo.Tone):
    //   Working  - its log changed recently and the turn hasn't been seen to end
    //   (never NeedsYou: a chat quiet on a tool call for 45s may be a permission prompt or a long command, so it stays
    //    Working; only a pane's live permission request reads as Needs you)
    //   Review   - a chat SkreetOs saw finish while running, that you haven't opened since (AppConfig.Viewed)
    //   Stale    - otherwise, when its last update is more than 10 minutes old
    //   Idle     - otherwise (finished and seen, or quiet and recent)
    // Chats that finished before SkreetOs started are history, so they never count as ready for review.
    public class SessionWatcher
    {
        public record Event(string Kind, SessionInfo Session, string Text);

        class W
        {
            public DateTime Updated; public int Messages; public DateTime ChangedAt;
            public bool Working; public bool WaitAlerted;
            public DateTime? WorkingSince;   // when the current run of writes began
            public bool Waiting;             // stopped on a tool call long enough to need you
            public DateTime? FinishedAt;     // when the last turn was seen to end (null = not seen this run)
        }

        readonly Dictionary<string, W> seen = new Dictionary<string, W>();
        bool primed;
        const int FinishQuietSeconds = 6;    // log confirms the turn ended and nothing was written for this long
        const int WaitQuietSeconds = 45;     // stopped on a tool call this long: probably a permission prompt
        const int GiveUpMinutes = 20;
        const int StaleMinutes = 10;         // a reading older than this isn't trusted (unless it's ready for review)
        const int ReviewHours = 2;           // a finished chat elsewhere stops counting as "ready for review" after this
                                             // (you may have read it in its own terminal, which SkreetOs can't see)

        // viewed: AppConfig.Viewed ("source|id" -> the session's Updated ticks when you last opened it).
        public List<Event> Update(IEnumerable<SessionInfo> sessions, ISet<string> ownedByPanes, IReadOnlyDictionary<string, long> viewed = null)
        {
            var events = new List<Event>();
            var now = DateTime.UtcNow;
            var list = sessions as IList<SessionInfo> ?? sessions.ToList();
            foreach (var s in list)
            {
                if (s.Source != "claude" && s.Source != "codex") continue;
                var key = s.Source + "|" + (s.FilePath ?? s.Id);
                bool mine = s.Id != null && ownedByPanes.Contains(s.Id); // panes report their own chats
                if (!seen.TryGetValue(key, out var w))
                {
                    // Before the first scan finishes everything is history; after that a new file is a new session.
                    seen[key] = w = new W { Updated = s.Updated, Messages = s.Messages, ChangedAt = now, Working = primed, WorkingSince = primed ? now : null };
                    if (primed && !mine && s.Kind == "chat")
                        events.Add(new Event("started", s, "New chat started: " + Util.OneLine(s.Title, 90)));
                    continue;
                }
                if (s.Updated != w.Updated || s.Messages != w.Messages)
                {
                    if (!w.Working) w.WorkingSince = now;
                    w.Updated = s.Updated; w.Messages = s.Messages; w.ChangedAt = now; w.Working = true; w.WaitAlerted = false;
                    w.Waiting = false; w.FinishedAt = null;
                    continue;
                }
                if (!w.Working) continue;
                var quiet = (now - w.ChangedAt).TotalSeconds;
                if (quiet < FinishQuietSeconds) continue;

                var state = TurnProbe.Read(s);
                if (state == TurnState.Finished || (state == TurnState.Unknown && quiet >= 90))
                {
                    // A pane's own chat: the pane tracks whether you've read the reply, so the watcher doesn't mark it
                    // ready for review (otherwise closing the pane would leave a chat you've read showing as unread).
                    w.Working = false; w.Waiting = false; w.FinishedAt = mine ? null : now;
                    if (mine) continue;
                    events.Add(s.Kind == "subagent"
                        ? new Event("subagent", s, $"Subagent{(string.IsNullOrEmpty(s.AgentType) ? "" : " " + s.AgentType)} finished: {Util.OneLine(s.Title, 80)}")
                        : new Event("finished", s, $"Finished: {Util.OneLine(s.Title, 80)} · {s.Messages} messages"));
                }
                else if (state == TurnState.Waiting && quiet >= WaitQuietSeconds && !w.WaitAlerted)
                {
                    w.WaitAlerted = true; w.Waiting = true;
                    if (!mine && s.Kind == "chat")
                        events.Add(new Event("waiting", s, $"Waiting on a tool for {quiet:0}s, it may need your permission: {Util.OneLine(s.Title, 70)}"));
                }
                else if (quiet >= GiveUpMinutes * 60) { w.Working = false; w.Waiting = false; }
            }
            primed = true;

            // Tones, from what the loop above now knows (no extra file reads).
            foreach (var s in list)
            {
                if ((s.Source != "claude" && s.Source != "codex") || !seen.TryGetValue(s.Source + "|" + (s.FilePath ?? s.Id), out var w))
                {
                    s.Tone = null; s.ToneSinceUtc = null;
                    continue;
                }
                var updatedUtc = s.Updated.ToUniversalTime();
                bool seenSince = viewed != null && s.Id != null && viewed.TryGetValue(s.ViewKey, out var ticks) && ticks >= s.Updated.Ticks;
                // A chat elsewhere that's quiet on a tool call may be a permission prompt or just a long command:
                // SkreetOs can't tell, so it stays Working (Needs you is only for a permission question it can see).
                if (w.Working) { s.Tone = AgentTone.Working; s.ToneSinceUtc = w.WorkingSince ?? w.ChangedAt; }
                else if (w.FinishedAt != null && s.Kind == "chat" && !seenSince && (now - w.FinishedAt.Value).TotalHours < ReviewHours)
                { s.Tone = AgentTone.Review; s.ToneSinceUtc = w.FinishedAt; }
                else if ((now - updatedUtc).TotalMinutes > StaleMinutes) { s.Tone = AgentTone.Stale; s.ToneSinceUtc = updatedUtc; }
                else { s.Tone = AgentTone.Idle; s.ToneSinceUtc = w.FinishedAt ?? updatedUtc; }
            }
            return events;
        }
    }
}
