// src/Web/commands.js: `node --test tests/web` (dotnet run --project tests runs it too).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Web/commands.js', import.meta.url), 'utf8');
function load() {
  const page = vm.createContext({ crypto, setTimeout, console });
  vm.runInContext(source + '\nglobalThis.it = { orders, isUid, newId, commandState, controlProblem, isOpen, isBad, isTaken, commandNames };', page);
  return page.it;
}
const lost = () => Object.assign(new Error('offline'), { lost: true });
const order = (text = 'go on') => ({ target: 't', command: 'chat.send', args: { chat: 'c', text } });

test('ids are what the hub takes, and never the same', () => {
  const { newId, isUid } = load(), ids = new Set(Array.from({ length: 200 }, newId));
  assert.equal(ids.size, 200);
  for (const id of ids) assert.ok(isUid(id));
  assert.ok(!isUid('12') && !isUid(null));
});

test('a lost answer is asked for again with the same id', async () => {
  const ids = [], { send } = load().orders(async (path, body) => { ids.push(body.id); if (ids.length < 3) throw lost(); return { id: body.id }; }, 1);
  const r = await send(order());
  assert.equal(ids.length, 3);
  assert.deepEqual(new Set(ids), new Set([r.id]));
});

test('tapping Send again after no answer at all keeps the id, until the hub is known to have it', async () => {
  let reach = false;
  const ids = [], api = async (path, body) => { ids.push(body.id); if (!reach) throw lost(); return {}; };
  const o = load().orders(api, 1);
  await assert.rejects(o.send(order()), /never done twice/);
  reach = true;
  await o.send(order('something else'));
  await o.send(order());
  await o.send(order());
  assert.equal(new Set(ids.slice(0, 3)).size, 1);
  assert.notEqual(ids[3], ids[0]);
  assert.equal(ids[4], ids[0]);          // the same one again
  assert.notEqual(ids[5], ids[0]);       // it got through, so this is a new one
  reach = false;
  await assert.rejects(o.send(order()));
  assert.deepEqual([...o.seen(['other', ids.at(-1)])], [ids.at(-1)]);   // so the page can take it out of its box
  assert.equal(o.seen([ids.at(-1)]).length, 0);
  reach = true;
  const last = ids.at(-1);
  await o.send(order());
  assert.notEqual(ids.at(-1), last);
});

test('an answer that says no is not asked again', async () => {
  let asked = 0;
  await assert.rejects(load().orders(async () => { asked++; throw Object.assign(new Error('no'), { secret: {} }); }, 1).send(order()), /no/);
  assert.equal(asked, 1);
});

test('every state says what happened and where', () => {
  const { commandState, isOpen, isBad, isTaken } = load(), say = (state, message, online) => commandState({ state, message, command: 'chat.send' }, 'Desk', online, '14:00');
  assert.match(say('Waiting', null, false), /Desk is offline.*until 14:00/);
  assert.match(say('Waiting', null, true), /On its way to Desk/);
  assert.match(say('Delivered'), /Desk has it/);
  assert.equal(say('Done', 'Sent'), 'Sent');
  assert.equal(say('Refused', 'That task moved.'), 'Refused: That task moved.');
  assert.equal(say('NotSent', 'The turn stopped.'), 'Not sent: The turn stopped.');
  assert.match(say('Expired'), /^Too late/);
  assert.match(say('Unknown', 'Check there.'), /Not known.*Check there/);
  for (const state of ['Waiting', 'Delivered', 'Done', 'Refused', 'NotSent', 'Expired', 'Unknown']) assert.notEqual(isTaken({ state }), isBad({ state }));
  assert.ok(isOpen({ state: 'Delivered' }) && !isOpen({ state: 'Done' }) && !isBad({ state: 'Cancelled' }));
});

test('says where to allow it, or what to update', () => {
  const { controlProblem } = load();
  assert.equal(controlProblem({ control: 'on' }, 'Desk'), null);
  assert.match(controlProblem({ control: 'off' }, 'Desk'), /Allow control from my phone/);
  assert.match(controlProblem({}, 'Desk'), /Allow control/);
  assert.match(controlProblem({ control: 'update' }, 'Desk'), /too old.*Update it there/);
});

// Two pieces of app.js, with just enough page around them.
const app = readFileSync(new URL('../../src/Web/app.js', import.meta.url), 'utf8').replace(/\r/g, '');
const piece = (from, to) => app.slice(app.indexOf(from), app.indexOf(to));

test('a second tap while a message is on its way sends nothing, also when the page was drawn again', async () => {
  let submit, answer, went = 0;
  const send = { disabled: false };
  const page = vm.createContext({
    composer: { addEventListener: (_, f) => submit = f }, $: () => send, attached: {}, drafts: { a: 'hello' }, sending: new Set(), box: { value: 'hello' }, grow() {}, filesReady: () => true, forgetFiles() {},
    view: { draft: 'a', composer: { send: () => { went++; return new Promise(done => answer = done); } } }
  });
  vm.runInContext(piece("composer.addEventListener('submit'", '// ---------------- photos'), page);
  const e = { preventDefault() {} }, first = submit(e);
  send.disabled = false;   // what a live update used to do
  await submit(e);
  assert.equal(went, 1);
  answer(true);
  await first;
  assert.equal(page.box.value, '');
  page.box.value = 'hello';
  submit(e);
  assert.equal(went, 2);   // the same words again are a new message
});
test('drawing the page keeps Send off while a message is on its way', () => assert.match(piece('composer.hidden = !next.composer', '// A live update waits'), /disabled = [^;]*sending\.has\(view\.draft\)/));

test('a message whose answers got lost leaves its box once the hub shows it, unless it was changed or not done', () => {
  const load = (text, state = 'Done', from = 'a') => {
    const page = vm.createContext({ unsure: { x: { from, text: 'hello', files: ['f'] } }, written: {}, attached: { [from]: [{ id: 'f' }] }, drafts: { [from]: from === 'new' ? { prompt: text } : text }, view: { draft: 'a' }, box: { value: text },
      grow() {}, forgetFiles() {}, nameOf: () => 'Desk', computer: () => null, time: () => '', hide: id => page.hid = id, uploadAgain: f => page.again = f.length, toast: t => page.said = t });
    vm.runInContext(source + piece('function gotThrough', '// One thing that was asked for'), page);
    page.gotThrough({ id: 'x', state, message: 'Closed.' });
    page.gotThrough({ id: 'other', state });
    return page;
  };
  const same = load('hello'), changed = load('hello and more');
  assert.equal(same.box.value, '');
  assert.match(same.said, /did get through/);
  assert.equal(changed.box.value, 'hello and more');
  assert.match(changed.said, /first message did get through/);
  assert.ok(same.written.x);

  const refused = load('hello', 'Refused'), other = load('hello and more', 'NotSent'), form = load('hello', 'Refused', 'new');
  assert.equal(refused.said, 'Refused: Closed.');
  assert.deepEqual([refused.box.value, refused.drafts.a, refused.hid, refused.again], ['hello', 'hello', 'x', 1]);
  assert.equal(other.hid, undefined);   // its card has the text
  assert.ok(other.written.x);
  assert.equal(form.drafts.new.prompt, 'hello');
  assert.equal(load('hello', 'Unknown').hid, undefined);
});

// Makes elements that only remember what they were given.
const h = (tag, props, ...kids) => ({ tag, ...props, dataset: {}, kids, setAttribute() {} });
const all = (e, tag) => [e].flat(9).flatMap(x => !x || !x.kids ? [] : [...x.tag === tag || x.tag.startsWith(tag + '.') ? [x] : [], ...all(x.kids, tag)]);

test('only the first answer to a request counts, also when its buttons are drawn again', async () => {
  let done, asked = 0;
  const page = vm.createContext({ h, state: { commands: [] }, inline: x => x, usable: () => true, redraw() {}, button: (cls, label, run) => h('button', { run }, label), confirmButton() {},
    order: () => { asked++; return new Promise(r => done = r); } });
  vm.runInContext(source + piece('const answers = {}', "// A computer's orchestrator chat."), page);
  const draw = () => all(page.copiedApproval({ id: 'p', risk: 'Low', canStop: true }), 'button');
  const first = draw()[0].run({}), again = draw();
  assert.deepEqual(again.map(b => b.disabled), [true, true, true]);
  await again[1].run({});
  assert.equal(asked, 1);
  page.state.commands = [{ id: 'c', state: 'Done' }];
  done({ id: 'c' });
  await first;
  assert.ok(draw()[0].disabled);        // until the live update takes the request away
  page.state.commands = [{ id: 'c', state: 'Refused' }];
  assert.ok(!draw()[0].disabled);
  const second = draw()[0].run({});
  done(false);
  await second;
  assert.ok(!draw()[0].disabled);       // it wasn't done, so you can answer again
});

const worktreePiece = piece('function worktreeBox(d)', 'const newDraft = ');

test('the worktree box follows the folder, until you pick', async () => {
  const folders = { '/git': { can: true, problem: null }, '/git2': { can: true, problem: null }, '/plain': { can: false, problem: 'Not a git repository.' } }, asked = [];
  const page = vm.createContext({ h, setTimeout, clearTimeout, api: async path => { const f = decodeURIComponent(path.split('folder=')[1]); asked.push(f); if (!folders[f]) throw new Error('offline'); return folders[f]; } });
  vm.runInContext(worktreePiece + 'globalThis.box = worktreeBox;', page);
  const settle = () => new Promise(r => setTimeout(r, 30));
  const d = { folder: '/git', worktree: null }, box = page.box(d), tick = all(box.nodes, 'input')[0], why = box.nodes[1];
  const go = async folder => { d.folder = folder; box.look(); await settle(); };
  assert.equal(box.wanted(), null);   // not known yet: SkreetOs looks itself
  await settle();
  assert.deepEqual([tick.checked, tick.disabled, why.hidden, box.wanted()], [true, false, true, true]);
  await go('/plain');
  assert.deepEqual([tick.checked, tick.disabled, why.hidden, why.textContent, box.wanted()], [false, true, false, 'Not a git repository.', false]);
  await go('/git');
  assert.deepEqual([tick.checked, tick.disabled, d.worktree], [true, false, null]);
  tick.onchange({ target: { checked: false } });
  await go('/git2');
  assert.deepEqual([tick.checked, box.wanted()], [false, false]);
  await go('/plain');
  await go('/git');
  assert.deepEqual([tick.checked, box.wanted()], [false, false]);   // also after a folder that can't have one
  await go('/unreachable');
  assert.deepEqual([tick.disabled, box.wanted()], [false, false]);
  // An answer for a folder you've left doesn't count, and typing asks once.
  asked.length = 0;
  d.folder = '/pla'; box.look(10);
  d.folder = '/plain'; box.look(10);
  await settle();
  assert.deepEqual(asked, ['/plain']);
  assert.equal(tick.disabled, true);
});

test('a new task that failed leaves a button that works, also when the form was drawn again', async () => {
  let done, drawn = 0;
  const page = vm.createContext({ h, state: { options: { folders: [], providers: [] }, computers: [] }, drafts: { new: { prompt: 'x', folder: 'f', provider: 'p', draft: 'd' } }, attached: {}, others: () => [], folderName: x => x, newFrom: 'tasks',
    button: () => null, pointer: () => false, filesReady: () => true, sending: new Set(), view: { name: 'new', key: 'new/' }, draw: () => drawn++, act: () => new Promise(r => done = r), api: async () => ({ can: true }), setTimeout, clearTimeout });
  vm.runInContext(worktreePiece + 'globalThis.views = {' + piece("  new() {", '  agents() {') + '}', page);
  const form = () => { const f = all(page.views.new('').nodes.map(n => ({ ...n, kids: [n.kids] })), 'form')[0]; return f; };
  const button = f => all(f, 'button').at(-1), old = { isConnected: false };
  const sent = form().onsubmit({ preventDefault() {}, target: { querySelector: () => old } });
  assert.ok(button(form()).disabled);
  done(false);
  await sent;
  assert.equal(drawn, 1);
  assert.ok(!button(form()).disabled);
});
