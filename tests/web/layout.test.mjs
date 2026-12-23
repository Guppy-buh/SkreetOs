// src/Web/index.html and app.js: which page opens first, the New task button and the Control menu. `node --test tests/web`.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = name => readFileSync(new URL('../../src/Web/' + name, import.meta.url), 'utf8');
const html = read('index.html'), app = read('app.js');

test('Agents is the first section, in the bar and so in the phone menu (fab.js reads the bar)', () => {
  const tabs = html.slice(html.indexOf('<nav id="tabs"'), html.indexOf('</nav>'));
  assert.deepEqual([...tabs.matchAll(/href="#(\w+)"/g)].map(m => m[1]), ['agents', 'tasks', 'needs', 'chat', 'usage']);
});

test('it opens on Agents, also after pairing', () => {
  assert.match(app, /!Object\.hasOwn\(views, name\)\) name = 'agents'/);
  assert.match(app, /history\.replaceState\(null, '', '#agents'\)/);
});

test('on startup it drops the page a reload or the Home Screen app brings back, keeping only a pairing link', () => {
  const end = app.slice(app.lastIndexOf("navigator.serviceWorker.register"));
  assert.match(end, /if \(!location\.hash\.startsWith\('#pair='\)\) history\.replaceState\(null, '', '#agents'\);\nstart\(\);\s*$/);
});

test('the button at the top of a list starts a new task, not a new agent', () => {
  assert.match(app, /const newTask = \(\) => h\('a\.start', \{ href: '#new',[^\n]*'\+ New task'\)/);
  assert.doesNotMatch(app, /New agent'\)|newAgent\(/);
  const agents = app.slice(app.indexOf('  agents() {'), app.indexOf('  agent(id) {'));
  assert.match(agents, /nodes: \[newTask\(\)/);
});

test('Control is a menu beside Personal/Work, and no longer on the Tasks page', () => {
  const top = html.slice(html.indexOf('<header id="top">'), html.indexOf('</header>'));
  assert.match(top, /id="profile"[^\n]*\n\s*<button id="control"[^>]*aria-controls="control-menu"/);
  assert.match(html, /id="control-menu" role="dialog"/);
  const tasks = app.slice(app.indexOf('  tasks() {'), app.indexOf('  task(id) {'));
  assert.doesNotMatch(tasks, /Control|allowLink|#pcs/);
  assert.doesNotMatch(app, /\n {2}pcs\(\) \{/);
  assert.match(app, /v2\/computers\/\$\{c\.uid\}\/allow`, \{ on: false \}/);   // Take back, now in the menu
});
