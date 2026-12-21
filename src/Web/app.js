'use strict';
// The phone web app. One page: the address after # picks the view, /api/events keeps `state` current, and the view is
// drawn again when a part it shows changes. Text from SkreetOs only ever enters the page as text, never as HTML.

const $ = id => document.getElementById(id);
const main = $('main'), composer = $('composer'), box = $('text');
const state = { tasks: [], agents: [], needs: [], approvals: [], orchestrator: { messages: [] }, options: { folders: [], providers: [] } };
const columns = { Backlog: 'Backlog', InProgress: 'In progress', Qa: 'QA', Resolved: 'Resolved', Cancelled: 'Cancelled' };
const attached = {};          // files added to the unsent message per view (`new` for a new agent), uploading or uploaded
const drafts = {};            // unsent text per view, so a live update or a tab switch never loses it
let paired = null, loaded = false, filter = 'Open', view = { parts: [] };
let chat = null, detail = null;   // the open agent's messages, the open task's prompt
let changes = null, diff = null;  // a task's changed files, one file's diff

// ---------------- small helpers ----------------
// h('a.card', { href }, child, …): builds an element. Strings become text nodes.
function h(what, props, ...children) {
  const [tag, ...classes] = what.split('.');
  const e = document.createElement(tag);
  if (classes.length) e.className = classes.join(' ');
  for (const [k, v] of Object.entries(props || {})) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (k in e) e[k] = v;
    else e.setAttribute(k, v);
  }
  e.append(...children.flat().filter(c => c != null && c !== false && c !== ''));
  return e;
}

let toastTimer;
function toast(text, failed) {
  const t = $('toast');
  t.textContent = text;
  t.className = 'show' + (failed ? ' failed' : '');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => t.className = '', failed ? 6000 : 2500);
}

async function api(path, body) {
  const stop = new AbortController(), timer = setTimeout(() => stop.abort(), 60000);   // a dead connection would keep its button disabled for good
  let r, data;
  try {
    r = await fetch('/api/' + path, { signal: stop.signal, ...body && { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } });
    data = await r.json().catch(e => { if (stop.signal.aborted) throw e; return {}; });
  } catch {
    throw new Error(body ? "Couldn't reach SkreetOs, so this may not have gone through. Check before trying again." : "Couldn't reach SkreetOs.");
  } finally { clearTimeout(timer); }
  if (r.status === 401) signedOut();
  if (!r.ok) throw Object.assign(new Error(data.error || 'SkreetOs answered with an error (' + r.status + ').'), { secret: data.secret });
  return data;
}

// Runs a change with its button disabled, and says how it went. The answer when it worked, else false.
async function act(button, path, body) {
  body = { ...body };   // what was checked is what Send anyway sends, even if you keep typing
  if (button) button.disabled = true;
  try {
    const r = await api(path, body).catch(async e => {
      if (!e.secret) throw e;
      return await sendAnyway(e.secret) ? api(path, { ...body, sendAnyway: true }) : null;
    });
    if (!r) return false;   // Edit: the text is still in its box
    toast(r.message || 'Done');
    return r;
  }
  catch (e) { toast(e.message, true); return false; }
  finally { if (button) button.disabled = false; }
}

// SkreetOs held a message back because it looks like it contains a key. True for Send anyway; Edit (or Esc) goes back to the text.
function sendAnyway(secret) {
  return new Promise(answer => {
    const edit = h('button.main', { type: 'button', onclick: () => ask.close() }, 'Edit');
    const ask = h('dialog', { 'aria-label': 'Send this?' },
      h('h2', null, 'Send this?'), h('p', null, secret.message), h('p.lead', null, secret.advice),
      h('div.row', null, edit, h('button', { type: 'button', onclick: () => ask.close('send') }, 'Send anyway')));
    ask.addEventListener('close', () => {
      const yes = ask.returnValue === 'send';
      ask.remove();
      if (!yes) (view.composer ? box : main.querySelector('textarea'))?.focus();
      answer(yes);
    });
    document.body.append(ask);
    ask.showModal();
    edit.focus();
  });
}

// Asks for a name and makes a new, empty project folder. Its path, or null when you cancel.
function addProject() {
  return new Promise(answer => {
    const name = h('input', { maxLength: 80, required: true, autocomplete: 'off', spellcheck: false, enterKeyHint: 'done' });
    const problem = h('p.problem', { role: 'alert' }), make = h('button.main', null, 'Create folder');
    let folder = null;
    const ask = h('dialog', { 'aria-label': 'Add project' }, h('h2', null, 'Add project'), h('p.lead', null, 'Makes a new, empty folder for it.'),
      h('form', { onsubmit: async e => {
        e.preventDefault();
        make.disabled = true; problem.textContent = '';
        try {
          const r = await api('projects', { name: name.value });
          folder = r.folder;
          toast(r.message);
          ask.close();
        } catch (x) { problem.textContent = x.message; make.disabled = false; name.focus(); }
      } }, h('label', null, 'Name', name), problem, h('div.row', null, make, button('', 'Cancel', () => ask.close()))));
    ask.addEventListener('close', () => { ask.remove(); answer(folder); });
    document.body.append(ask);
    ask.showModal();
    name.focus();
  });
}

const button = (cls, label, run) => h('button' + cls, { type: 'button', onclick: e => run(e.currentTarget) }, label);

// Buttons for risky or final steps ask for a second tap. `armed` outlives redraws, so a live update doesn't undo the first.
let armed = {};
function confirmButton(id, cls, label, again, run) {
  const on = () => armed.id === id && Date.now() < armed.until;
  return button(cls, on() ? again : label, b => {
    if (on()) { armed = {}; b.textContent = label; run(b); return; }
    armed = { id, until: Date.now() + 4000 };
    b.textContent = again;
    const where = view.key;
    setTimeout(() => { if (armed.id === id && !on() && view.key === where) { armed = {}; redraw(); } }, 4050);
  });
}

const time = at => {
  if (!at) return '';
  const d = new Date(at), today = new Date().toDateString() === d.toDateString();
  return d.toLocaleString([], today ? { hour: '2-digit', minute: '2-digit' } : { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
};
const folderName = f => (f || '').split(/[\\/]/).filter(Boolean).pop() || f;

// ---------------- markdown, as far as chats need it ----------------
function inline(text) {
  const out = [], re = /`([^`\n]+)`|\*\*([^*\n]+)\*\*|\[([^\]\n]+)\]\((https?:\/\/[^\s)]+)\)|(https?:\/\/[^\s<>")\]]+)/g;
  let at = 0, m;
  while ((m = re.exec(text))) {
    out.push(text.slice(at, m.index));
    if (m[1]) out.push(h('code', null, m[1]));
    else if (m[2]) out.push(h('strong', null, m[2]));
    else out.push(h('a', { href: m[4] || m[5], target: '_blank', rel: 'noopener noreferrer' }, m[3] || m[5]));
    at = re.lastIndex;
  }
  out.push(text.slice(at));
  return out;
}

function markdown(text) {
  const root = h('div.md'), lines = (text || '').replace(/\r/g, '').split('\n');
  let para = [], list = null;
  const flush = () => {
    if (para.length) root.append(h('p', null, para.flatMap((l, i) => i ? [h('br'), ...inline(l)] : inline(l))));
    para = []; list = null;
  };
  for (let i = 0; i < lines.length; i++) {
    const l = lines[i];
    let m;
    if ((m = l.match(/^\s*(`{3,}|~{3,})/))) {
      flush();
      const code = [];
      while (++i < lines.length && !lines[i].trim().startsWith(m[1])) code.push(lines[i]);
      root.append(h('pre', null, code.join('\n')));
    } else if (/^\s*\|.*\|\s*$/.test(l)) {   // tables keep their columns in a fixed-width font
      flush();
      const rows = [l];
      while (i + 1 < lines.length && /^\s*\|/.test(lines[i + 1])) rows.push(lines[++i]);
      root.append(h('pre', null, rows.join('\n')));
    } else if ((m = l.match(/^#{1,6}\s+(.*)/))) { flush(); root.append(h('h3', null, inline(m[1]))); }
    else if ((m = l.match(/^\s*(?:[-*+]|(\d+)[.)])\s+(.*)/))) {
      const tag = m[1] ? 'ol' : 'ul';
      if (!list || list.localName !== tag) { flush(); list = h(tag, m[1] ? { start: +m[1] } : null); root.append(list); }
      list.append(h('li', null, inline(m[2])));
    } else if (!l.trim()) { if (para.length) flush(); }
    else { if (list) flush(); para.push(l); }
  }
  flush();
  return root;
}

// ---------------- pieces ----------------
const closed = t => t.status === 'Resolved' || t.status === 'Cancelled';
const taskMeta = t => h('div.meta', null, h('span.mono', null, t.key), t.pinned && h('span', null, 'Pinned'),
  h('span' + (t.priority === 'critical' ? '.critical' : t.priority === 'high' ? '.p-high' : ''), null, t.priority),
  h('span', null, t.project), h('span.end', null, columns[t.status]));

const taskCard = t => h('a.card', { href: '#task/' + t.id }, taskMeta(t), h('h2', null, t.title),
  t.agents.slice(-2).map(a => h('p.meta', null, h('span.dot.' + (a.tone || 'Idle'), null, a.text))),
  t.schedule && h('p.meta', null, t.schedule));

function approvalCard(p) {
  const left = h('span.end.countdown');
  left.dataset.until = p.expiresUtc;
  const answer = choice => b => act(b, 'approvals/' + p.id, { choice });
  return h('div.card' + (p.risk === 'High' ? '.high' : ''), null,
    h('div.meta', null, h('span.dot.NeedsYou', null, p.agent + ' asks'), left),
    h('h2', null, inline(p.summary || p.tool)),
    p.risk !== 'Low' && h('p' + (p.risk === 'High' ? '.critical' : '.p-high'), null, (p.risk === 'High' ? 'High risk' : 'Check') + (p.riskReason ? ': ' + p.riskReason : '')),
    p.detail && h('pre.wrap', null, p.detail), p.folder && h('p.meta.mono', null, p.folder),
    h('div.row', null,
      p.risk === 'High' ? confirmButton('allow ' + p.id, '', 'Allow once', 'Tap again to allow', answer('allow')) : button('.main', 'Allow once', answer('allow')),
      button('', 'Deny', answer('deny')),
      p.canStop && button('.bad', 'Deny and stop', answer('stop'))));
}

function message(m) {
  if (m.role === 'action') return h('p.msg.action' + (m.text.startsWith('✗') ? '.failed' : ''), null, m.text);
  if (m.role === 'user') {   // attached files show as names: their folder on the PC means nothing here
    const [, text, files] = m.text.match(/^([^]*?)\n\nAttached files:\n((?:- .+(?:\n|$))+)$/) || [null, m.text, ''];
    return h('div.msg.user', null, text.split('\n').flatMap((l, i) => i ? [h('br'), l] : [l]),
      files.split('\n').filter(Boolean).map(f => h('div.sent', null, '📎 ' + folderName(f.slice(2)))));
  }
  const who = m.who || (m.role === 'watch' ? 'Watching' : 'Orchestrator');
  return h('div.msg', null, h('div.meta', null, h('span', null, who), h('span', null, time(m.atUtc))), m.text && markdown(m.text),
    m.tools?.length > 0 && h('details.tools', null, h('summary', null, m.tools.length === 1 ? m.tools[0].slice(0, 80) : m.tools.length + ' tool calls'), h('pre.wrap', null, m.tools.join('\n'))));
}

async function loadChat(a) {
  const want = chat;
  if (want.loading) return;
  want.loading = true;
  try { want.messages = await api('agents/' + a.id + '/messages'); }
  catch { want.messages ??= []; }
  want.rev = a.rev;   // tried for this version: the next change tries again
  want.loading = false;
  if (chat === want && view.name === 'agent') redraw();   // also picks up a change that came in meanwhile
}

async function loadDetail(id) {
  const want = detail = { id };
  try { want.data = await api('tasks/' + id); } catch { return; }
  if (detail === want && view.name === 'task') redraw();
}

// The list stays while you go through its files, and is read again each time it's opened.
async function loadChanges(id) {
  const want = changes = { id, data: changes?.id === id ? changes.data : null };
  try { want.data = await api(`tasks/${encodeURIComponent(id)}/changes`); } catch (e) { want.problem = e.message; }
  if (changes === want && view.name === 'changes') redraw();
}

async function loadDiff(id, file) {
  const want = diff = { id, file };
  try { want.data = await api(`tasks/${encodeURIComponent(id)}/diff?file=${encodeURIComponent(file)}`); } catch (e) { want.problem = e.message; }
  if (diff === want && view.name === 'diff') redraw();
}

const counts = c => [h('span.added', null, '+' + c.added), h('span.removed', null, '−' + c.removed)];
const changeMeta = c => h('div.meta', null, h('span.' + c.kind, null, c.kind[0].toUpperCase() + c.kind.slice(1)),
  h('span.end.mono.counts', null, c.note || counts(c)));

function changeCard(id, c) {
  const at = c.path.lastIndexOf('/') + 1;
  return h('a.card', { href: `#diff/${id}/${c.id}` }, changeMeta(c), h('h2', null, c.path.slice(at) || c.path),
    at > 0 && c.path.slice(at) && h('p.meta.mono', null, c.path.slice(0, at)), c.oldPath && h('p.meta.mono', null, 'was ' + c.oldPath));
}

// ---------------- views ----------------
// Each returns { title, tab, nodes, parts (the state that redraws it), back?, action?, composer?, attach?, follow? }.
let started = null;     // the agent just started from here: the next live update brings it
const newAgent = () => h('a.start', { href: '#new/agent' }, '+ New agent');
let triedCode = null;   // the pairing code this page has already sent by itself
const views = {
  tasks() {
    const groups = { Open: t => !closed(t), Backlog: t => t.status === 'Backlog', InProgress: t => t.status === 'InProgress', Qa: t => t.status === 'Qa', Closed: closed };
    const shown = state.tasks.filter(groups[filter]);
    return {
      title: 'Tasks', tab: 'tasks', parts: ['tasks'],
      action: { label: 'New task', run: () => location.hash = 'new' },
      nodes: [
        newAgent(),
        h('div.filters', { role: 'group', 'aria-label': 'Show' }, Object.keys(groups).map(g =>
          h('button', { type: 'button', 'aria-pressed': String(filter === g), onclick: () => { filter = g; draw(); } },
            (columns[g] || g) + ' ' + state.tasks.filter(groups[g]).length))),
        shown.map(taskCard),
        !shown.length && h('p.empty', null, !loaded ? 'Loading…' : filter === 'Open' ? 'No open tasks. Tap New task to file one.' : 'Nothing here.')
      ]
    };
  },

  task(id) {
    const t = state.tasks.find(t => String(t.id) === id);
    if (!t) return { title: 'Task', tab: 'tasks', back: 'tasks', parts: ['tasks'], nodes: [h('p.empty', null, loaded ? "That task isn't in the queue any more." : 'Loading…')] };
    if (detail?.id !== t.id) loadDetail(t.id);
    const d = detail.data, running = t.agents.some(a => a.tone === 'Working' || a.tone === 'NeedsYou');
    return {
      title: t.key, tab: 'tasks', back: 'tasks', parts: ['tasks'],
      nodes: [
        h('h2', null, t.title),
        taskMeta(t),
        d?.summary && h('p.lead', null, d.summary),
        t.agents.length > 0 && h('p.section', null, 'Agents'),
        t.agents.map(a => h(a.agentId ? 'a.card' : 'div.card', { href: a.agentId && '#agent/' + a.agentId },
          h('span.dot.' + (a.tone || 'Idle'), null, a.text), !a.agentId && h('p.meta', null, 'Not open in SkreetOs'))),
        t.branch && h('p.section', null, 'Changes'),
        t.branch && h('a.card', { href: '#changes/' + t.id }, h('h2', null, 'Review changes'), h('p.meta.mono', null, t.branch)),
        h('p.section', null, 'Move to'),
        h('div.row', null, t.moves.map(to => {
          const go = b => act(b, `tasks/${t.id}/move`, { to });
          return to === 'Cancelled' ? confirmButton('cancel ' + t.id, '.bad', 'Cancelled', 'Tap again to cancel the task', go) : button('', columns[to], go);
        })),
        !running && h('p.section', null, closed(t) ? 'Reopen it with a new agent' : 'Start an agent on its prompt'),
        !running && h('div.row', null, state.options.providers.map(p =>
          confirmButton('launch ' + t.id + p.id, '', p.name, 'Tap again to start ' + p.name, b => act(b, `tasks/${t.id}/launch`, { provider: p.id })))),
        d?.prompt && h('p.section', null, 'Prompt'), d?.prompt && h('pre.wrap', null, d.prompt),
        d?.folder && h('p.section', null, 'Folder'), d?.folder && h('p.mono.meta', null, d.folder)
      ]
    };
  },

  changes(id) {
    if (changes?.id !== id || changes.stale) loadChanges(id);
    const d = changes.data, problem = changes.problem || d?.problem;
    return {
      title: 'Changes', tab: 'tasks', back: 'task/' + id, parts: [],
      action: { label: 'Refresh', run: () => { loadChanges(id); toast('Reading the changes…'); } },
      nodes: [
        d && h('p.meta', null, h('span', null, d.files === 1 ? '1 file' : d.files + ' files'), h('span.mono.counts', null, counts(d)),
          d.branch && h('span.mono', null, d.branch + (d.baseBranch ? ' → ' + d.baseBranch : ''))),
        problem && h('p.problem', { role: 'alert' }, problem),
        d?.changes.length > 0 && h('p.section', null, 'Files'),
        d?.changes.map(c => changeCard(id, c)),
        d?.files > d?.changes.length && h('p.empty', null, `The first ${d.changes.length} files are listed. See the rest on the PC.`),
        !problem && !d?.files && h('p.empty', null, d ? 'No changes yet.' : 'Loading…')
      ]
    };
  },

  diff(arg) {
    const [id, file] = arg.split('/');
    if (diff?.id !== id || diff.file !== file) loadDiff(id, file || '');
    const d = diff.data, list = changes?.id === id && changes.data?.changes || [];
    const next = list[list.findIndex(c => c.id === file) + 1];
    return {
      title: d ? d.file.path.split('/').filter(Boolean).pop() : 'Diff', tab: 'tasks', back: 'changes/' + id, parts: [],
      action: next && next.id !== file && list.some(c => c.id === file) ? { label: 'Next file', run: () => location.hash = `diff/${id}/${next.id}` } : null,
      nodes: [
        d && changeMeta(d.file),
        d && h('p.meta.mono.path', null, d.file.path), d?.file.oldPath && h('p.meta.mono.path', null, 'was ' + d.file.oldPath),
        d?.lines.length > 0 && h('div.diff', null, d.lines.map(l => h('div.' + l.kind, null, l.text || ' '))),
        d?.more && h('p.empty', null, 'This diff is long, so only the start is shown. See the rest on the PC.'),
        d?.note && h('p.empty', null, d.note),
        diff.problem ? h('p.problem', { role: 'alert' }, diff.problem) : !d && h('p.empty', null, 'Loading…')
      ]
    };
  },

  // #new files a task and can start an agent on it; #new/agent is the same form, cut down to starting one.
  new(what) {
    const agent = what === 'agent';
    const o = state.options, d = drafts.new ||= { prompt: '', title: '', priority: '', launch: true, worktree: false, draft: draftId() };
    d.folder ||= o.folder; d.provider ||= o.provider;
    const keep = k => e => { d[k] = e.target.type === 'checkbox' ? e.target.checked : e.target.value; };
    const pick = (k, items) => h('select', { onchange: keep(k) }, items.map(([v, text]) => h('option', { value: v, selected: v === d[k] }, text)));
    const known = h('input', { value: d.folder || '', required: true, spellcheck: false, autocapitalize: 'off', placeholder: '~/projects/app', oninput: keep('folder') });
    const files = h('div.files', { role: 'group', 'aria-label': 'Attached files', hidden: true });
    known.setAttribute('list', 'folders');   // the property is read-only
    return {
      title: agent ? 'New agent' : 'New task', tab: agent ? 'agents' : 'tasks', back: agent ? 'agents' : 'tasks', parts: [],
      attach: { to: d.draft, key: 'new', box: files },
      nodes: [h('form', { onsubmit: async e => {
        e.preventDefault();
        const sent = [...attached.new || []], launch = agent || d.launch, here = view.key;
        if (sent.length && !launch) { toast('Photos go to the agent when it starts. Tick Start the agent now, or remove them.', true); return; }
        if (!filesReady(sent)) return;
        const r = await act(e.target.querySelector('button.main'), 'tasks', { ...d, launch, files: sent.map(f => f.id) });
        if (!r) return;   // everything stays to try again
        forgetFiles('new', sent);
        for (const f of [...attached.new]) removeFile('new', f);   // added while it was being sent
        delete drafts.new;
        if (view.key !== here) return;
        filter = 'Open';
        started = r.agentId;
        location.hash = r.agentId ? 'agent/' + r.agentId : agent ? 'agents' : 'tasks';
      } },
        h('label', null, agent ? 'First message' : 'What should be done?', h('textarea', { rows: agent ? 5 : 6, maxLength: 20000, required: true, value: d.prompt, oninput: keep('prompt') })),
        files,
        h('div.row', null,
          button('', 'Add photos', () => pickFiles('image/*')),
          button('', 'Add project', async () => {
            const folder = await addProject();
            if (!folder) return;
            d.folder = folder;
            if (!state.options.folders.includes(folder)) state.options.folders.push(folder);   // the next live update has it too
            if (view.name === 'new') draw();
          })),
        !agent && h('label', null, 'Title (optional)', h('input', { maxLength: 160, value: d.title, oninput: keep('title') })),
        // On Linux this page is SkreetOs's own window, so a folder it doesn't know yet can be typed in.
        o.anyFolder
          ? h('label', null, 'Project folder', known, h('datalist', { id: 'folders' }, o.folders.map(f => h('option', { value: f }))))
          : h('label', null, 'Project folder', pick('folder', o.folders.map(f => [f, folderName(f) + ' · ' + f]))),
        !agent && h('label', null, 'Priority', pick('priority', [['', 'Automatic'], ['critical', 'Critical'], ['high', 'High'], ['medium', 'Medium'], ['low', 'Low']])),
        h('label', null, 'Agent', pick('provider', o.providers.map(p => [p.id, p.name]))),
        !agent && h('label.check', null, h('input', { type: 'checkbox', checked: d.launch, onchange: keep('launch') }), 'Start the agent now'),
        h('label.check', null, h('input', { type: 'checkbox', checked: d.worktree, onchange: keep('worktree') }), 'Work in its own git worktree'),
        h('div.row', null, h('button.main', null, agent ? 'Start agent' : 'Create task')))]
    };
  },

  agents() {
    const rank = { Error: 0, NeedsYou: 1, Review: 2, Working: 3 };
    const list = [...state.agents].sort((a, b) => (rank[a.tone] ?? 4) - (rank[b.tone] ?? 4));
    return {
      title: 'Agents', tab: 'agents', parts: ['agents'],
      nodes: [newAgent(), list.map(a => h('a.card', { href: '#agent/' + a.id },
        h('div.meta', null, h('span.dot.' + a.tone, null, a.state), a.taskKey && h('span.mono', null, a.taskKey), h('span.end', null, a.tool)),
        h('h2', null, a.name), h('p', null, a.title), a.activity && h('p.meta', null, a.activity))),
        !list.length && h('p.empty', null, loaded ? 'No agents are open.' : 'Loading…')]
    };
  },

  agent(id) {
    const a = state.agents.find(a => a.id === id);
    if (!a) return { title: 'Agent', tab: 'agents', back: 'agents', parts: ['agents'], nodes: [h('p.empty', null, id === started ? 'Starting…' : loaded ? "That agent isn't open in SkreetOs any more." : 'Loading…')] };
    started = null;
    if (chat?.id !== id) chat = { id };
    if (chat.rev !== a.rev) loadChat(a);
    const working = a.tone === 'Working' || a.tone === 'NeedsYou';
    return {
      title: a.name, tab: 'agents', back: 'agents', parts: ['agents', 'approvals'], follow: true,
      composer: { hint: working ? 'Queue a message for after this turn' : 'Message ' + a.name, attach: id, send: (text, files) => act($('send'), `agents/${id}/messages`, { text, files }) },
      nodes: [
        h('div.meta', null, h('span.dot.' + a.tone, null, a.state), h('span', null, a.tool), h('span', null, folderName(a.folder)),
          a.taskId && h('a.mono', { href: '#task/' + a.taskId }, a.taskKey || 'Task')),
        chat.messages?.length === 0 && h('p.empty', null, 'A new chat. Send the first message below.'),
        chat.messages?.map(message) ?? h('p.empty', null, 'Loading…'),
        state.approvals.filter(p => p.agentId === id).map(approvalCard),
        working && h('p.meta', null, h('span', null, a.activity), a.queued > 0 && h('span', null, a.queued + ' queued')),
        working && h('div.row', null, confirmButton('stop ' + id, '.bad', 'Stop', 'Tap again to stop it', b => act(b, `agents/${id}/stop`)))
      ]
    };
  },

  needs() {
    return {
      title: 'Needs you', tab: 'needs', parts: ['needs', 'approvals', 'tasks'],
      nodes: [
        state.approvals.map(approvalCard),
        state.needs.map(x => h('div.card', null,
          h('div.meta', null, h('span.dot.NeedsYou', null, x.reason || 'decision'), x.taskKey && h('span.mono', null, x.taskKey), h('span.end', null, time(x.atUtc))),
          h('p', null, x.text),
          h('div.row', null,
            button('.main', 'Reply', () => { drafts.chat = `About ${x.taskKey || '“' + x.text.slice(0, 80) + '”'}: `; location.hash = 'chat'; }),
            state.tasks.some(t => t.id === x.taskId) && button('', 'Open ' + x.taskKey, () => location.hash = 'task/' + x.taskId),
            button('', 'Done', b => act(b, `needs/${x.id}/done`))))),
        !state.needs.length && !state.approvals.length && h('p.empty', null, loaded ? 'Nothing needs you. Permission requests and decisions show up here.' : 'Loading…')
      ]
    };
  },

  chat() {
    const o = state.orchestrator;
    return {
      title: 'Orchestrator', tab: 'chat', parts: ['orchestrator'], follow: true,
      composer: { hint: 'What do you want done?', busy: o.busy, send: text => act($('send'), 'orchestrator', { text }) },
      nodes: [
        o.messages.map(message),
        o.busy && h('p.meta', null, h('span.dot.Working', null, 'Thinking…')),
        !o.messages.length && !o.busy && h('p.empty', null, loaded ? 'Describe what you want done. It files the tasks, starts the agents and keeps track.' : 'Loading…')
      ]
    };
  },

  pair(code) {
    const installed = matchMedia('(display-mode: standalone)').matches || navigator.standalone;
    const linux = /Linux/.test(navigator.userAgent) && !/Android/.test(navigator.userAgent);
    const here = /^(127\.0\.0\.1|localhost)$/.test(location.hostname);   // the computer SkreetOs runs on
    const input = h('input', { value: code || '', autocomplete: 'off', autocapitalize: 'characters', required: true, maxLength: 12, placeholder: 'XXXX-XXXX' });
    const name = h('input', { value: /iPad/.test(navigator.userAgent) ? 'iPad' : /iPhone/.test(navigator.userAgent) ? 'iPhone' : 'Browser', maxLength: 40, required: true });
    const problem = h('p.problem', { role: 'alert' });
    let form;
    // SkreetOs on Linux opened this page itself, with the code in the address: nothing to type. Each code is tried once.
    if (here && code && code !== triedCode) { triedCode = code; setTimeout(() => form.isConnected && form.requestSubmit()); }
    return {
      title: 'Pair with SkreetOs', parts: [],
      nodes: [
        h('p.lead', null, linux && here ? 'Start SkreetOs again (bash run-linux.sh) while it runs: it opens this page with a new code filled in.'
          : 'On your PC, open SkreetOs → Settings → Connections → iPhone access and click Pair a phone. If SkreetOs runs on Linux, run: bash run-linux.sh --pair'),
        !installed && !here && h('div.card', null, h('h2', null, 'Want it on your Home Screen?'),
          h('p', null, "Add it first: tap Share, then Add to Home Screen. Open SkreetOs from there and type the code in the app. The app may not share this browser's pairing, and a code works once.")),
        form = h('form', { onsubmit: async e => {
          e.preventDefault();
          const b = e.target.querySelector('button');
          b.disabled = true; problem.textContent = '';
          try { await api('pair', { code: input.value, name: name.value }); history.replaceState(null, '', '#tasks'); start(); }
          catch (x) { problem.textContent = x.message; b.disabled = false; }
        } },
          h('label.code', null, 'Pairing code', input), h('label', null, 'Name for this device', name),
          problem, h('div.row', null, h('button.main', null, installed ? 'Pair' : 'Pair this browser')))
      ]
    };
  }
};

// ---------------- drawing ----------------
const controls = () => [...main.querySelectorAll('a, button, input, select, textarea, summary')];

function draw() {
  stale = false;
  let [name, ...rest] = location.hash.slice(1).split('/');
  if (name.startsWith('pair=')) [name, rest] = ['pair', [name.slice(5)]];
  if (!paired) { if (name !== 'pair') [name, rest] = ['pair', []]; }
  else if (name === 'pair' || !Object.hasOwn(views, name)) name = 'tasks';
  const arg = rest.join('/'), key = name + '/' + arg, same = view.key === key;
  if (!same) { detail = diff = null; if (changes) changes.stale = true; }   // read again each time they're opened
  const next = views[name](arg);
  const stick = next.follow && (!same || main.scrollHeight - main.scrollTop - main.clientHeight < 80), top = main.scrollTop;
  const open = same ? [...main.querySelectorAll('details')].map(d => d.open) : [];
  const focused = same ? controls().indexOf(document.activeElement) : -1;

  view = { ...next, name, key, draft: next.composer && (name === 'chat' ? 'chat' : key) };
  if (next.composer?.attach) view.attach = { to: next.composer.attach, key: view.draft, box: $('files') };
  main.replaceChildren(...next.nodes.flat().filter(n => n));
  if (!same || next.attach) showFiles();   // a form is drawn anew, the composer stays; before the focus is put back
  main.querySelectorAll('details').forEach((d, i) => { if (open[i]) d.open = true; });
  if (focused >= 0) controls()[focused]?.focus({ preventScroll: true });
  $('title').textContent = next.title;
  document.title = next.title + ' · SkreetOs ' + $('profile').textContent;
  $('back').hidden = !next.back;
  $('action').hidden = !next.action;
  if (next.action) $('action').textContent = next.action.label;
  $('tabs').hidden = !paired;
  for (const a of $('tabs').children) a.hash === '#' + next.tab ? a.setAttribute('aria-current', 'page') : a.removeAttribute('aria-current');

  composer.hidden = !next.composer;
  if (next.composer) {
    box.placeholder = next.composer.hint;
    box.setAttribute('aria-label', next.composer.hint);
    $('send').disabled = !!next.composer.busy;
    $('attach').hidden = !next.composer.attach;
    if (!same) { box.value = drafts[view.draft] || ''; grow(); }
  }
  const to = stick ? main.scrollHeight - main.clientHeight : same ? top : 0;
  if (Math.abs(main.scrollTop - to) > 1) main.scrollTop = to;
  if (!same && paired) main.focus({ preventScroll: true });
  tick();
}

// A live update waits while a finger is down or text is selected: replacing the page then would eat the tap or selection.
let touching = false, stale = false;
function redraw() { if (touching || !getSelection().isCollapsed) stale = true; else draw(); }
const settle = () => { if (stale) redraw(); };
addEventListener('pointerdown', () => touching = true, true);
for (const up of ['pointerup', 'pointercancel']) addEventListener(up, () => setTimeout(() => { touching = false; settle(); }, 60), true);
document.addEventListener('selectionchange', settle);

function badge() {
  const n = state.needs.length + state.approvals.length, b = $('badge');
  b.hidden = !n; b.textContent = n;
  if (navigator.setAppBadge) (n ? navigator.setAppBadge(n) : navigator.clearAppBadge()).catch(() => {});
}

// Countdowns on permission requests, once a second without redrawing.
function tick() {
  for (const e of main.querySelectorAll('.countdown')) {
    const s = Math.max(0, Math.round((new Date(e.dataset.until) - Date.now()) / 1000));
    e.textContent = Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0') + ' left';
  }
}
setInterval(tick, 1000);

// ---------------- live updates ----------------
// The server sends each part that changed, and a ping at least every 15 s. No word for 35 s means the connection is dead
// even if the phone hasn't noticed (it slept, or changed network), so it starts over.
let source, heard = 0, retry, wait = 1000;

function connect() {
  clearTimeout(retry);
  source?.close();
  heard = Date.now();
  const s = source = new EventSource('/api/events');
  const on = () => { heard = Date.now(); wait = 1000; $('offline').hidden = true; };
  s.addEventListener('ping', on);
  for (const part of Object.keys(state)) s.addEventListener(part, e => {
    on();
    state[part] = JSON.parse(e.data);
    if (part === 'needs' || part === 'approvals') badge();
    const first = part === 'options' && !loaded;   // options come last in the first batch: everything is here now
    if (first) loaded = true;
    if (first || view.parts.includes(part)) redraw();
  });
  s.onerror = () => { if (s === source) reconnect(); };
}

function reconnect() {
  source?.close();
  source = null;
  $('offline').hidden = false;
  clearTimeout(retry);
  retry = setTimeout(start, wait);
  wait = Math.min(wait * 2, 15000);
}

function signedOut() {
  if (paired === false) return;
  paired = false;
  source?.close();
  source = null;
  clearTimeout(retry);
  $('offline').hidden = true;
  draw();
}

// Personal or Work, beside the title on every page.
function showProfile(name) {
  $('profile').textContent = name || '';
  $('profile').hidden = !name;
  $('profile').classList.toggle('work', name === 'Work');
  document.title = ($('title').textContent || 'SkreetOs') + ' · SkreetOs ' + (name || '');
}

// Checks the pairing, then opens the stream. Also the way back after a lost connection.
async function start() {
  clearTimeout(retry);
  let r;
  try { r = await api('session'); } catch { reconnect(); return; }
  showProfile(r.profile);
  if (!r.paired) { signedOut(); return; }
  const was = paired;
  paired = true;
  if (!was) draw();
  connect();
}

const wake = () => { if (paired !== false && !document.hidden && Date.now() - heard > 5000) { wait = 1000; start(); } };
setInterval(() => { if (source && !document.hidden && Date.now() - heard > 35000) reconnect(); }, 5000);
document.addEventListener('visibilitychange', wake);
addEventListener('online', wake);

// ---------------- input ----------------
function grow() { box.style.height = 'auto'; box.style.height = Math.min(box.scrollHeight + 2, innerHeight * 0.34) + 'px'; }
box.addEventListener('input', () => { if (view.draft) drafts[view.draft] = box.value; grow(); });
// A keyboard's Enter sends; on a touch screen it makes a new line and the button sends.
box.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && matchMedia('(hover: hover)').matches) { e.preventDefault(); composer.requestSubmit(); } });
composer.addEventListener('submit', async e => {
  e.preventDefault();
  const text = box.value.trim(), from = view.draft, files = [...attached[from] || []];
  if (!text && !files.length || $('send').disabled || !view.composer) return;
  if (!filesReady(files)) return;
  if (!await view.composer.send(text, files.map(f => f.id))) return;   // it stays in the box to try again
  if (files.length) forgetFiles(from, files);
  if (drafts[from]?.trim() === text) delete drafts[from];
  if (view.draft === from && box.value.trim() === text) { box.value = ''; grow(); }
});

// ---------------- photos, videos and files ----------------
// Each file uploads as soon as it's picked, one at a time (uploads.js); the message then names their IDs. The same for an
// open chat and for a new agent, whose files wait under a made-up agent ID until it starts. `view.attach` says where files go.
const maxFile = 2 * 1024 ** 3, maxFiles = 20;   // as in RemoteUploads.cs
const size = n => n < 1024 ** 2 ? Math.max(1, Math.round(n / 1024)) + ' KB' : n < 1024 ** 3 ? (n / 1024 ** 2).toFixed(1) + ' MB' : (n / 1024 ** 3).toFixed(1) + ' GB';

// Unlike crypto.randomUUID, this also works without HTTPS. RemoteUploads.IsDraft knows the shape.
const draftId = () => 'new-' + [...crypto.getRandomValues(new Uint8Array(16))].map(b => b.toString(16).padStart(2, '0')).join('');

function showFiles() {
  const list = view.attach && attached[view.attach.key] || [], box = view.attach?.box || $('files');
  box.replaceChildren(...list.map(f => f.row));
  box.hidden = !list.length;
}

function showThumb(f) {
  if (f.src) URL.revokeObjectURL(f.src);
  f.src = null;
  const plain = () => f.thumb.replaceChildren('📎');
  if (!/^image\//.test(f.file.type)) { plain(); return; }
  f.src = URL.createObjectURL(f.file);
  f.thumb.replaceChildren(h('img', { alt: '', decoding: 'async', onerror: plain, src: f.src }));
}

function addFiles(files) {
  if (!view.attach) return;
  const { to: agent, key } = view.attach, list = attached[key] ||= [];
  for (const file of files) {
    if (list.length >= maxFiles) { toast(`Up to ${maxFiles} files fit in one message.`, true); break; }
    if (file.size > maxFile) { toast(file.name + ' is over 2 GB.', true); continue; }
    const f = { file, agent, state: h('span.state', null, 'Waiting'), thumb: h('span.thumb', { 'aria-hidden': 'true' }) };
    f.retry = button('.quiet', 'Retry', () => queueUpload(f));
    f.retry.hidden = true;
    f.row = h('div.file', null, f.thumb, h('span.name', null, file.name), f.state, f.retry,
      h('button.quiet', { type: 'button', 'aria-label': 'Remove ' + file.name, onclick: () => removeFile(key, f) }, '×'));
    showThumb(f);
    list.push(f);
    queueUpload(f);
  }
  showFiles();
}

const discard = f => api(`agents/${f.agent}/discard`, { file: f.id }).catch(() => {});   // otherwise the PC clears it after a day

function removeFile(key, f) {
  forgetFiles(key, [f]);
  f.removed = true;
  f.xhr?.abort();
  if (f.id) discard(f);
}

// Sent or removed: off the message.
function forgetFiles(key, files) {
  attached[key] = (attached[key] || []).filter(x => !files.includes(x));
  for (const f of files) if (f.src) { URL.revokeObjectURL(f.src); f.src = null; }
  showFiles();
}

// Whether a message with these files can go; says why not.
function filesReady(files) {
  if (files.some(f => f.failed)) { toast("A file didn't upload. Retry or remove it first.", true); return false; }
  if (files.some(f => !f.id)) { toast('Still uploading. Send it when the files are ready.'); return false; }
  return true;
}

function queueUpload(f) {
  f.failed = false;
  f.retry.hidden = true;
  f.row.classList.remove('failed');
  f.state.removeAttribute('role');
  f.state.textContent = 'Waiting';
  startUpload(f);
}

const startUpload = uploadQueue(async f => {
  if (f.removed) return;
  const show = text => f.state.textContent = text;
  try {
    if (isHeic(f.file)) {
      show('Converting…');
      f.file = await readable(f.file);
      if (f.removed) return;
      if (isHeic(f.file)) toast(f.file.name + " couldn't be turned into a JPEG here, so it goes as HEIC. The agent may not be able to open it.", true);
      else showThumb(f);
    }
    show('0%');
    f.id = await sendFile(f, `/api/agents/${encodeURIComponent(f.agent)}/files?name=${encodeURIComponent(f.file.name)}`, show);
    show(size(f.file.size));
    if (f.removed) discard(f);
  } catch (e) {
    if (e.status === 401) signedOut();
    f.failed = true;
    f.retry.hidden = false;
    f.row.classList.add('failed');
    show(e.message);
    f.state.setAttribute('role', 'alert');   // read out; the row itself shows it
    f.row.scrollIntoView({ block: 'nearest' });   // the list may be longer than its box
  }
});

// Always the same input, so what comes back is handled in one place. For pictures a phone offers its camera as well.
function pickFiles(accept) { $('pick').accept = accept; $('pick').click(); }
$('attach').onclick = () => pickFiles('');
$('pick').onchange = e => { addFiles([...e.target.files]); e.target.value = ''; };   // emptied, so the same file can be picked again
document.addEventListener('paste', e => { if (view.attach && e.clipboardData?.files.length) { e.preventDefault(); addFiles([...e.clipboardData.files]); } });

$('back').onclick = () => location.hash = view.back;
$('action').onclick = () => view.action.run();
addEventListener('hashchange', draw);

// The iPhone's keyboard covers the page instead of shrinking it: fit the app to what's left.
visualViewport?.addEventListener('resize', () => {
  const atEnd = main.scrollHeight - main.scrollTop - main.clientHeight < 80;
  document.documentElement.style.setProperty('--vh', visualViewport.height + 'px');
  document.body.classList.toggle('typing', innerHeight - visualViewport.height > 120);
  scrollTo(0, 0);
  if (view.follow && atEnd) main.scrollTop = main.scrollHeight;
});

if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(() => {});   // HTTPS (or this PC) only
start();
