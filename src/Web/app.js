'use strict';
// The phone web app. One page: the address after # picks the view, live updates (connection.js) keep `state` current, and the view
// is drawn again when a part it shows changes. A hub also sends what its PCs told it (computers, other…); what you do there goes as a command (commands.js). Text from SkreetOs only ever enters the page as text, never as HTML.

const $ = id => document.getElementById(id);
const main = $('main'), composer = $('composer'), box = $('text');
const state = { tasks: [], agents: [], needs: [], approvals: [], orchestrator: { messages: [] }, options: { folders: [], providers: [] }, update: null,
  computers: [], otherTasks: [], otherChats: [], otherNeeds: [], otherApprovals: [], commands: [] };
const columns = { Backlog: 'Backlog', InProgress: 'In progress', Qa: 'QA', Resolved: 'Resolved', Cancelled: 'Cancelled' };
const attached = {};          // files added to the unsent message per view (`new` for a new agent), uploading or uploaded
const sending = new Set();    // the views whose message is on its way: a live update draws the page again, and a second tap must not send twice
const drafts = {};            // unsent text per view, so a live update or a tab switch never loses it
let paired = null, loaded = false, filter = 'Open', view = { parts: [] };
let chat = null, detail = null;   // the open agent's messages, the open task's prompt
let copy = null, copyDetail = null, planning = null;   // the same of another computer, and its orchestrator's messages
let hub = false;                  // the page of a hub: signs in with a header
let changes = null, diff = null;  // a task's changed files, one file's diff
let file = null, place = null;    // a file of a chat, and where you were in that chat when you opened it
const tabKeys = [...$('tabs').querySelectorAll('a')];   // the sections, in order
const sections = mobileNav($('tabs'), $('fab'), $('fab-backdrop'), composer);   // a phone's way between the sections, instead of the sidebar
sideBar($('tabs'));   // a computer's: icons that slide in from the right edge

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
  e.append(...children.flat(Infinity).filter(c => c != null && c !== false && c !== ''));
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

async function api(path, body, most = 60000) {
  const token = signIn.token, stop = new AbortController(), timer = setTimeout(() => stop.abort(), most);   // a dead connection would keep its button disabled for good
  let r, data;
  try {
    r = await fetch('/api/' + path, { signal: stop.signal, headers: { ...signIn.headers(), ...body && { 'Content-Type': 'application/json' } }, ...body && { method: 'POST', body: JSON.stringify(body) } });
    data = await r.json().catch(e => { if (stop.signal.aborted) throw e; return {}; });
  } catch {
    throw Object.assign(new Error(body ? "Couldn't reach SkreetOs, so this may not have gone through. Check before trying again." : "Couldn't reach SkreetOs."), { lost: true });
  } finally { clearTimeout(timer); }
  if (r.status === 401) signedOut(token);
  if (!r.ok) throw Object.assign(new Error(data.error || 'SkreetOs answered with an error (' + r.status + ').'), { secret: data.secret, waiting: data.waiting });
  return data;
}

// A button whose change is on its way: disabled, and its spinner (button.busy in style.css) stands in for the label.
function busy(b, on) {
  if (!b) return;
  b.disabled = on;
  b.classList.toggle('busy', on);
  on ? b.setAttribute('aria-busy', 'true') : b.removeAttribute('aria-busy');
}

// Runs a change with its button busy, and says how it went. The answer when it worked, else false.
const act = (button, path, body, most) => attempt(button, { ...body }, b => api(path, b, most), r => { toast(r.message || 'Done'); return r; });

// body: what was checked is what Send anyway sends, even if you keep typing.
async function attempt(button, body, send, done) {
  busy(button, true);
  try {
    // Each is asked once: a prompt with a key in it, on a task that waits, takes both.
    const go = () => send(body).catch(async e => {
      const [say, ask] = e.waiting ? ['startWaiting', () => startAnyway(e.message)] : e.secret ? ['sendAnyway', () => sendAnyway(e.secret)] : [];
      if (!say || body[say]) throw e;
      if (!await ask()) return null;
      body = { ...body, [say]: true };
      return go();
    });
    const r = await go();
    return r ? done(r) : false;   // null: Edit, and the text is still in its box
  }
  catch (e) { toast(e.message, true); return false; }
  finally { busy(button, false); }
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

// The task still waits on others, so no agent was started. True for Start anyway.
function startAnyway(message) {
  return new Promise(answer => {
    const cancel = h('button.main', { type: 'button', onclick: () => ask.close() }, 'Cancel');
    const ask = h('dialog', { 'aria-label': 'Start anyway?' }, h('h2', null, 'Start anyway?'), h('p', null, message),
      h('div.row', null, cancel, h('button', { type: 'button', onclick: () => ask.close('start') }, 'Start anyway')));
    ask.addEventListener('close', () => { ask.remove(); answer(ask.returnValue === 'start'); });
    document.body.append(ask);
    ask.showModal();
    cancel.focus();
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
        busy(make, true); problem.textContent = '';
        try {
          const r = await api('projects', { name: name.value });
          folder = r.folder;
          toast(r.message);
          ask.close();
        } catch (x) { problem.textContent = x.message; busy(make, false); name.focus(); }
      } }, h('label', null, 'Name', name), problem, h('div.row', null, make, button('', 'Cancel', () => ask.close()))));
    ask.addEventListener('close', () => { ask.remove(); answer(folder); });
    document.body.append(ask);
    ask.showModal();
    name.focus();
  });
}

// A page or part of one that is on its way: a spinner and its words (.state.busy in style.css).
const spinner = text => h('p.state.busy', { role: 'status' }, text || 'Loading…');

const button = (cls, label, run) => h('button' + cls, { type: 'button', onclick: e => run(e.currentTarget) }, label);

// With a mouse it's a click, on a touch screen a tap: the words say which.
const pointer = () => matchMedia('(hover: hover)').matches;
const tapWord = text => pointer() ? text.replace(/\bTap\b/g, 'Click').replace(/\btap\b/g, 'click') : text;

// Buttons for risky or final steps ask for a second tap. `armed` outlives redraws, so a live update doesn't undo the first.
let armed = {};
// Armed, it's filled (button.confirm in style.css), so it can't be taken for the button it was.
function confirmButton(id, cls, label, again, run) {
  again = tapWord(again);
  const on = () => armed.id === id && Date.now() < armed.until;
  return button(cls + (on() ? '.confirm' : ''), on() ? again : label, b => {
    if (on()) { armed = {}; b.textContent = label; b.classList.remove('confirm'); run(b); return; }
    armed = { id, until: Date.now() + 4000 };
    b.textContent = again;
    b.classList.add('confirm');
    const where = view.key;
    setTimeout(() => { if (armed.id === id && !on() && view.key === where) { armed = {}; redraw(); } }, 4050);
  });
}

const time = at => {
  if (!at) return '';
  const d = new Date(at), today = new Date().toDateString() === d.toDateString();
  return d.toLocaleString([], today ? { hour: '2-digit', minute: '2-digit' } : { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
};
// How long ago, kept current by tick().
const ago = at => {
  const s = Math.max(0, (Date.now() - new Date(at)) / 1000);
  return s < 60 ? 'just now' : s < 3600 ? Math.floor(s / 60) + ' min ago' : s < 86400 ? Math.floor(s / 3600) + ' h ago' : s < 172800 ? 'yesterday' : Math.floor(s / 86400) + ' days ago';
};
const agoText = at => { const e = h('span', { title: time(at) }, ago(at)); e.dataset.ago = at; return e; };
const folderName = f => (f || '').split(/[\\/]/).filter(Boolean).pop() || f;

// ---------------- markdown, as far as chats need it ----------------
// link: for a file (files.js), its page's address, or null when it can't be shown. Without it files stay text.
function inline(text, link) {
  const out = [], re = /`([^`\n]+)`|\*\*([^*\n]+)\*\*|\[([^\]\n]+)\]\((https?:\/\/[^\s)]+)\)|(https?:\/\/[^\s<>")\]]+)|\[([^\[\]\n]+)\]\(((?:[^()\n]|\([^()\n]*\))+)\)/g;
  let at = 0, m;
  while ((m = re.exec(text))) {
    out.push(...withFiles(text.slice(at, m.index), link));
    if (m[1]) out.push(fileLink(link, fileRef(m[1]), h('code', null, m[1])) || h('code', null, m[1]));
    else if (m[2]) out.push(h('strong', null, withFiles(m[2], link)));
    else if (m[7]) {
      const a = fileLink(link, linkedFile(m[7]), m[6].replace(/`/g, ''));
      if (!a) { out.push('['); at = re.lastIndex = m.index + 1; continue; }   // no file: read on inside it, as any other text
      out.push(a);
    }
    else out.push(h('a', { href: m[4] || m[5], target: '_blank', rel: 'noopener noreferrer' }, m[3] || m[5]));
    at = re.lastIndex;
  }
  out.push(...withFiles(text.slice(at), link));
  return out;
}

function fileLink(link, f, label) {
  const href = link && f && link(f);
  return href ? h('a.file-link', { href, onclick: () => { place = { key: view.key, top: main.scrollTop }; } }, label) : null;
}

function withFiles(text, link) {
  if (!link) return [text];
  const out = [];
  let at = 0;
  for (const f of fileRefs(text)) {
    const a = fileLink(link, f, text.substr(f.at, f.length));
    if (a) { out.push(text.slice(at, f.at), a); at = f.at + f.length; }
  }
  return [...out, text.slice(at)];
}

function markdown(text, link) {
  const root = h('div.md'), lines = (text || '').replace(/\r/g, '').split('\n');
  let para = [], list = null;
  const flush = () => {
    if (para.length) root.append(h('p', null, para.flatMap((l, i) => i ? [h('br'), ...inline(l, link)] : inline(l, link))));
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
    } else if ((m = l.match(/^#{1,6}\s+(.*)/))) { flush(); root.append(h('h3', null, inline(m[1], link))); }
    else if ((m = l.match(/^\s*(?:[-*+]|(\d+)[.)])\s+(.*)/))) {
      const tag = m[1] ? 'ol' : 'ul';
      if (!list || list.localName !== tag) { flush(); list = h(tag, m[1] ? { start: +m[1] } : null); root.append(list); }
      list.append(h('li', null, inline(m[2], link)));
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

// Read-only here: which tasks one waits on is set in SkreetOs on its computer, or by the orchestrator.
const waitsLine = t => t.waits && h('p.meta' + (t.waits.attention ? '.p-high' : ''), null, t.waits.text);

const taskCard = t => h('a.card', { href: '#task/' + t.id }, taskMeta(t), h('h2', null, t.title),
  t.agents.slice(-2).map(a => h('p.meta', null, h('span.dot.' + (a.tone || 'Idle'), null, a.text))),
  waitsLine(t), t.schedule && h('p.meta', null, t.schedule));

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

function message(m, link) {
  if (m.role === 'action') return h('p.msg.action' + (m.text.startsWith('✗') ? '.failed' : ''), null, m.text);
  if (m.role === 'user') {   // attached files show as names: their folder on the PC means nothing here
    const [, text, files] = m.text.match(/^([^]*?)\n\nAttached files:\n((?:- .+(?:\n|$))+)$/) || [null, m.text, ''];
    return h('div.msg.user', null, m.who && h('div.meta', null, h('span', null, m.who), h('span', null, time(m.atUtc))), text.split('\n').flatMap((l, i) => i ? [h('br'), l] : [l]),
      files.split('\n').filter(Boolean).map(f => h('div.sent', null, '📎 ' + folderName(f.slice(2)))));
  }
  const who = m.who || (m.role === 'watch' ? 'Watching' : 'Orchestrator');
  return h('div.msg', null, h('div.meta', null, h('span', null, who), h('span', null, time(m.atUtc))), m.text && markdown(m.text, link),
    m.tools?.length > 0 && h('details.tools', null, h('summary', null, m.tools.length === 1 ? m.tools[0].slice(0, 80) : m.tools.length + ' tool calls'), h('pre.wrap', null, m.tools.join('\n'))));
}

async function loadChat(a) {
  const want = chat;
  if (want.loading) return;
  want.loading = true;
  try { want.messages = await api('agents/' + a.id + '/messages'); want.problem = null; }
  catch (e) { want.problem = e.message; }   // not an empty chat: say so, and the next change tries again
  want.rev = a.rev;   // tried for this version: the next change tries again
  want.loading = false;
  if (chat === want && view.name === 'agent') redraw();   // also picks up a change that came in meanwhile
}

async function loadDetail(id) {
  const want = detail = { id };
  try { want.data = await api('tasks/' + id); } catch (e) { want.problem = e.message; }
  if (detail === want && view.name === 'task') redraw();
}

// Its worktree folder is gone: restores it, or gives it up for the project folder. Then the page looks at the task again.
const fixWorktree = async (b, id, use) => { if (await act(b, `tasks/${id}/worktree`, { use }, 600000)) loadDetail(id); };

// A task's prompt and folder on their way, or why they couldn't be read.
const detailState = d => d?.problem ? h('p.problem', { role: 'alert' }, "Couldn't load its prompt: " + d.problem) : spinner('Loading its prompt…');

// A task here goes by its number, one of another computer by its uid.
const taskPath = id => (isUid(id) ? 'v2/tasks/' : 'tasks/') + encodeURIComponent(id);

// The list stays while you go through its files, and is read again each time it's opened.
async function loadChanges(id) {
  const want = changes = { id, data: changes?.id === id ? changes.data : null, loading: true };
  if (view.name === 'changes') busy($('action'), true);   // Refresh, until it's read
  try { want.data = await api(taskPath(id) + '/changes'); } catch (e) { want.problem = e.message; }
  want.loading = false;
  if (changes === want && view.name === 'changes') redraw();
}

async function loadDiff(id, file) {
  const want = diff = { id, file };
  try { want.data = await api(`${taskPath(id)}/diff?file=${encodeURIComponent(file)}`); } catch (e) { want.problem = e.message; }
  if (diff === want && view.name === 'diff') redraw();
}

// The version this SkreetOs runs and how its automatic updates are doing (UpdateStatus.cs). Part of the live state.
function updateCard(u) {
  return u && h('div.card', null, h('h3', null, hub ? "This hub's SkreetOs" : 'SkreetOs here'),
    h('div.usage-row', null, h('span', null, 'Version'), h('span', null, u.version)),
    h('div.usage-row', null, h('span', null, 'Last update check'), u.checkedUtc ? agoText(u.checkedUtc) : h('span', null, 'none yet')),
    h('div.usage-row', null, h('span', null, 'Updates'), h('span' + ({ Failed: '.dot.Error', Building: '.dot.Working' }[u.state] || ''), null, u.label)),
    u.detail && h('p.usage-note', null, u.detail));
}

// ---------------- a file an agent named ----------------
// The page of its chat's links: which can be shown is asked once the messages are drawn (fileBook).
function chatFiles(a) {
  const want = chat;
  want.files ||= fileBook(paths => api(`agents/${a.id}/links`, { paths }), () => chat === want && view.name === 'agent' && redraw());
  return f => want.files.has(f.path) ? fileHash(a.id, f) : null;
}

async function loadFile(arg) {
  const want = file = { arg }, f = fileAt(arg);
  try { want.data = await api(`agents/${encodeURIComponent(f.chat)}/file?path=${encodeURIComponent(f.path)}&line=${f.line}`); } catch (e) { want.problem = e.message; }
  if (file === want && view.name === 'file') redraw();
}

// ---------------- usage ----------------
// Not part of the live state (docs/SYNC.md 20): read when the tab is opened, with Refresh, and again on a redraw a minute later.
// This computer's own is GET /api/usage; a hub also has what each of its PCs last sent it, GET /api/v2/usage. usage.js puts it in words.
let usage = null;   // { own, pcs, ownProblem, pcsProblem, loading, at, stale }
const usageDue = () => !usage || usage.stale || (!usage.loading && Date.now() - usage.at > 60000);
async function loadUsage() {
  const want = usage = { own: usage?.own, pcs: usage?.pcs, loading: true };
  const [own, pcs] = await Promise.allSettled([api('usage'), hub || others().length > 0 ? api('v2/usage') : null]);
  if (own.status === 'fulfilled') want.own = own.value; else want.ownProblem = own.reason.message;
  if (pcs.status === 'fulfilled') want.pcs = pcs.value || []; else want.pcsProblem = pcs.reason.message;
  want.loading = false; want.at = Date.now();
  if (usage === want && view.name === 'usage') redraw();
}

// A meter only shows what its row says in words, so a screen reader skips it.
function meter(percent, level) {
  const fill = h('div.meter-fill' + (level ? '.' + level : ''));
  fill.style.setProperty('--value', meterValue(percent));   // the page's CSP ignores style="" in HTML
  return h('div.meter', { 'aria-hidden': 'true' }, fill);
}

// One computer's usage as cards: plan limits, tokens by tool, the last days and the models. Why there's none when there's none.
// alone: the only computer on the page, so its "nothing" is the page's empty state.
function usageCards(u, alone) {
  if (!hasUsage(u)) return h(alone ? 'p.empty' : 'p.none', null, u.available === false && u.reason || 'Nothing measured yet.');
  const bars = dayBars(u.daily), busiest = bars && bars.reduce((a, b) => b.tokens > a.tokens ? b : a), models = modelShares(u.models);
  return [
    u.updated && h('p.note', null, 'Measured ', agoText(u.updated)),
    planGroups(u.plan).map(g => h('div.card', null, h('h3', null, g.name + ' plan'), g.windows.map(w => [
      h('div.usage-row', null, h('span', null, w.name), h('span', null, percentText(w.usedPercent) + ' used')),
      w.resetsAt && h('p.usage-note', null, resetText(w.resetsAt)),
      meter(w.usedPercent, meterLevel(w.usedPercent))]))),
    tokenGroups(u.tokens).map(g => h('div.card', null, h('h3', null, g.name + ' tokens'),
      g.periods.map(p => h('div.usage-row', null, h('span', null, p.period), h('span', null, tokenText(p.tokens)))))),
    bars && h('div.card', null, h('h3', null, `Tokens a day, last ${bars.length} days`),
      h('div.usage-row', null, h('span', null, 'Today'), h('span', null, tokenText(bars[bars.length - 1].tokens))),
      h('div.usage-row', null, h('span', null, 'Busiest: ' + busiest.text), h('span', null, tokenText(busiest.tokens))),
      h('div.bars', { 'aria-hidden': 'true' }, bars.map(b => {
        const e = h('div', { title: `${b.text}: ${tokenText(b.tokens)}`, 'data-label': b.label });
        e.style.setProperty('--value', b.value);
        return e;
      }))),
    models.length > 0 && h('div.card', null, h('h3', null, 'Models, last 30 days'), models.map(m => [
      h('div.usage-row', null, h('span.mono', null, m.model), h('span', null, `${tokenText(m.tokens)} · ${m.share}%`)),
      meter(m.share)]))
  ];
}

// A PC on the hub: whether it's there. Its usage is as it last sent it, so it shows while the PC is away.
const usageHead = c => h('h2.usage-group', null, h('span.dot.' + (c.online ? 'Online' : 'Idle'), null, c.name),
  h('span.end', null, c.online ? 'Online' : c.lastSeenUtc ? ['Last seen ', agoText(c.lastSeenUtc)] : 'Not connected yet'));

// ---------------- the hub's other computers ----------------
const others = () => state.computers.filter(c => !c.here);
const computer = uid => state.computers.find(c => c.uid === uid);
const nameOf = uid => computer(uid)?.name || 'another computer';

// Online, or when it was last seen, and how old the copy is when that's something else.
function presence(c) {
  if (c.online) return h('span.end', null, c.copiedUtc ? 'Online' : 'Online · first copy on its way');
  const old = c.copiedUtc && (!c.lastSeenUtc || new Date(c.lastSeenUtc) - new Date(c.copiedUtc) > 120000);
  return h('span.end', null, c.lastSeenUtc ? ['Last seen ', agoText(c.lastSeenUtc)] : 'Not connected yet', old && [' · copy from ', agoText(c.copiedUtc)]);
}
const computerHead = c => h('h2.computer', null, h('span.dot.' + (c.online ? 'Online' : 'Idle'), null, c.name), presence(c));
// This hub's own part of a list. Only when there are others, so a page without any looks as it always did.
const ownHead = () => { const c = state.computers.find(c => c.here); return c && others().length > 0 && h('h2.computer', null, h('span.dot.Online', null, c.name), h('span.end', null, 'This hub')); };


// Which PCs may control this hub. Given and taken back only here (or in the hub's terminal), never by a PC.
const allowedPcs = () => others().filter(c => c.allowed);
const allowMeans = 'start, message and stop agents on this hub, answer their permission requests, create and change its tasks, and look at the code they changed';
function allowPc(c) {
  const no = button('', 'Cancel', () => ask.close()), hubName = computer(ownUid())?.name || 'this hub';
  const ask = h('dialog', { 'aria-label': `Let ${c.name} control this hub?` },
    h('h2', null, `Let ${c.name} control ${hubName}?`),
    h('p', null, `Anyone at that PC can then ${allowMeans}.`),
    h('p.lead', null, 'Agents it starts use the model and permission mode saved on this hub. It can’t change settings, and it can’t control your other PCs. You can take this back here at any time.'),
    h('div.row', null, button('.main', 'Allow', async b => { if (await act(b, `v2/computers/${c.uid}/allow`, { on: true })) ask.close(); }), no));
  ask.addEventListener('close', () => { ask.remove(); redraw(); });
  document.body.append(ask);
  ask.showModal();
  no.focus();
}

// The Control tab, below Usage: each paired PC with Allow… or Take back.
const controlNodes = () => [
  h('p.lead', null, `A PC you allow here can ${allowMeans}. Anyone who uses that PC can do that, so allow only PCs you trust. Every PC starts as not allowed, also after it's paired again.`),
  others().map(c => h('div.card', null,
    h('div.meta', null, h('span.dot.' + (c.online ? 'Online' : 'Idle'), null, c.online ? 'Online' : 'Offline'), h('span.end', null, c.allowed ? 'May control this hub' : 'Can only look')),
    h('h3', null, c.name),
    h('div.row', null, c.allowed ? button('.bad', 'Take back', b => act(b, `v2/computers/${c.uid}/allow`, { on: false })) : button('', 'Allow…', () => allowPc(c))))),
  allowedPcs().length > 0 && h('p.note', null, 'Taking it back works at once. What that PC asked for and hasn’t started yet is cancelled; an agent that’s already working goes on.')];

// The tab shows only when a PC is paired with this hub, as the Control section did.
const controlTab = $('tabs').querySelector('a[href="#control"]');

const usable = uid => computer(uid)?.control === 'on';
// Why it can't be used from here, or that what you do has to wait. Nothing when it's simply there.
function controlNote(uid) {
  const c = computer(uid), problem = controlProblem(c, nameOf(uid));
  return problem ? h('p.note', null, problem) : !c.online && h('p.note', null, `${c.name} is offline. What you send or change here waits on the hub until it's back.`);
}

const hubOrders = orders(api);
const written = {};   // what was sent from this page, by command id: a message that wasn't delivered can be put back. Only in memory
const hidden = new Set((() => { try { return JSON.parse(localStorage.getItem('skreetos-hidden')) || []; } catch { return []; } })());
function hide(id) {
  hidden.add(id);
  delete written[id];
  try { localStorage.setItem('skreetos-hidden', JSON.stringify([...hidden].slice(-200))); } catch {}
}

// Asks another computer for something, and says how far it got. The command when it was done or is on its way, else false.
// more: expect (the value you saw), files, draft. from: the view whose text this is.
const unsure = {};    // the same for what was sent without hearing back, by command id
const order = (button, target, command, args, more, from) => attempt(button, { target, command, args, ...more }, b => hubOrders.send(b).catch(e => {
  const had = e.id && state.commands.find(c => c.id === e.id);
  if (had) { hubOrders.seen([e.id]); return had; }   // the answers got lost, but the live updates say it's there
  if (e.id && from) unsure[e.id] = sent(from, args, more);
  throw e;
}), c => {
  toast(commandState(c, nameOf(c.owner), computer(c.owner)?.online, time(c.expiresUtc)), isBad(c));
  if (from && isTaken(c)) written[c.id] = sent(from, args, more);
  if (!isTaken(c)) {   // you just read why, and the text is still in its box; the hub has deleted its files
    if (more?.files?.length) uploadAgain(Object.values(attached).flat().filter(f => more.files.includes(f.id)));
    if (c.state !== 'Unknown') hide(c.id);
    return false;
  }
  if (!state.commands.some(x => x.id === c.id)) state.commands = [c, ...state.commands];   // until the live update has it
  return c;
});

const sent = (from, args, more) => ({ from, text: args.text ?? args.prompt, files: more?.files || [], form: from === 'new' && drafts.new ? { ...drafts.new } : null });
// A message whose answers were lost turns out to be there: it leaves its box, unless you changed it meanwhile.
// One that wasn't done stays in its box, or can be sent again from its card when the box has something else now.
function gotThrough(c) {
  const id = c.id, u = unsure[id];
  if (!u) return;
  delete unsure[id];
  written[id] = u;
  const same = (u.from === 'new' ? drafts.new?.prompt.trim() : drafts[u.from]?.trim() || '') === u.text.trim();
  if (!isTaken(c)) {
    if (u.files.length) uploadAgain((attached[u.from] || []).filter(f => u.files.includes(f.id)));
    if (same && c.state !== 'Unknown') hide(id);
    toast(commandState(c, nameOf(c.owner), computer(c.owner)?.online, time(c.expiresUtc)), true);
    return;
  }
  forgetFiles(u.from, (attached[u.from] || []).filter(f => u.files.includes(f.id)));
  if (!same) { toast('Your first message did get through. What you wrote since is still here.'); return; }
  if (u.from === 'new') {
    delete drafts.new;
    if (view.name === 'new') location.hash = 'tasks';
  } else {
    delete drafts[u.from];
    if (view.draft === u.from) { box.value = ''; grow(); }
  }
  toast('Your message did get through.');
}

// One thing that was asked for: how far it is, Cancel while it waits, and what to do when it wasn't done.
function commandCard(c) {
  const mine = written[c.id], again = isBad(c) && c.command !== 'chat.stop' && mine?.text;
  return h('div.card.command' + (isBad(c) ? '.undone' : ''), null,
    h('div.meta', null, h('span.dot.' + (isBad(c) ? 'Error' : c.state === 'Delivered' ? 'Working' : 'Idle'), null, commandNames[c.command] || 'Command'), h('span.end', null, time(c.atUtc))),
    (c.text || mine?.text) && h('p', null, (c.text || mine.text).slice(0, 200)),
    h('p.meta', null, commandState(c, nameOf(c.owner), computer(c.owner)?.online, time(c.expiresUtc))),
    (c.state === 'Waiting' || isBad(c)) && h('div.row', null,
      c.state === 'Waiting' && button('', 'Cancel', b => act(b, `v2/commands/${c.id}/cancel`, {})),
      again && button('.main', 'Edit and send again', () => {
        hide(c.id);
        if (mine.from === 'new') { const now = drafts.new;   // what you were writing meanwhile stays, and so do its files
          drafts.new = now?.prompt.trim() ? { ...now, prompt: now.prompt + '\n\n' + mine.text } : { ...newDraft(), ...mine.form, prompt: mine.text, draft: now?.draft || draftId() };
          location.hash = 'new'; return;
        }
        drafts[mine.from] = [drafts[mine.from], mine.text].filter(Boolean).join('\n\n');
        if (view.draft === mine.from) { box.value = drafts[mine.from]; grow(); box.focus(); draw(); } else location.hash = mine.from;
      }),
      isBad(c) && button('', 'Hide', () => { hide(c.id); badge(); draw(); })));
}
// What waits, is being done or wasn't done; oldest first, as it runs.
const asked = which => state.commands.filter(c => (isOpen(c) || isBad(c)) && !hidden.has(c.id) && c.owner !== ownUid() && which(c)).reverse();
const ownUid = () => state.computers.find(c => c.here)?.uid;
const undone = () => asked(isBad).length;
function askedLine(uid) {
  const open = asked(c => c.about === uid && isOpen(c)).length, bad = asked(c => c.about === uid && isBad(c)).length;
  return [open > 0 && h('p.meta', null, open === 1 ? '1 thing you asked for is on its way' : open + ' things you asked for are on their way'), bad > 0 && h('p.meta.critical', null, bad === 1 ? '1 thing you asked for wasn’t done' : bad + ' things you asked for weren’t done')];
}

// A chat that waits for review counts as read once you open it here, as it does on the computer itself.
let readNow = null;
function markRead(a) {
  const c = computer(a.owner);
  if (a.tone !== 'Review') { if (readNow === a.uid) readNow = null; return; }
  if (readNow === a.uid || document.hidden || !c?.online || c.control !== 'on') return;
  readNow = a.uid;
  hubOrders.send({ target: a.owner, command: 'chat.read', args: { chat: a.uid } }).catch(() => {});
}

function renameTask(t) {
  const title = h('input', { value: t.title, maxLength: 160, required: true, autocomplete: 'off', enterKeyHint: 'done' });
  const ask = h('dialog', { 'aria-label': 'Rename task' }, h('h2', null, 'Rename ' + t.key), h('form', { onsubmit: async e => {
    e.preventDefault();
    if (title.value.trim() === t.title || await order(e.target.querySelector('button.main'), t.owner, 'task.rename', { task: t.uid, title: title.value.trim() }, { expect: t.title })) ask.close();
  } }, h('label', null, 'Title', title), h('div.row', null, h('button.main', null, 'Rename'), button('', 'Cancel', () => ask.close()))));
  ask.addEventListener('close', () => { ask.remove(); redraw(); });
  document.body.append(ask);
  ask.showModal();
  title.focus();
}

const copiedTaskCard = t => h('a.card', { href: '#ptask/' + t.uid }, taskMeta(t), h('h2', null, t.title),
  t.agents.slice(-2).map(a => h('p.meta', null, h('span.dot.' + (a.tone || 'Idle'), null, a.text))),
  waitsLine(t), t.schedule && h('p.meta', null, t.schedule), askedLine(t.uid));

const copiedChatCard = c => h('a.card', { href: '#pchat/' + c.uid },
  h('div.meta', null, h('span.dot.' + (c.tone || 'Idle'), null, c.state), c.taskKey && h('span.mono', null, c.taskKey), h('span.end', null, c.tool)),
  h('h2', null, c.name), c.title && c.title !== c.name && h('p', null, c.title), c.activity ? h('p.meta', null, c.activity) : !c.tone && h('p.meta', null, 'Used ', agoText(c.lastActiveUtc)), askedLine(c.uid));

// Answers that are on their way or were given, by request: a live update draws its buttons again, and only the first tap counts.
const answers = {};   // true while it's being sent, then its command's id
const answered = id => answers[id] === true || state.commands.some(c => c.id === answers[id] && isTaken(c));

function copiedApproval(p) {
  const left = h('span.end.countdown'), once = b => { b.disabled = answered(p.id); return b; };
  const answer = choice => async b => {
    if (answered(p.id)) return;
    answers[p.id] = true;
    const c = await order(b, p.owner, 'approval.answer', { approval: p.id, choice });
    if (c) answers[p.id] = c.id; else delete answers[p.id];
    redraw();
  };
  left.dataset.until = p.expiresUtc;
  return h('div.card' + (p.risk === 'High' ? '.high' : ''), null,
    h('div.meta', null, h('span.dot.NeedsYou', null, p.agent + ' asks'), left),
    h('h3', null, inline(p.summary || p.tool)),
    p.risk !== 'Low' && h('p' + (p.risk === 'High' ? '.critical' : '.p-high'), null, (p.risk === 'High' ? 'High risk' : 'Check') + (p.riskReason ? ': ' + p.riskReason : '')),
    p.detail && h('pre.wrap', null, p.detail), p.folder && h('p.meta.mono', null, p.folder),
    !usable(p.owner) ? h('p.note', null, `Answer it on ${nameOf(p.owner)}. ${controlProblem(computer(p.owner), nameOf(p.owner))}`) : h('div.row', null,
      once(p.risk === 'High' ? confirmButton('allow ' + p.id, '', 'Allow once', 'Tap again to allow', answer('allow')) : button('.main', 'Allow once', answer('allow'))),
      once(button('', 'Deny', answer('deny'))),
      p.canStop && once(button('.bad', 'Deny and stop', answer('stop')))));
}

// Clear chat: forgets an orchestrator conversation for good (its computer deletes it too). Needs a second tap, like Stop.
// Nothing to clear, a turn still going, or (off) another reason it can't be done now: shown, but off.
function clearChat(id, count, busy, run, off) {
  const why = off || (busy ? 'Wait until it has answered' : !count ? 'Nothing to clear' : null);
  if (why) return h('button.bad', { type: 'button', disabled: true, title: why }, 'Clear chat');
  return confirmButton(id, '.bad', 'Clear chat', 'Tap again to clear the chat', run);
}
const clearOwn = o => clearChat('clear orchestrator', o.messages.length, o.busy, b => act(b, 'orchestrator/clear').then(r => {
  if (!r) return;
  state.orchestrator = { ...state.orchestrator, messages: [] };
  redraw();
}));
// Another computer's: it has to be connected, for clearing can't wait for later. Its chat reads again once the hub has the change.
const clearOther = c => clearChat('clear orchestrator ' + c.uid, planning.messages?.length, c.orchestratorBusy,
  b => order(b, c.uid, 'orchestrator.clear', {}), !usable(c.uid) ? controlProblem(c, c.name) : !c.online ? `${c.name} is offline` : null);

// Whose orchestrator this is, the way to the others, and Clear chat. It stays at the top while the chat scrolls: the page opens at the
// newest message, so in a long chat it would be out of sight.
function planBar(uid, clear) {
  const pick = c => {
    const b = button('', c.name, () => location.hash = c.here ? 'chat' : 'pplan/' + c.uid);
    b.setAttribute('aria-pressed', c.uid === uid);
    return b;
  };
  return h('div.plan-bar', null, others().length > 0 && h('div.filters', { role: 'group', 'aria-label': 'Orchestrators' }, state.computers.map(pick)), clear);
}

// A computer's orchestrator chat.
async function loadPlanning(c) {
  const want = planning;
  if (want.loading) return;
  want.loading = true;
  try { want.messages = await api(`v2/computers/${encodeURIComponent(c.uid)}/orchestrator`); want.problem = null; want.rev = c.orchestratorRev; }
  catch (e) {
    want.problem = e.message;
    want.failed = Date.now();
    setTimeout(() => planning === want && view.name === 'pplan' && redraw(), copyRetry);   // which asks again
  }
  want.loading = false;
  if (planning === want && view.name === 'pplan') redraw();
}

async function loadCopiedDetail(uid) {
  const want = copyDetail = { uid };
  try { want.data = await api('v2/tasks/' + encodeURIComponent(uid)); } catch (e) { want.problem = e.message; }
  if (copyDetail === want && view.name === 'ptask') redraw();
}

// Whether the messages on the page aren't the ones the hub has. After a failure only once in a while: every redraw asks.
const copyRetry = 5000;
const copyDue = c => copy.rev !== c.rev && !(Date.now() - copy.failed < copyRetry);

// The newest messages again; earlier ones that were opened stay when they're of the same numbering and nothing is missing in between.
async function loadCopy(c) {
  const want = copy;
  if (want.loading) return;
  want.loading = true;
  try {
    const r = await api(`v2/chats/${encodeURIComponent(c.uid)}/messages`), had = want.messages || [], load = (c.rev || '').split('.')[0];
    const before = want.load === load && r.first <= want.first + had.length ? had.slice(0, Math.max(0, r.first - want.first)) : [];
    if (!before.length) Object.assign(want, { first: r.first, earlier: r.earlier });
    Object.assign(want, { load, messages: [...before, ...r.messages], problem: null });
    want.rev = c.rev;
  } catch (e) {
    want.problem = e.message;
    want.failed = Date.now();
    setTimeout(() => copy === want && view.name === 'pchat' && redraw(), copyRetry);   // which asks again
  }
  want.loading = false;
  if (copy === want && view.name === 'pchat') redraw();
}

async function loadEarlier(b) {
  const want = copy, load = want.load;
  busy(b, true);
  try {
    const r = await api(`v2/chats/${encodeURIComponent(want.uid)}/messages?before=${want.first}`);
    if (copy !== want || want.load !== load || r.first + r.messages.length !== want.first) return;   // it changed meanwhile
    const from = main.scrollHeight - main.scrollTop;
    Object.assign(want, { first: r.first, earlier: r.earlier, messages: [...r.messages, ...want.messages] });
    draw();
    main.scrollTop = main.scrollHeight - from;   // what you were reading stays where it is
  } catch (e) { toast(e.message, true); }
  finally { busy(b, false); }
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
let newFrom = 'tasks';  // the list New task was opened from: its form goes back there
const newTask = () => h('a.start', { href: '#new', onclick: () => { newFrom = view.tab; } }, '+ New task');
let triedCode = null;   // the pairing code this page has already sent by itself
const views = {
  tasks() {
    const groups = { Open: t => !closed(t), Backlog: t => t.status === 'Backlog', InProgress: t => t.status === 'InProgress', Qa: t => t.status === 'Qa', Closed: closed };
    const shown = state.tasks.filter(groups[filter]), all = [...state.tasks, ...state.otherTasks];
    const notice = state.computers.find(c => c.here)?.notice;
    return {
      title: 'Tasks', tab: 'tasks', parts: ['tasks', 'computers', 'otherTasks', 'commands'],
      nodes: [
        newTask(),
        h('div.filters', { role: 'group', 'aria-label': 'Show' }, Object.keys(groups).map(g =>
          h('button', { type: 'button', 'aria-pressed': String(filter === g), onclick: () => { filter = g; draw(); } },
            (columns[g] || g) + ' ' + all.filter(groups[g]).length))),
        notice && h('p.note', null, notice),
        ownHead(),
        shown.map(taskCard),
        !shown.length && (!loaded ? spinner() : h('p.empty', null, filter === 'Open' ? tapWord('No open tasks. Tap New task to file one.') : 'Nothing here.')),
        others().map(c => {
          const theirs = state.otherTasks.filter(t => t.owner === c.uid && groups[filter](t));
          return [computerHead(c), asked(x => x.owner === c.uid && x.command === 'task.create').map(commandCard), theirs.map(copiedTaskCard), !theirs.length && h('p.none', null, c.copiedUtc ? filter === 'Open' ? 'No open tasks.' : 'Nothing here.' : 'Nothing copied yet.')];
        })
      ]
    };
  },

  task(id) {
    const t = state.tasks.find(t => String(t.id) === id);
    if (!t) return { title: 'Task', tab: 'tasks', back: 'tasks', parts: ['tasks'], nodes: [loaded ? h('p.empty', null, "That task isn't in the queue any more.") : spinner()] };
    if (detail?.id !== t.id) loadDetail(t.id);
    const d = detail.data, running = t.agents.some(a => a.tone === 'Working' || a.tone === 'NeedsYou');
    return {
      title: t.key, tab: 'tasks', back: 'tasks', parts: ['tasks'],
      nodes: [
        h('h2', null, t.title),
        taskMeta(t), waitsLine(t),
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
        d?.lost && h('p.section', null, 'Its worktree is missing'),
        d?.lost && h('div.card', null,
          h('p', null, "The task's own worktree folder is gone, so no agent starts on it: it would change your real project folder."),
          h('p.meta', null, d.lost.archive ? 'Its archive has ' + d.lost.archive + '.' : "There's no archive of it to restore."),
          h('div.row', null,
            d.lost.archive && button('.main', 'Restore its worktree', b => fixWorktree(b, t.id, 'archive')),
            confirmButton('project ' + t.id, '', 'Use the project folder', 'Tap again to use the project folder', b => fixWorktree(b, t.id, 'project')))),
        !running && !d?.lost && h('p.section', null, closed(t) ? 'Reopen it with a new agent' : 'Start an agent on its prompt'),
        !running && !d?.lost && h('div.row', null, state.options.providers.map(p =>
          confirmButton('launch ' + t.id + p.id, '', p.name, 'Tap again to start ' + p.name, b => act(b, `tasks/${t.id}/launch`, { provider: p.id })))),
        d?.prompt && h('p.section', null, 'Prompt'), d?.prompt && h('pre.wrap', null, d.prompt),
        d?.folder && h('p.section', null, 'Folder'), d?.folder && h('p.mono.meta', null, d.folder),
        !d && detailState(detail)
      ]
    };
  },

  // A task and a chat of another computer.
  ptask(uid) {
    const t = state.otherTasks.find(t => t.uid === uid), c = t && computer(t.owner);
    if (!t) return { title: 'Task', tab: 'tasks', back: 'tasks', parts: ['otherTasks'], nodes: [loaded ? h('p.empty', null, 'The hub has no copy of that task any more.') : spinner()] };
    if (copyDetail?.uid !== uid) loadCopiedDetail(uid);
    const d = copyDetail.data, on = usable(t.owner), running = t.agents.some(a => a.tone === 'Working' || a.tone === 'NeedsYou');
    const change = (command, args, expect) => b => order(b, t.owner, command, { task: uid, ...args }, expect == null ? {} : { expect });
    // startWaiting only for a task whose computer said that it waits: an older version there doesn't know the word.
    const waits = t.waits || t.waitsIfReopened;
    const launch = provider => async b => { if (!waits || await startAnyway(t.key + ' ' + waits.text.replace('Waits', 'still waits') + '.')) change('task.launch', { provider, ...waits && { startWaiting: true } })(b); };
    return {
      title: t.key, tab: 'tasks', back: 'tasks', parts: ['otherTasks', 'computers', 'commands'],
      nodes: [
        c && computerHead(c), h('h2', null, t.title), taskMeta(t), waitsLine(t), t.schedule && h('p.meta', null, t.schedule), controlNote(t.owner), asked(x => x.about === uid).map(commandCard),
        d?.summary && h('p.lead', null, d.summary),
        t.agents.length > 0 && h('p.section', null, 'Agents'),
        t.agents.map(a => h(a.chatUid ? 'a.card' : 'div.card', { href: a.chatUid && '#pchat/' + a.chatUid }, h('span.dot.' + (a.tone || 'Idle'), null, a.text))),
        t.branch && h('p.section', null, on && t.worktree ? 'Changes' : 'Branch'),
        t.branch && (on && t.worktree && c.online ? h('a.card', { href: '#changes/' + uid }, h('h2', null, 'Review changes'), h('p.meta.mono', null, t.branch)) : h('p.mono.meta', null, t.branch)),
        on && t.worktree && !c.online && h('p.none', null, `Its changes can be shown while ${c.name} is online.`),
        on && h('p.section', null, 'Move to'),
        on && h('div.row', null, t.moves.map(to => {
          const go = change('task.move', { to }, t.status);
          return to === 'Cancelled' ? confirmButton('cancel ' + uid, '.bad', 'Cancelled', 'Tap again to cancel the task', go) : button('', columns[to], go);
        })),
        on && !running && h('p.section', null, closed(t) ? 'Reopen it with a new agent' : 'Start an agent on its prompt'),
        on && !running && h('div.row', null, c.providers.map(p => confirmButton('launch ' + uid + p.id, '', p.name, 'Tap again to start ' + p.name, launch(p.id)))),
        on && h('p.section', null, 'Task'),
        on && h('div.row', null, button('', t.pinned ? 'Unpin' : 'Pin', change('task.pin', { pinned: !t.pinned }, String(t.pinned))), button('', 'Rename', () => renameTask(t))),
        on && h('p.section', null, 'Priority'),
        on && h('div.filters', { role: 'group', 'aria-label': 'Priority' }, ['critical', 'high', 'medium', 'low'].map(p =>
          h('button', { type: 'button', 'aria-pressed': String(p === t.priority), onclick: e => p !== t.priority && change('task.priority', { priority: p }, t.priority)(e.currentTarget) }, p[0].toUpperCase() + p.slice(1)))),
        d?.prompt && h('p.section', null, 'Prompt'), d?.prompt && h('pre.wrap', null, d.prompt),
        d?.folder && h('p.section', null, 'Folder'), d?.folder && h('p.mono.meta', null, d.folder),
        !d && detailState(copyDetail)
      ]
    };
  },

  pchat(uid) {
    const a = state.otherChats.find(c => c.uid === uid), c = a && computer(a.owner);
    if (!a) return { title: 'Chat', tab: 'agents', back: 'agents', parts: ['otherChats'], nodes: [loaded ? h('p.empty', null, 'The hub has no copy of that chat any more.') : spinner()] };
    if (copy?.uid !== uid) copy = { uid };
    if (!a.rev) copy = { uid };   // turned off meanwhile: what was read goes too
    else if (copyDue(a)) loadCopy(a);
    const working = a.tone === 'Working' || a.tone === 'NeedsYou', on = usable(a.owner), open = !c?.online || a.open;   // offline: found out when it's back
    markRead(a);
    return {
      title: a.name, tab: 'agents', back: 'agents', parts: ['otherChats', 'otherApprovals', 'computers', 'commands'], follow: true,
      composer: on && open ? { hint: !c.online ? `Message for when ${c.name} is back` : working ? 'Queue a message for after this turn' : 'Message ' + a.name, attach: uid, hub: true,
        send: (text, files) => order($('send'), a.owner, 'chat.send', { chat: uid, text }, { files }, 'pchat/' + uid) } : null,
      nodes: [
        c && computerHead(c),
        h('div.meta', null, h('span.dot.' + (a.tone || 'Idle'), null, a.state), h('span', null, a.tool), a.taskUid && h('a.mono', { href: '#ptask/' + a.taskUid }, a.taskKey || 'Task')),
        controlNote(a.owner),
        on && !open && h('p.note', null, `This chat isn't open on ${c.name}. Open it there to go on with it, or start a new agent.`),
        !a.rev && h('p.empty', null, !c?.chatText ? `${nameOf(a.owner)} doesn't copy its chat messages. To see them here, turn it on there: Settings → Connections → SkreetOs hub → Also copy chat messages.` : 'No messages of this chat were copied yet.'),
        a.rev && copy.earlier && h('div.row.middle', null, button('', 'Show earlier messages', loadEarlier)),
        a.rev && copy.first > 0 && !copy.earlier && h('p.none', null, 'Older messages are only on that computer.'),
        a.rev && (copy.messages?.map(m => message(m)) ?? (copy.problem ? h('p.empty', null, copy.problem) : spinner())),
        a.rev && copy.messages?.some(m => m.role !== 'user' && fileRefs(m.text).length) && h('p.note', null, `The files named here are on ${nameOf(a.owner)}. They can't be opened on this page.`),
        a.rev && copy.messages && copy.problem && h('p.note', null, 'The newest messages couldn’t be loaded: ' + copy.problem),
        state.otherApprovals.filter(p => p.chatUid === uid).map(copiedApproval),
        asked(x => x.about === uid).map(commandCard),
        working && h('p.meta', null, h('span', null, a.activity), a.queued > 0 && h('span', null, a.queued + ' queued')),
        working && on && a.turnId && h('div.row', null, confirmButton('stop ' + a.turnId, '.bad', 'Stop', 'Tap again to stop it', b => order(b, a.owner, 'chat.stop', { chat: uid, turn: a.turnId })))
      ]
    };
  },

  // The orchestrator of another computer: it plans with that computer's own projects.
  pplan(uid) {
    const c = computer(uid);
    if (!c || c.here) return { title: 'Orchestrator', tab: 'chat', back: 'chat', parts: ['computers'], nodes: [loaded ? h('p.empty', null, "That computer isn't on this hub any more.") : spinner()] };
    if (planning?.uid !== uid) planning = { uid, rev: false };   // read once, also when nothing was said
    if (planning.rev !== c.orchestratorRev && !(Date.now() - planning.failed < copyRetry)) loadPlanning(c);
    return {
      title: 'Orchestrator', tab: 'chat', back: 'chat', parts: ['computers', 'commands'], follow: true,
      composer: usable(uid) ? { hint: c.online ? `What should ${c.name} do?` : `Message for when ${c.name} is back`, busy: c.online && c.orchestratorBusy,
        send: text => order($('send'), uid, 'orchestrator.send', { text }, {}, 'pplan/' + uid) } : null,
      nodes: [
        planBar(uid, clearOther(c)),
        computerHead(c), controlNote(uid),
        planning.messages?.map(m => message(m)) ?? (planning.problem ? h('p.empty', null, planning.problem) : spinner()),
        planning.messages?.length === 0 && !c.orchestratorBusy && h('p.empty', null, 'Nothing was said to it yet.'),
        c.online && c.orchestratorBusy && h('p.meta', null, h('span.dot.Working', null, 'Thinking…')),
        asked(x => x.owner === uid && x.command.startsWith('orchestrator.')).map(commandCard)
      ]
    };
  },

  changes(id) {
    if (changes?.id !== id || changes.stale) loadChanges(id);
    const d = changes.data, problem = changes.problem || d?.problem;
    return {
      title: 'Changes', tab: 'tasks', back: (isUid(id) ? 'ptask/' : 'task/') + id, parts: [],
      action: { label: 'Refresh', busy: changes.loading, run: () => loadChanges(id) },
      nodes: [
        d && h('p.meta', null, h('span', null, d.files === 1 ? '1 file' : d.files + ' files'), h('span.mono.counts', null, counts(d)),
          d.branch && h('span.mono', null, d.branch + (d.baseBranch ? ' → ' + d.baseBranch : ''))),
        problem && h('p.problem', { role: 'alert' }, problem),
        d?.changes.length > 0 && h('p.section', null, 'Files'),
        d?.changes.map(c => changeCard(id, c)),
        d?.files > d?.changes.length && h('p.empty', null, `The first ${d.changes.length} files are listed. See the rest on the PC.`),
        !problem && !d?.files && (d ? h('p.empty', null, 'No changes yet.') : spinner())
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
        d && !d.lines.length && !d.note && !d.more && h('p.empty', null, 'No line changes to show.'),
        diff.problem ? h('p.problem', { role: 'alert' }, diff.problem) : !d && spinner()
      ]
    };
  },

  // A text file of a chat's folder, read-only, at the line the agent named. A long one comes in parts.
  file(arg) {
    if (file?.arg !== arg) loadFile(arg);
    const want = file, d = want.data, at = fileAt(arg), last = d && d.first + d.lines.length - 1;
    const part = (label, line) => h('div.row.middle', null, button('', label, () => location.replace(fileHash(at.chat, { path: at.path, line }))));
    const rows = d && h('div.diff.code', null, d.lines.map((l, i) => h('div' + (d.first + i === d.line ? '.at' : ''), { 'data-line': d.first + i }, l || ' ')));
    rows?.style.setProperty('--digits', String(last).length);
    return {
      title: at.path.split(/[\\/]/).filter(Boolean).pop() || 'File', tab: 'agents', back: 'agent/' + at.chat, parts: [],
      drawn: () => { if (d && !want.shown) { want.shown = true; main.querySelector('.code .at')?.scrollIntoView({ block: 'center' }); } },
      nodes: [
        h('p.meta.mono.path', null, d?.path || at.path),
        d && h('p.meta', null, d.lines.length < d.total ? `Lines ${d.first}–${last} of ${d.total}` : d.total === 1 ? '1 line' : d.total + ' lines', ' · read-only'),
        d?.first > 1 && part('Show earlier lines', d.first - 1),
        d?.lines.length > 0 && rows,
        d && last < d.total && part('Show later lines', last + 1),
        d?.total === 0 && h('p.empty', null, 'This file is empty.'),
        want.problem ? h('p.problem', { role: 'alert' }, want.problem) : !d && spinner()
      ]
    };
  },

  // #new files a task and can start an agent on it.
  new() {
    const o = state.options, d = drafts.new ||= newDraft();
    const places = others().filter(c => c.control === 'on'), there = places.find(c => c.uid === d.computer);   // another computer; none = this one
    const gone = !!d.computer && !there;   // it was meant for one that can't be used any more: never quietly for this one instead
    d.folder ||= o.folder;
    const agents = there ? [{ id: '', name: 'As set there' }, ...there.providers] : o.providers;
    if (there ? !agents.some(p => p.id === d.provider) : !d.provider) d.provider = there ? '' : o.provider;
    if (there && !there.projects.some(p => p.uid === d.project)) d.project = there.projects[0]?.uid;
    const stored = there ? 'v2/chats/' : 'agents/';
    const tree = there ? null : worktreeBox(d);
    const keep = k => e => { d[k] = e.target.type === 'checkbox' ? e.target.checked : e.target.value; };
    const pick = (k, items, then) => h('select', { onchange: e => { keep(k)(e); then?.(); } }, items.map(([v, text]) => h('option', { value: v, selected: v === d[k] }, text)));
    const known = h('input', { value: d.folder || '', required: true, spellcheck: false, autocapitalize: 'off', placeholder: '~/projects/app', oninput: e => { d.folder = e.target.value; tree?.look(400); } });
    const files = h('div.files', { role: 'group', 'aria-label': 'Attached files', hidden: true });
    known.setAttribute('list', 'folders');   // the property is read-only
    const submit = h('button.main' + (sending.has('new') ? '.busy' : ''), { disabled: gone || !!there && !there.projects.length || sending.has('new'), 'aria-busy': sending.has('new') && 'true', title: pointer() && 'Create task (Ctrl+Enter)' }, 'Create task');
    return {
      title: 'New task', tab: newFrom, back: newFrom, parts: [],
      attach: { to: d.draft, at: stored + d.draft, key: 'new', box: files },
      nodes: [h('form', { onsubmit: async e => {
        e.preventDefault();
        const sent = [...attached.new || []], launch = d.launch, here = view.key;
        if (sent.length && !launch) { toast('Photos go to the agent when it starts. Tick Start the agent now, or remove them.', true); return; }
        if (!filesReady(sent) || gone || sending.has('new')) return;
        const send = e.target.querySelector('button.main'), { computer: at, project, ...own } = d, ids = sent.map(f => f.id);
        sending.add('new');   // the form may be drawn again meanwhile, with a button that works
        let r;
        try { r = !there ? await act(send, 'tasks', { ...own, worktree: tree.wanted(), launch, files: ids })
          : await order(send, there.uid, 'task.create', { project: d.project, prompt: d.prompt, title: d.title, priority: d.priority, provider: d.provider, launch, worktree: !!d.worktree },
              { files: ids, ...ids.length && { draft: d.draft } }, 'new'); }
        finally { sending.delete('new'); }
        const again = () => { if (view.name === 'new' && !send.isConnected) draw(); };   // drawn meanwhile, with its button off
        if (!r) { again(); return; }   // everything stays to try again
        forgetFiles('new', sent);
        for (const f of [...attached.new]) removeFile('new', f);   // added while it was being sent
        delete drafts.new;
        if (view.key !== here) { again(); return; }
        filter = 'Open';
        started = r.agentId;
        location.hash = r.agentId ? 'agent/' + r.agentId : 'tasks';
      } },
        (places.length > 0 || gone) && h('label', null, 'Computer', h('select', { onchange: e => {
          d.computer = e.target.value; d.provider = '';
          draw();
          for (const f of attached.new || []) moveUpload(f, view.attach);   // they wait where the message goes
        } }, [{ uid: '', name: (state.computers.find(c => c.here)?.name || 'This hub') + ' · this hub', online: true }, ...places, ...gone ? [{ uid: d.computer, name: nameOf(d.computer) + ' · can’t be used', online: true }] : []].map(c => h('option', { value: c.uid, selected: c.uid === d.computer }, c.name + (c.online ? '' : ' · offline'))))),
        gone && h('p.problem', { role: 'alert' }, controlProblem(computer(d.computer), nameOf(d.computer)) + ' Or pick another computer.'),
        there && !there.online && h('p.note', null, `${there.name} is offline. This waits on the hub until it's back: up to a day with an agent, else a week.`),
        h('label', null, 'What should be done?', h('textarea', { rows: 6, maxLength: 20000, required: true, value: d.prompt, oninput: keep('prompt') })),
        files,
        h('div.row', null,
          button('', 'Add photos', () => pickFiles('image/*')),
          !there && button('', 'Add project', async () => {
            const folder = await addProject();
            if (!folder) return;
            d.folder = folder;
            if (!state.options.folders.includes(folder)) state.options.folders.push(folder);   // the next live update has it too
            if (view.name === 'new') draw();
          })),
        h('div.row.wide', null, submit),
        h('label', null, 'Title (optional)', h('input', { maxLength: 160, value: d.title, oninput: keep('title') })),
        // On Linux this page is SkreetOs's own window, so a folder it doesn't know yet can be typed in.
        there ? h('label', null, 'Project', there.projects.length ? pick('project', there.projects.map(p => [p.uid, p.name])) : h('p.note', null, `${there.name} has no projects yet. Start one there first.`))
          : o.anyFolder
          ? h('label', null, 'Project folder', known, h('datalist', { id: 'folders' }, o.folders.map(f => h('option', { value: f }))))
          : h('label', null, 'Project folder', pick('folder', o.folders.map(f => [f, folderName(f) + ' · ' + f]), () => tree.look())),
        h('label', null, 'Priority', pick('priority', [['', 'Automatic'], ['critical', 'Critical'], ['high', 'High'], ['medium', 'Medium'], ['low', 'Low']])),
        h('label', null, 'Agent', pick('provider', agents.map(p => [p.id, p.name]))),
        h('label.check', null, h('input', { type: 'checkbox', checked: d.launch, onchange: keep('launch') }), 'Start the agent now'),
        tree ? tree.nodes : [h('label.check', null, h('input', { type: 'checkbox', checked: !!d.worktree, onchange: keep('worktree') }), 'Work in its own git worktree'),
          d.launch && h('p.meta', null, `For a git repository only. This page can't see whether that project on ${there.name} is one.`)])]
    };
  },

  agents() {
    const rank = { Error: 0, NeedsYou: 1, Review: 2, Working: 3 };
    const sorted = list => [...list].sort((a, b) => (rank[a.tone] ?? 4) - (rank[b.tone] ?? 4)), list = sorted(state.agents);
    return {
      title: 'Agents', tab: 'agents', parts: ['agents', 'computers', 'otherChats', 'commands'],
      nodes: [newTask(), ownHead(), list.map(a => h('a.card', { href: '#agent/' + a.id },
        h('div.meta', null, h('span.dot.' + a.tone, null, a.state), a.taskKey && h('span.mono', null, a.taskKey), h('span.end', null, a.tool)),
        h('h2', null, a.name), h('p', null, a.title), a.activity && h('p.meta', null, a.activity))),
        !list.length && (loaded ? h('p.empty', null, tapWord('No agents are open. Tap New task to start one.')) : spinner()),
        others().map(c => {
          const theirs = state.otherChats.filter(x => x.owner === c.uid), open = sorted(theirs.filter(x => x.tone || x.state === 'Was working')), rest = theirs.filter(x => !open.includes(x));
          return [computerHead(c), asked(x => x.owner === c.uid && x.command === 'task.create').map(commandCard), open.map(copiedChatCard),
            rest.length > 0 && h('details.more', null, h('summary', null, rest.length === 1 ? '1 chat that isn’t open' : rest.length + ' chats that aren’t open'), rest.map(copiedChatCard)),
            !theirs.length && h('p.none', null, c.copiedUtc ? 'No chats in the last 30 days.' : 'Nothing copied yet.')];
        })]
    };
  },

  agent(id) {
    const a = state.agents.find(a => a.id === id);
    if (!a) return { title: 'Agent', tab: 'agents', back: 'agents', parts: ['agents'], nodes: [id === started ? spinner('Starting…') : loaded ? h('p.empty', null, "That agent isn't open in SkreetOs any more.") : spinner()] };
    started = null;
    if (chat?.id !== id) chat = { id };
    if (chat.rev !== a.rev) loadChat(a);
    const working = a.tone === 'Working' || a.tone === 'NeedsYou', link = chatFiles(a), messages = chat.messages?.map(m => message(m, link));
    chat.files.look();
    return {
      title: a.name, tab: 'agents', back: 'agents', parts: ['agents', 'approvals'], follow: true,
      composer: { hint: working ? 'Queue a message for after this turn' : 'Message ' + a.name, attach: id, send: (text, files) => act($('send'), `agents/${id}/messages`, { text, files }) },
      nodes: [
        h('div.meta', null, h('span.dot.' + a.tone, null, a.state), h('span', null, a.tool), h('span', null, folderName(a.folder)),
          a.taskId && h('a.mono', { href: '#task/' + a.taskId }, a.taskKey || 'Task')),
        chat.messages?.length === 0 && h('p.empty', null, 'A new chat. Send the first message below.'),
        messages ?? (chat.problem ? h('p.problem', { role: 'alert' }, "Couldn't load this chat: " + chat.problem) : spinner()),
        chat.messages && chat.problem && h('p.note', null, 'The newest messages couldn’t be loaded: ' + chat.problem),
        state.approvals.filter(p => p.agentId === id).map(approvalCard),
        working && h('p.meta', null, h('span', null, a.activity), a.queued > 0 && h('span', null, a.queued + ' queued')),
        working && h('div.row', null, confirmButton('stop ' + id, '.bad', 'Stop', 'Tap again to stop it', b => act(b, `agents/${id}/stop`)))
      ]
    };
  },

  needs() {
    return {
      title: 'Needs you', tab: 'needs', parts: ['needs', 'approvals', 'tasks', 'computers', 'otherNeeds', 'otherApprovals', 'commands'],
      nodes: [
        state.approvals.map(approvalCard),
        state.needs.map(x => h('div.card', null,
          h('div.meta', null, h('span.dot.NeedsYou', null, x.reason || 'decision'), x.taskKey && h('span.mono', null, x.taskKey), h('span.end', null, time(x.atUtc))),
          h('p', null, x.text),
          h('div.row', null,
            button('.main', 'Reply', () => { drafts.chat = `About ${x.taskKey || '“' + x.text.slice(0, 80) + '”'}: `; location.hash = 'chat'; }),
            state.tasks.some(t => t.id === x.taskId) && button('', 'Open ' + x.taskKey, () => location.hash = 'task/' + x.taskId),
            button('', 'Done', b => act(b, `needs/${x.id}/done`))))),
        others().map(c => {
          const asks = state.otherApprovals.filter(p => p.owner === c.uid), needs = state.otherNeeds.filter(x => x.owner === c.uid), mine = asked(x => x.owner === c.uid), on = usable(c.uid);
          return asks.length + needs.length + mine.length > 0 && [computerHead(c), asks.length + needs.length > 0 && controlNote(c.uid), asks.map(copiedApproval), needs.map(x => h('div.card', null,
            h('div.meta', null, h('span.dot.NeedsYou', null, x.reason || 'decision'), x.taskKey && h('span.mono', null, x.taskKey), h('span.end', null, time(x.atUtc))),
            h('p', null, x.text),
            h('div.row', null,
              on && button('.main', 'Reply', () => { drafts['pplan/' + c.uid] = `About ${x.taskKey || '“' + x.text.slice(0, 80) + '”'}: `; location.hash = 'pplan/' + c.uid; }),
              x.taskUid && button('', 'Open ' + (x.taskKey || 'task'), () => location.hash = 'ptask/' + x.taskUid),
              on && button('', 'Done', b => order(b, c.uid, 'need.resolve', { need: x.uid })))))
            , mine.length > 0 && h('p.section', null, 'What you asked for'), mine.map(commandCard)];
        }),
        !waiting() && !asked(() => true).length && (loaded ? h('p.empty', null, 'Nothing needs you. Permission requests and decisions show up here.') : spinner())
      ]
    };
  },

  chat() {
    const o = state.orchestrator;
    return {
      title: 'Orchestrator', tab: 'chat', parts: ['orchestrator', 'computers'], follow: true,
      composer: { hint: 'What do you want done?', busy: o.busy, send: text => act($('send'), 'orchestrator', { text }) },
      nodes: [
        planBar(ownUid(), clearOwn(o)),
        o.messages.map(m => message(m)),
        o.busy && h('p.meta', null, h('span.dot.Working', null, 'Thinking…')),
        !o.messages.length && !o.busy && (loaded ? h('p.empty', null, 'Describe what you want done. It files the tasks, starts the agents and keeps track.') : spinner())
      ]
    };
  },

  usage() {
    if (usageDue()) loadUsage();
    const u = usage, pcs = u.pcs || [], here = state.computers.find(c => c.here);
    return {
      title: 'Usage', tab: 'usage', parts: ['computers', 'update'],
      action: { label: 'Refresh', busy: u.loading, run: () => { loadUsage(); redraw(); } },
      nodes: [
        pcs.length > 0 && h('h2.usage-group', null, h('span.dot.Online', null, here?.name || 'This computer'), h('span.end', null, hub ? 'This hub' : 'This PC')),
        u.own ? usageCards(u.own, !pcs.length) : u.ownProblem && h('p.problem', { role: 'alert' }, u.ownProblem),
        u.pcsProblem && h('p.problem', { role: 'alert' }, u.pcsProblem),
        pcs.map(p => [usageHead(computer(p.computer) || p), usageCards(p.usage || {}, false)]),
        !u.own && !u.ownProblem && spinner('Reading usage…'),
        updateCard(state.update)
      ]
    };
  },

  control() {
    return {
      title: 'Control', tab: 'control', parts: ['computers'],
      nodes: others().length ? controlNodes() : [h('p.empty', null, 'No PC is paired with this hub yet. Once one is, you can let it control this hub here.')]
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
        hub && h('p.lead', null, 'On the computer the hub runs on, ask it for a pairing code (its --pair command, docs/LINUX.md) and type the code here. Paired before? This hub was updated and now keeps its sign-in in this app instead of a cookie, so each phone pairs once more.'),
        !hub && h('p.lead', null, linux && here ? 'Start SkreetOs again (bash run-linux.sh) while it runs: it opens this page with a new code filled in.'
          : 'On the computer SkreetOs runs on, run: bash run-linux.sh --pair'),
        !installed && !here && h('div.card', null, h('h2', null, 'Want it on your Home Screen?'),
          h('p', null, "Add it first: tap Share, then Add to Home Screen. Open SkreetOs from there and type the code in the app. The app may not share this browser's pairing, and a code works once.")),
        form = h('form', { onsubmit: async e => {
          e.preventDefault();
          const b = e.target.querySelector('button');
          busy(b, true); problem.textContent = '';
          try {
            const r = await api('pair', { code: input.value, name: name.value });
            if (r.token) await signIn.keep(r.token);
            history.replaceState(null, '', '#agents'); start();
          }
          catch (x) { problem.textContent = x.message; busy(b, false); }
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
  else if (name === 'pair' || !Object.hasOwn(views, name)) name = 'agents';   // the page it opens on
  const arg = rest.join('/'), key = name + '/' + arg, same = view.key === key;
  if (!same) { detail = diff = copyDetail = file = null; readNow = null; if (changes) changes.stale = true; if (usage) usage.stale = true; }   // read again each time they're opened
  const next = views[name](arg);
  const stick = next.follow && (!same || main.scrollHeight - main.scrollTop - main.clientHeight < 80), top = main.scrollTop;
  const open = same ? [...main.querySelectorAll('details')].map(d => d.open) : [];
  const focused = same ? controls().indexOf(document.activeElement) : -1;

  view = { ...next, name, key, draft: next.composer && (name === 'chat' ? 'chat' : key) };
  if (next.composer?.attach) view.attach = { to: next.composer.attach, at: (next.composer.hub ? 'v2/chats/' : 'agents/') + next.composer.attach, key: view.draft, box: $('files') };
  main.replaceChildren(...next.nodes.flat(Infinity).filter(n => n));
  if (!same || next.attach) showFiles();   // a form is drawn anew, the composer stays; before the focus is put back
  main.querySelectorAll('details').forEach((d, i) => { if (open[i]) d.open = true; });
  if (focused >= 0) controls()[focused]?.focus({ preventScroll: true });
  $('title').textContent = next.title;
  document.title = next.title + ' · SkreetOs ' + $('profile').textContent;
  $('back').hidden = !next.back;
  $('action').hidden = !next.action;
  if (next.action) $('action').textContent = next.action.label;
  busy($('action'), !!next.action?.busy);   // reading again: its spinner says so
  $('tabs').hidden = $('fab').hidden = !paired;
  controlTab.hidden = !paired || !others().length;
  for (const a of tabKeys) a.hash === '#' + next.tab ? a.setAttribute('aria-current', 'page') : a.removeAttribute('aria-current');
  sections.current('#' + next.tab);

  composer.hidden = !next.composer;
  if (next.composer) {
    box.placeholder = next.composer.hint;
    box.setAttribute('aria-label', next.composer.hint);
    $('send').disabled = !!next.composer.busy || sending.has(view.draft);
    $('attach').hidden = !next.composer.attach;
    if (!same) { box.value = drafts[view.draft] || ''; grow(); }
  }
  const back = !same && place?.key === key ? place.top : null;   // from a file to where its link is
  if (!same && name !== 'file') place = null;
  const to = back ?? (stick ? main.scrollHeight - main.clientHeight : same ? top : 0);
  if (Math.abs(main.scrollTop - to) > 1) main.scrollTop = to;
  if (!same && paired) main.focus({ preventScroll: true });
  sections.place();   // above the composer, if it came
  next.drawn?.();
  tick();
}

// A live update waits while a finger is down or text is selected: replacing the page then would eat the tap or selection.
// Also while you're in a text field on the page: a new field in its place would cut off the iPhone keyboard's dictation.
let touching = false, stale = false;
const typing = () => main.contains(document.activeElement) && document.activeElement.matches('textarea, input:not([type=checkbox])');
function redraw() { if (touching || typing() || !getSelection().isCollapsed) stale = true; else draw(); }
const settle = () => { if (stale) redraw(); };
main.addEventListener('focusout', () => setTimeout(settle));   // once the next field, if any, has the focus
addEventListener('pointerdown', () => touching = true, true);
for (const up of ['pointerup', 'pointercancel']) addEventListener(up, () => setTimeout(() => { touching = false; settle(); }, 60), true);
document.addEventListener('selectionchange', settle);

const waiting = () => state.needs.length + state.approvals.length + state.otherNeeds.length + state.otherApprovals.length + undone();
function badge() {
  const n = waiting(), b = $('badge');
  b.hidden = !n; b.textContent = n;
  sections.badge(n);
  if (navigator.setAppBadge) (n ? navigator.setAppBadge(n) : navigator.clearAppBadge()).catch(() => {});
}

// Countdowns on permission requests, once a second without redrawing.
function tick() {
  for (const e of main.querySelectorAll('.countdown')) {
    const s = Math.max(0, Math.round((new Date(e.dataset.until) - Date.now()) / 1000));
    e.textContent = Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0') + ' left';
  }
  for (const e of main.querySelectorAll('[data-ago]')) { const t = ago(e.dataset.ago); if (e.textContent !== t) e.textContent = t; }
  if (link.state === 'offline') showLink();   // its countdown
}
setInterval(tick, 1000);

// ---------------- live updates ----------------
// The server sends each part that changed, and a ping at least every 15 s. No word for 35 s means the connection is dead
// even if the phone hasn't noticed (it slept, or changed network), so it starts over.
let source, heard = 0, retry, wait = 1000;
// The bar under the header (linkStatus in connection.js): nothing while connected, else trying, waiting for the next try, or back again.
const link = { state: 'connected', tries: 0, nextAt: 0, why: 'lost', backTimer: 0 };
function showLink() {
  const s = linkStatus({ state: link.state, online: navigator.onLine, tries: link.tries, retryIn: link.nextAt - Date.now(), why: link.why }), bar = $('offline');
  bar.hidden = !s;
  if (!s) return;
  bar.dataset.tone = s.tone;
  if ($('link-text').textContent !== s.text) $('link-text').textContent = s.text;
  $('link-retry').hidden = !s.retry;
}
function linkUp() {
  if (link.state === 'connected' || link.state === 'back') return;
  const was = link.tries > 0;
  link.tries = 0;
  link.state = was ? 'back' : 'connected';
  clearTimeout(link.backTimer);
  if (was) link.backTimer = setTimeout(() => { if (link.state === 'back') { link.state = 'connected'; showLink(); } }, 2500);
  showLink();
}
$('link-retry').addEventListener('click', () => { wait = 1000; start(); });
addEventListener('offline', showLink);

function connect(all) {
  clearTimeout(retry);
  source?.close();
  heard = Date.now();
  const s = source = listen(all ? '/api/v2/events' : '/api/events', signIn.headers(), (part, data) => {
    if (s !== source) return;
    heard = Date.now(); wait = 1000; linkUp();
    if (!Object.hasOwn(state, part)) return;   // a ping
    state[part] = JSON.parse(data);
    if (part === 'commands') {
      const found = hubOrders.seen(state.commands.map(c => c.id));
      state.commands.filter(c => found.includes(c.id)).forEach(gotThrough);
      for (const c of state.commands) if (!isOpen(c) && !isBad(c)) delete written[c.id];   // done or cancelled: no need to keep its text
    }
    if (/needs|approvals|commands/i.test(part)) badge();
    const first = part === 'options' && !loaded;   // options come last in the first batch: everything is here now
    if (first) loaded = true;
    if (first || view.parts.includes(part) || part === 'computers' && controlTab.hidden === others().length > 0) soon();   // the Control tab comes or goes
  }, why => { if (s === source) reconnect(why); });
}

// Parts that arrive together are drawn once, and a busy computer doesn't make the page redraw all the time.
let drawing = null, drawnAt = 0;
function soon() {
  drawing ??= setTimeout(() => { drawing = null; drawnAt = Date.now(); redraw(); }, Math.max(0, drawnAt + 250 - Date.now()));
}

// why: 'lost' or 'error', as linkStatus takes it.
function reconnect(why = 'lost') {
  source?.close();
  source = null;
  clearTimeout(retry);
  clearTimeout(link.backTimer);
  link.tries++; link.why = why; link.state = 'offline'; link.nextAt = Date.now() + wait;
  showLink();
  retry = setTimeout(start, wait);
  wait = Math.min(wait * 2, 15000);
}

// refused: the token that wasn't taken.
function signedOut(refused) {
  if (refused && signIn.token && refused !== signIn.token) return;   // an answer from before this phone paired again
  signIn.forget(refused);
  if (paired === false) return;
  paired = false;
  source?.close();
  source = null;
  clearTimeout(retry);
  link.tries = 0; link.state = 'connected';
  showLink();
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
  await signIn.load();
  const token = signIn.token;
  if (link.state === 'offline') { link.state = 'connecting'; showLink(); }
  // A hub that's asleep or out of reach often gives no answer at all, so this doesn't wait the minute other requests do.
  // Signed out (401): the pairing screen, not retries.
  try { r = await api('session', undefined, 15000); } catch (e) { if (e.lost || paired !== false) reconnect(e.lost ? 'lost' : 'error'); return; }
  showProfile(r.profile);
  hub = !!r.header;
  if (!r.paired) { signedOut(token); return; }
  const was = paired;
  paired = true;
  if (!was) draw();
  connect(r.computers);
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
  if (sending.has(from) || !filesReady(files)) return;
  sending.add(from);
  let went = false;
  try { went = await view.composer.send(text, files.map(f => f.id)); }
  finally { sending.delete(from); $('send').disabled = !!view.composer?.busy || sending.has(view.draft); }
  if (!went) return;   // it stays in the box to try again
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
// The worktree box for a folder here: on for a git folder, off and disabled (with the reason) for one that can't have a worktree. What you
// pick wins. It changes in place, so typing a folder isn't interrupted.
function worktreeBox(d) {
  let known = null, turn = 0, timer;   // known: the answer for the folder as it is now
  const tick = h('input', { type: 'checkbox', onchange: e => { d.worktree = e.target.checked; } }), why = h('p.meta', { role: 'status' });
  const show = () => {
    tick.disabled = !!known && !known.can;
    tick.checked = known ? known.can && (d.worktree ?? true) : !!d.worktree;
    why.textContent = known?.problem || '';
    why.hidden = !why.textContent;
  };
  const look = (wait = 0) => {
    const mine = ++turn, folder = d.folder;
    known = null; show();
    clearTimeout(timer);
    if (folder) timer = setTimeout(async () => {
      const answer = await api('worktree?folder=' + encodeURIComponent(folder)).catch(() => null);   // no answer: SkreetOs decides when it's sent
      if (mine === turn) { known = answer; show(); }
    }, wait);
  };
  look();
  // null: not known yet and nothing picked, so SkreetOs looks at the folder itself
  return { nodes: [h('label.check', null, tick, 'Work in its own git worktree'), why], look, wanted: () => known && !known.can ? false : d.worktree ?? (known ? true : null) };
}

const newDraft = () => ({ prompt: '', title: '', priority: '', launch: true, worktree: null, draft: draftId() });   // worktree: what you picked, null = it follows the folder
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
  const { at, key } = view.attach, list = attached[key] ||= [];
  for (const file of files) {
    if (list.length >= maxFiles) { toast(`Up to ${maxFiles} files fit in one message.`, true); break; }
    if (file.size > maxFile) { toast(file.name + ' is over 2 GB.', true); continue; }
    const f = { file, at, state: h('span.state', null, 'Waiting'), thumb: h('span.thumb', { 'aria-hidden': 'true' }) };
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

const discard = f => api(f.at + '/discard', { file: f.id }).catch(() => {});   // otherwise the PC clears it after a day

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

// The message goes to another computer now, so its files have to wait somewhere else.
function moveUpload(f, to) {
  if (!to || f.at === to.at) return;
  if (f.id) discard(f);
  f.at = to.at;
  if (f.id || f.failed) { f.id = null; queueUpload(f); }
  // else it's on its way or waiting: startUpload sees that the place changed
}

// The hub deletes a message's files once it's over, so what's still in the box goes there again.
function uploadAgain(files) { for (const f of files) if (!f.removed) { discard(f); f.id = null; queueUpload(f); } }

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
    f.headers = signIn.headers();
    const at = f.at, id = await sendFile(f, `/api/${f.at}/files?name=${encodeURIComponent(f.file.name)}`, show);
    if (f.at !== at) { api(at + '/discard', { file: id }).catch(() => {}); queueUpload(f); return; }   // it has to wait elsewhere now
    f.id = id;
    show(size(f.file.size));
    if (f.removed) discard(f);
  } catch (e) {
    if (e.status === 401) signedOut(f.headers?.Authorization?.slice(7));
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

// With a keyboard: Esc goes back, Alt+1…6 opens a section, Ctrl+Enter (⌘+Enter) sends a form such as New task.
tabKeys.forEach((a, i) => { a.setAttribute('aria-keyshortcuts', 'Alt+' + (i + 1)); if (pointer()) a.title = `${a.querySelector('.label')?.textContent || ''} (Alt+${i + 1})`; });   // the name too: the sidebar shows only icons
$('back').setAttribute('aria-keyshortcuts', 'Escape');
if (pointer()) { $('back').title = 'Back (Esc)'; $('send').title = 'Send (Enter)'; }
$('attach').title = 'Add photos, videos or files';
document.addEventListener('keydown', e => {
  if (e.defaultPrevented || e.isComposing || document.querySelector('dialog[open]')) return;   // a dialog has its own Esc
  const field = e.target.closest?.('input, textarea, select');
  if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && field?.form && field.form !== composer) { e.preventDefault(); field.form.requestSubmit(); return; }
  if (e.key === 'Escape' && view.back && !(field && field.value)) { e.preventDefault(); location.hash = view.back; return; }
  if (e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey && paired && /^Digit[1-9]$/.test(e.code)) {
    const a = tabKeys[+e.code.slice(5) - 1];
    if (a && !a.hidden) { e.preventDefault(); location.hash = a.hash; }
  }
});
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
// It always opens on Agents: a reload, or a phone bringing back the Home Screen app, keeps the last page's #, so that's dropped.
// Only a pairing link (#pair=…, which SkreetOs on Linux opens itself) is kept.
if (!location.hash.startsWith('#pair=')) history.replaceState(null, '', '#agents');
start();
