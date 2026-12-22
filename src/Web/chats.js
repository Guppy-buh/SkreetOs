'use strict';
// A task's earlier chats (SKR-5003), without the page around it (app.js draws them; tests/web/chats.test.mjs runs this in Node).
// A task of this computer: GET /api/tasks/<id>/chats sends its list, newest first (src/TaskChats.cs):
//   [{ id, kind: 'agent' | 'orchestrator', name, tool, preview, startedUtc, activeUtc, agentId, count }]
// and GET /api/tasks/<id>/transcript?chat=<id> one of them: { chat, earlier, messages, problem }.
// A task of another computer (a hub's copy): its chats are in the live state (otherChats, by taskUid), and what that computer's
// orchestrator said about it is GET /api/v2/tasks/<uid>/orchestrator, a list of messages.

const previewLength = 140;
const oneLine = (text, n = previewLength) => {
  const t = String(text || '').replace(/\s+/g, ' ').trim();
  return t.length > n ? t.slice(0, n - 1).trimEnd() + '…' : t;
};
const newest = (a, b) => (Date.parse(b.activeUtc) || 0) - (Date.parse(a.activeUtc) || 0);

// The task's key in a message, as TaskChats.Names finds it: "SKR-012" in any case, not inside "SKR-0123".
function names(text, key) {
  if (!text || !key) return false;
  const k = key.trim().replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  return new RegExp('(?<![A-Za-z0-9])' + k + '(?![0-9])', 'i').test(text);
}

// The orchestrator's line for a task of another computer, from what it said about it; null when it said nothing.
function orchestratorLine(key, said) {
  if (!Array.isArray(said) || !said.length) return null;
  const last = [...said].reverse().find(m => names(m.text, key)) || said[said.length - 1];
  return { id: 'orchestrator', kind: 'orchestrator', name: 'Orchestrator', tool: null, preview: oneLine(last.text) || null,
    startedUtc: said[0].atUtc, activeUtc: said[said.length - 1].atUtc, agentId: null, count: said.length };
}

// What the task page lists, newest first, each with where a tap goes. own: this computer's list from the server, or null.
// task: { id } here, or { uid, key } of another computer, with chats = state.otherChats and said = its orchestrator's messages.
function pastLines(task, own, chats, said) {
  if (task.uid) {
    const theirs = (chats || []).filter(c => c.taskUid === task.uid).map(c => ({
      id: c.uid, kind: 'agent', name: c.name, tool: c.tool, preview: oneLine(c.title) || null, startedUtc: null, activeUtc: c.lastActiveUtc,
      open: !!c.tone, href: '#pchat/' + c.uid
    }));
    const o = orchestratorLine(task.key, said);
    if (o) theirs.push({ ...o, href: `#past/${task.uid}/orchestrator` });
    return theirs.sort(newest);
  }
  return (own || []).map(c => ({ ...c, open: !!c.agentId, href: `#past/${task.id}/${encodeURIComponent(c.id)}` })).sort(newest);
}

// "12 messages" · "1 message"; nothing when it isn't known.
const countText = n => n == null ? '' : n === 1 ? '1 message' : n + ' messages';
// A transcript cut short: how many earlier ones aren't shown.
const earlierText = n => !n ? '' : n === 1 ? 'One earlier message isn’t shown.' : `${n} earlier messages aren’t shown.`;
