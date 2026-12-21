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
  o.seen([ids.at(-1)]);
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
