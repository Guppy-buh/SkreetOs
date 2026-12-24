// Tasks that wait on others in src/Web/app.js: the line on a card, and the question before an agent starts too early. `node --test tests/web`.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const app = readFileSync(new URL('../../src/Web/app.js', import.meta.url), 'utf8').replace(/\r/g, '');
const piece = (from, to) => app.slice(app.indexOf(from), app.indexOf(to));

// answers: what the server says, one after the other. yes: what you tap in each question.
function load(answers, yes) {
  const page = vm.createContext({ sent: [], asked: [], toasts: [], busy() {}, toast: (m, bad) => page.toasts.push([m, !!bad]),
    startAnyway: async m => { page.asked.push(['waiting', m]); return yes; }, sendAnyway: async () => { page.asked.push(['secret']); return yes; } });
  vm.runInContext(piece('async function attempt(', '// SkreetOs held a message back') + '\nglobalThis.attempt = attempt;', page);
  page.go = () => page.attempt({}, { provider: 'claude' }, async body => {
    page.sent.push(JSON.stringify(body));
    const a = answers.shift();
    if (a.ok) return a;
    throw Object.assign(new Error(a.error), a);
  }, r => r.ok);
  return page;
}
const waiting = { error: 'SKR-2 still waits on SKR-1 (Backlog).', waiting: true }, secret = { error: 'A key.', secret: { message: 'x' } }, ok = { ok: true };
const json = JSON.stringify;

test('a task that waits asks first, and Start anyway sends the same again with your word for it', async () => {
  const page = load([waiting, ok], true);
  assert.equal(await page.go(), true);
  assert.equal(json(page.asked), json([['waiting', waiting.error]]));
  assert.equal(json(page.sent), json(['{"provider":"claude"}', '{"provider":"claude","startWaiting":true}']));
});

test('Cancel sends nothing more, and is no error', async () => {
  const page = load([waiting], false);
  assert.equal(await page.go(), false);
  assert.equal(json([page.sent.length, page.toasts.length]), '[1,0]');
});

test('a prompt with a key in it on a task that waits asks both, each once', async () => {
  const page = load([secret, waiting, ok], true);
  assert.equal(await page.go(), true);
  assert.equal(json(page.asked.map(a => a[0])), '["secret","waiting"]');
  assert.equal(page.sent[2], '{"provider":"claude","sendAnyway":true,"startWaiting":true}');
  const again = load([waiting, waiting], true);   // never in circles
  assert.equal(await again.go(), false);
  assert.equal(json([again.asked.length, again.toasts.length]), '[1,1]');
});

test("the same read-only line is on the cards and pages of the hub's tasks and of other computers' tasks", () => {
  const page = vm.createContext({ h: (what, props, text) => ({ what, props, text }) });
  vm.runInContext(piece('const waitsLine =', 'const taskCard =') + '\nglobalThis.line = waitsLine;', page);
  assert.equal(json(page.line({ waits: { text: 'Waits on SKR-041', attention: false } })), '{"what":"p.meta","props":null,"text":"Waits on SKR-041"}');
  assert.equal(page.line({ waits: { text: 'x', attention: true } }).what, 'p.meta.p-high');
  assert.ok(!page.line({}));
  assert.equal(app.split('waitsLine(t)').length - 1, 4);
});

test('another computer is told startWaiting only for a task it said waits, and only after a yes', async () => {
  const code = piece('    const waits = t.waits ||', "    return {\n      title: t.key, tab: 'tasks', back: 'tasks', parts: ['otherTasks'");
  const run = async (waits, yes, waitsIfReopened) => {
    const page = vm.createContext({ t: { key: 'SKR-2', waits, waitsIfReopened }, sent: [], said: [], startAnyway: async m => { page.said.push(m); return yes; }, change: (command, args) => () => page.sent.push([command, args]) });
    vm.runInContext(code + '\nglobalThis.launch = launch;', page);
    await page.launch('claude')({});
    return json([page.said, page.sent]);
  };
  assert.equal(await run(undefined, true), '[[],[["task.launch",{"provider":"claude"}]]]');
  assert.equal(await run({ text: 'Waits on SKR-1' }, true), '[["SKR-2 still waits on SKR-1."],[["task.launch",{"provider":"claude","startWaiting":true}]]]');
  assert.equal(await run(undefined, true, { text: 'Waits on SKR-1' }), '[["SKR-2 still waits on SKR-1."],[["task.launch",{"provider":"claude","startWaiting":true}]]]');   // a closed one: no line, but asked
  assert.equal(await run({ text: 'Waits on SKR-1' }, false), '[["SKR-2 still waits on SKR-1."],[]]');
});
