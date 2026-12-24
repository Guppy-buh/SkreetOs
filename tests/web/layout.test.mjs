// src/Web/index.html and app.js: which page opens first, the New task button, the Control tab and the sidebar. `node --test tests/web`.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = name => readFileSync(new URL('../../src/Web/' + name, import.meta.url), 'utf8').replace(/\r\n/g, '\n');   // a Windows checkout may have CRLF
const html = read('index.html'), app = read('app.js');

const tabs = html.slice(html.indexOf('<nav id="tabs"'), html.indexOf('</nav>'));

test('Agents is the first section and Control the last, below Usage, in the sidebar and so in the phone menu (fab.js reads the sidebar)', () => {
  assert.deepEqual([...tabs.matchAll(/href="#(\w+)"/g)].map(m => m[1]), ['agents', 'tasks', 'needs', 'chat', 'usage', 'control']);
  assert.match(tabs, /<a href="#control" hidden>Control<\/a>/);   // until a PC is paired
});

test('it opens on Agents, also after pairing', () => {
  assert.match(app, /!Object\.hasOwn\(views, name\)\) name = 'agents'/);
  assert.match(app, /history\.replaceState\(null, '', '#agents'\)/);
});

test('on startup it drops the page a reload or the Home Screen app brings back, keeping only a pairing link', () => {
  const end = app.slice(app.lastIndexOf("navigator.serviceWorker.register"));
  assert.match(end, /if \(!location\.hash\.startsWith\('#pair='\)\) history\.replaceState\(null, '', '#agents'\);\r?\nstart\(\);\s*$/);
});

test('the button at the top of a list starts a new task, not a new agent', () => {
  assert.match(app, /const newTask = \(\) => h\('a\.start', \{ href: '#new',[^\n]*'\+ New task'\)/);
  assert.doesNotMatch(app, /New agent'\)|newAgent\(/);
  const agents = app.slice(app.indexOf('  agents() {'), app.indexOf('  agent(id) {'));
  assert.match(agents, /nodes: \[newTask\(\)/);
});

test('Control is a tab below Usage, no longer a menu beside Personal/Work nor on the Tasks page', () => {
  const top = html.slice(html.indexOf('<header id="top">'), html.indexOf('</header>'));
  assert.doesNotMatch(top, /control/);
  assert.doesNotMatch(html, /control-menu/);
  assert.doesNotMatch(app, /controlOpen|toggleControl|\$\('control'\)/);
  const control = app.slice(app.indexOf('  control() {'), app.indexOf('  pair(code) {'));
  assert.match(control, /title: 'Control', tab: 'control', parts: \['computers'\]/);
  assert.match(app, /controlTab\.hidden = !paired \|\| !others\(\)\.length;/);
  const tasks = app.slice(app.indexOf('  tasks() {'), app.indexOf('  task(id) {'));
  assert.doesNotMatch(tasks, /Control|allowLink|#pcs/);
  assert.doesNotMatch(app, /\n {2}pcs\(\) \{/);
  assert.match(app, /v2\/computers\/\$\{c\.uid\}\/allow`, \{ on: false \}/);   // Take back, now on the Control tab
});

test('on a computer the sections are icons that slide in from the right edge, not a bar at the bottom', () => {
  const css = read('style.css'), fab = read('fab.js');
  assert.doesNotMatch(html + app + fab + css, /side-toggle/);
  assert.match(app, /sideBar\(\$\('tabs'\)\)/);
  assert.match(css, /#tabs \{[^}]*translate: 100%/);
  assert.match(css, /\.side-open #tabs \{ translate: none; \}/);
  assert.match(css, /#tabs \{ position: fixed; z-index: 15; top: 0; right: 0; bottom: 0; width: var\(--side\);[^}]*flex-direction: column/);
  assert.match(css, /body\.side-open[^{]*\{ right: var\(--side\); \}/);   // the page makes room
  assert.doesNotMatch(css, /#tabs \{[^}]*border-top/);
});

test("the orchestrator's computers and Clear chat stay in sight in a long chat, on the hub's own page and another computer's", () => {
  const own = app.slice(app.indexOf('  chat() {'), app.indexOf('  usage() {')), other = app.slice(app.indexOf('  pplan(uid) {'), app.indexOf('  changes(id) {'));
  assert.match(own, /nodes: \[\s*planBar\(ownUid\(\), clearOwn\(o\)\)/);
  assert.match(other, /nodes: \[\s*planBar\(uid, clearOther\(c\)\)/);
  assert.match(read('style.css'), /\.plan-bar \{ position: sticky; top: -4px;/);
});

test('the usage page shows the version and update status, live and as text only', () => {
  const from = app.indexOf('function updateCard(u)'), code = app.slice(from, app.indexOf('// ---------------- usage', from));
  const h = (what, props, ...children) => ({ what, text: children.flat(Infinity).filter(Boolean).map(c => c.text ?? c).join(' ') });
  const card = new Function('h', 'hub', 'agoText', code + '; return updateCard;')((...a) => h(...a), true, at => 'ago ' + at);
  assert.equal(card(null), null);
  const failed = card({ version: '1.0.0 (abcdef1)', state: 'Failed', label: 'Update failed', detail: 'It took too long.', checkedUtc: 'T' });
  assert.equal(failed.text, "This hub's SkreetOs Version 1.0.0 (abcdef1) Last update check ago T Updates Update failed It took too long.");
  assert.match(card({ version: '1', state: 'Off', label: 'Automatic updates are off', detail: '', checkedUtc: null }).text, /none yet Updates Automatic updates are off$/);
  assert.match(app, /tab: 'usage', parts: \['computers', 'update'\]/);
});

test("a live update waits while you type or dictate in a field on the page, and is drawn once you leave it", async () => {
  const from = app.indexOf('let touching = false'), code = app.slice(from, app.indexOf("addEventListener('pointerdown'", from));
  let drawn = 0, leave;
  const field = { matches: () => true }, link = { matches: () => false }, body = { matches: () => false };
  const main = { contains: e => e === field || e === link, addEventListener: (type, f) => { assert.equal(type, 'focusout'); leave = f; } };
  const document = { activeElement: field };
  const redraw = new Function('main', 'document', 'getSelection', 'draw', code + '; return redraw;')(main, document, () => ({ isCollapsed: true }), () => drawn++);
  redraw();
  assert.equal(drawn, 0);
  document.activeElement = link;
  leave();
  await new Promise(r => setTimeout(r, 5));
  assert.equal(drawn, 1);
  document.activeElement = body;   // the message box under a chat is outside the page part that's redrawn
  redraw();
  assert.equal(drawn, 2);
});
