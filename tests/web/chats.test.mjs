// src/Web/chats.js: `node --test tests/web` (dotnet run --project tests runs it too).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Web/chats.js', import.meta.url), 'utf8');
function load() {
  const page = vm.createContext({});
  vm.runInContext(source + '\nglobalThis.it = { names, orchestratorLine, pastLines, countText, earlierText, oneLine };', page);
  return page.it;
}
const plain = x => JSON.parse(JSON.stringify(x));   // objects made in another context aren't deepEqual to this one's

test("a task's key is found in any case, but not inside a longer key", () => {
  const { names } = load();
  assert.equal(names('How is skr-012 going?', 'SKR-012'), true);
  assert.equal(names('(SKR-012)', 'SKR-012'), true);
  assert.equal(names('SKR-0123', 'SKR-012'), false);
  assert.equal(names('XSKR-012', 'SKR-012'), false);
  assert.equal(names('', 'SKR-012'), false);
  assert.equal(names('SKR-012', ''), false);
});

test("this computer's chats: newest first, each opening its transcript, the open ones marked", () => {
  const { pastLines } = load();
  const own = [
    { id: 'a'.repeat(32), kind: 'agent', name: 'Claude', tool: 'Claude Code', preview: 'Old', activeUtc: '2026-12-20T10:00:00Z', agentId: null },
    { id: 'orchestrator', kind: 'orchestrator', name: 'Orchestrator', preview: 'About it', activeUtc: '2026-12-22T10:00:00Z', agentId: null, count: 2 },
    { id: 'agent-7', kind: 'agent', name: 'Codex', preview: 'Mid', activeUtc: '2026-12-21T10:00:00Z', agentId: 'x-1' }
  ];
  const lines = plain(pastLines({ id: 12 }, own, [], null));
  assert.deepEqual(lines.map(l => l.id), ['orchestrator', 'agent-7', 'a'.repeat(32)]);
  assert.deepEqual(lines.map(l => l.href), ['#past/12/orchestrator', '#past/12/agent-7', '#past/12/' + 'a'.repeat(32)]);
  assert.deepEqual(lines.map(l => l.open), [false, true, false]);
  assert.deepEqual(plain(pastLines({ id: 12 }, null, [], null)), []);   // not loaded yet
});

test("another computer's task: its chats from the state, and what its orchestrator said", () => {
  const { pastLines } = load();
  const uid = 'b'.repeat(32);
  const chats = [
    { uid: 'c'.repeat(32), taskUid: uid, name: 'Claude', tool: 'Claude Code', title: 'First   chat\nhere', lastActiveUtc: '2026-12-20T10:00:00Z', tone: null },
    { uid: 'd'.repeat(32), taskUid: uid, name: 'Codex', tool: 'Codex', title: 'Second', lastActiveUtc: '2026-12-21T10:00:00Z', tone: 'Working' },
    { uid: 'e'.repeat(32), taskUid: 'f'.repeat(32), name: 'Other', title: 'Another task', lastActiveUtc: '2026-12-22T10:00:00Z' }
  ];
  const said = [
    { role: 'user', text: 'How is SKR-012?', atUtc: '2026-12-19T09:00:00Z' },
    { role: 'orchestrator', text: 'In QA.', atUtc: '2026-12-19T09:01:00Z' }
  ];
  const lines = plain(pastLines({ uid, key: 'SKR-012' }, null, chats, said));
  assert.deepEqual(lines.map(l => l.href), ['#pchat/' + 'd'.repeat(32), '#pchat/' + 'c'.repeat(32), `#past/${uid}/orchestrator`]);
  assert.equal(lines[1].preview, 'First chat here');
  assert.deepEqual(lines.map(l => l.open), [true, false, undefined]);
  assert.equal(lines[2].count, 2);
  assert.equal(lines[2].preview, 'How is SKR-012?');   // the newest message that names it
  assert.equal(plain(pastLines({ uid, key: 'SKR-012' }, null, chats, [])).length, 2);   // it said nothing: no line
});

test('long previews end with an ellipsis; counts and cut-short chats in words', () => {
  const { oneLine, countText, earlierText } = load();
  const long = oneLine('word '.repeat(100));
  assert.equal(long.length <= 140, true);
  assert.equal(long.endsWith('…'), true);
  assert.equal(countText(1), '1 message');
  assert.equal(countText(12), '12 messages');
  assert.equal(countText(undefined), '');
  assert.equal(earlierText(0), '');
  assert.equal(earlierText(1), 'One earlier message isn’t shown.');
  assert.equal(earlierText(30), '30 earlier messages aren’t shown.');
});
