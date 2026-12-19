using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // The orchestrator chat and NEEDS-YOU items (Orchestrator.cs; migration 4 in Store.cs).
    // The chat keeps its newest 1000 messages; resolved NEEDS-YOU items go after the prune window (30 days).
    public sealed partial class SkreetStore
    {
        const int KeepMessages = 1000;

        // Times are kept to the millisecond, so what is returned matches what is read back later.
        static DateTime NowMs()
        {
            var t = DateTime.UtcNow;
            return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        }

        // ---------------- orchestrator chat ----------------
        public OrchestratorMessage AddOrchestratorMessage(string role, string text)
        {
            role ??= "orchestrator";
            text ??= "";
            var at = NowMs();
            var id = Db.Insert("INSERT INTO orchestrator_messages(role, text, at) VALUES(?,?,?)", role, text, at);
            return new OrchestratorMessage(id, role, text, at);
        }

        // The newest messages, oldest first.
        public List<OrchestratorMessage> OrchestratorMessages(int limit = 200) =>
            Db.Query("SELECT * FROM (SELECT * FROM orchestrator_messages ORDER BY id DESC LIMIT ?) ORDER BY id", Math.Max(0, limit))
              .Select(r => new OrchestratorMessage((long)r["id"], (string)r["role"], (string)r["text"], Utc(r["at"]))).ToList();

        public void ClearOrchestrator() => Db.Exec("DELETE FROM orchestrator_messages");

        // ---------------- NEEDS-YOU ----------------
        // Raises an item; an identical open item (same task, same text) is returned instead of a second copy.
        public NeedsYouItem AddNeedsYou(long? taskId, string taskKey, string agent, string reason, string text)
        {
            text = Util.OneLine(text ?? "", 1000);
            taskKey = string.IsNullOrWhiteSpace(taskKey) ? null : taskKey.Trim();
            agent = string.IsNullOrWhiteSpace(agent) ? "orchestrator" : Util.OneLine(agent, 80);
            reason = string.IsNullOrWhiteSpace(reason) ? "decision" : Util.OneLine(reason, 40).ToLowerInvariant();
            return Db.InTransaction(() =>
            {
                var same = LoadNeeds("resolved IS NULL AND task_id IS ? AND task_key IS ? AND text = ? ORDER BY id LIMIT 1", taskId, taskKey, text);
                if (same.Count > 0) return same[0];
                var created = NowMs();
                var id = Db.Insert("INSERT INTO needs_you(task_id, task_key, agent, reason, text, created) VALUES(?,?,?,?,?,?)",
                                   taskId, taskKey, agent, reason, text, created);
                return new NeedsYouItem(id, taskId, taskKey, agent, reason, text, created, null);
            });
        }

        public List<NeedsYouItem> OpenNeedsYou() => LoadNeeds("resolved IS NULL ORDER BY id");

        // True when an open item was resolved.
        public bool ResolveNeedsYou(long id) =>
            Db.Exec("UPDATE needs_you SET resolved=? WHERE id=? AND resolved IS NULL", NowMs(), id) > 0;

        // Resolves every open item about one task (it was closed, or you dealt with it); returns how many.
        public int ResolveNeedsYouForTask(long taskId) =>
            Db.Exec("UPDATE needs_you SET resolved=? WHERE task_id=? AND resolved IS NULL", NowMs(), taskId);

        // A task's id from its key ("SKR-012"), or null when there is no such task.
        public long? TaskIdForKey(string key) =>
            string.IsNullOrWhiteSpace(key) ? null : Db.Scalar("SELECT id FROM tasks WHERE key=? COLLATE NOCASE", key.Trim()) as long?;

        // where: fixed SQL from this file only; values go in args.
        List<NeedsYouItem> LoadNeeds(string where, params object[] args) =>
            Db.Query("SELECT * FROM needs_you WHERE " + where, args)
              .Select(r => new NeedsYouItem((long)r["id"], r["task_id"] as long?, r["task_key"] as string, r["agent"] as string,
                                            r["reason"] as string, (string)r["text"], Utc(r["created"]), UtcOrNull(r["resolved"]))).ToList();

        void PruneAttention(string cutoff)
        {
            Db.Exec("DELETE FROM needs_you WHERE resolved IS NOT NULL AND resolved < ?", cutoff);
            Db.Exec("DELETE FROM orchestrator_messages WHERE id <= (SELECT id FROM orchestrator_messages ORDER BY id DESC LIMIT 1 OFFSET ?)", KeepMessages);
        }
    }
}
