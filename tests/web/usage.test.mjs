// src/Web/usage.js: `node --test tests/web` (dotnet run --project tests runs it too).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Web/usage.js', import.meta.url), 'utf8');
function load() {
  const page = vm.createContext({});
  vm.runInContext(source + '\nglobalThis.it = { toolName, tokenText, percentText, meterLevel, meterValue, resetText, planGroups, tokenGroups, localDate, dayBars, modelShares, hasUsage };', page);
  return page.it;
}
const plain = x => JSON.parse(JSON.stringify(x));   // objects made in another context aren't deepEqual to this one's

test('token counts are short and in words', () => {
  const { tokenText } = load();
  assert.equal(tokenText(0), '0');
  assert.equal(tokenText(950), '950');
  assert.equal(tokenText(12345), '12.3K');
  assert.equal(tokenText(4500000), '4.5M');
  assert.equal(tokenText(2000000), '2M');
  assert.equal(tokenText(123456789), '123M');
  assert.equal(tokenText(1.2e9), '1.2B');
  assert.equal(tokenText(-5), '0');
  assert.equal(tokenText(undefined), '0');
});

test('a plan window says how much is used, and its meter warns from 70% and alarms from 90%', () => {
  const { percentText, meterLevel, meterValue } = load();
  assert.equal(percentText(72.4), '72%');
  assert.equal(percentText(0), '0%');
  assert.equal(percentText(0.3), '<1%');
  assert.equal(percentText(null), '0%');
  assert.equal(meterLevel(69.9), '');
  assert.equal(meterLevel(70), 'warn');
  assert.equal(meterLevel(89.9), 'warn');
  assert.equal(meterLevel(90), 'danger');
  assert.equal(meterValue(130), '100%');   // over the limit: the meter is full, the words say how far
  assert.equal(meterValue(-1), '0%');
  assert.equal(meterValue(42.5), '42.5%');
});

test('when a window starts again, from now', () => {
  const { resetText } = load(), now = Date.parse('2026-12-22T10:00:00Z'), at = min => new Date(now + min * 60000).toISOString();
  assert.equal(resetText(null, now), '');
  assert.equal(resetText(at(-5), now), 'Starts again now');
  assert.equal(resetText(at(0.5), now), 'Starts again in 1 min');
  assert.equal(resetText(at(45), now), 'Starts again in 45 min');
  assert.equal(resetText(at(120), now), 'Starts again in 2 h');
  assert.equal(resetText(at(200), now), 'Starts again in 3 h 20 min');
  assert.equal(resetText(at(1440), now), 'Starts again in 1 day');
  assert.equal(resetText(at(3 * 1440 + 125), now), 'Starts again in 3 days 2 h');
});

test('the plan and the tokens are grouped by tool, in the order sent; a tool with no tokens is left out', () => {
  const { planGroups, tokenGroups } = load();
  const plan = planGroups([
    { tool: 'claude', name: '5 hours', usedPercent: 40 }, { tool: 'codex', name: '5 hours', usedPercent: 10 }, { tool: 'claude', name: 'Weekly', usedPercent: 75 }]);
  assert.deepEqual(plain(plan.map(g => [g.name, g.windows.map(w => w.name)])), [['Claude', ['5 hours', 'Weekly']], ['Codex (ChatGPT)', ['5 hours']]]);
  const tokens = tokenGroups([
    { tool: 'claude', period: 'Today', tokens: 5 }, { tool: 'claude', period: 'All time', tokens: 50 },
    { tool: 'gemini', period: 'Today', tokens: 0 }, { tool: 'gemini', period: 'All time', tokens: 0 },
    { tool: 'copilot', period: 'Today', tokens: 0 }, { tool: 'copilot', period: 'All time', tokens: 7 }]);
  assert.deepEqual(plain(tokens.map(g => [g.name, g.periods.map(p => p.period + ' ' + p.tokens)])), [['Claude', ['Today 5', 'All time 50']], ['Copilot', ['Today 0', 'All time 7']]]);
  assert.deepEqual(plain(planGroups(null)), []);
  assert.deepEqual(plain(tokenGroups(undefined)), []);
});

test('a day is a local date, the busiest is the full bar, and only the first and last have a word under them', () => {
  const { dayBars, localDate } = load(), now = new Date(2026, 11, 22, 15);
  const d = localDate('2026-12-20');
  assert.equal([d.getFullYear(), d.getMonth(), d.getDate(), d.getHours()].join(), '2026,11,20,0');
  assert.ok(isNaN(localDate('nonsense')));
  const bars = dayBars([{ date: '2026-12-20', tokens: 50 }, { date: '2026-12-21', tokens: 200 }, { date: '2026-12-22', tokens: 0 }], now);
  assert.deepEqual(bars.map(b => b.value), ['25%', '100%', '0%']);
  assert.equal(bars[2].label, 'Today');
  assert.equal(bars[1].label, null);
  assert.ok(bars[0].label && bars[0].label !== 'Today');
  assert.equal(bars[1].text, bars[1].date.toLocaleDateString([], { day: 'numeric', month: 'short' }));
  assert.equal(dayBars([{ date: '2026-12-22', tokens: 0 }], now), null);   // nothing to draw
  assert.equal(dayBars([], now), null);
});

test('models are listed most first, with their share', () => {
  const { modelShares } = load();
  assert.deepEqual(plain(modelShares([{ model: 'a', tokens: 25 }, { model: 'b', tokens: 75 }, { model: 'c', tokens: 0 }])),
    [{ model: 'b', tokens: 75, share: 75 }, { model: 'a', tokens: 25, share: 25 }]);
  assert.deepEqual(plain(modelShares(null)), []);
});

test('a usage has something to show only when it is available and has numbers', () => {
  const { hasUsage } = load();
  assert.equal(hasUsage(null), false);
  assert.equal(hasUsage({ available: false, reason: "That PC hasn't sent its usage yet.", plan: [], tokens: [], daily: [], models: [] }), false);
  assert.equal(hasUsage({ available: true, plan: [], tokens: [{ tool: 'claude', period: 'Today', tokens: 0 }], daily: [{ date: '2026-12-22', tokens: 0 }], models: [] }), false);
  assert.equal(hasUsage({ available: true, plan: [{ tool: 'claude', name: 'Weekly', usedPercent: 0 }] }), true);
  assert.equal(hasUsage({ available: true, models: [{ model: 'x', tokens: 1 }] }), true);
});
