'use strict';
// The Usage tab's numbers in words, without the page around it (app.js draws it; tests/web/usage.test.mjs runs this in Node).
// A usage is what GET /api/usage sends, and what each PC sends the hub through sync (docs/SYNC.md 20):
// { available, reason, updated, plan: [{tool, name, usedPercent, resetsAt}], tokens: [{tool, period, tokens}], daily: [{date, tokens}], models: [{model, tokens}] }

const usageTools = { claude: 'Claude', codex: 'Codex (ChatGPT)', opencode: 'OpenCode' };
const toolName = id => usageTools[id] || (id ? id[0].toUpperCase() + id.slice(1) : 'Other');

// 950, 12.3K, 4.5M, 1.2B: always in words, a meter or bar only shows it.
function tokenText(n) {
  n = Math.max(0, Number(n) || 0);
  const at = [[1e9, 'B'], [1e6, 'M'], [1e3, 'K']].find(([d]) => n >= d);
  if (!at) return String(Math.round(n));
  const v = n / at[0];
  return (v >= 100 ? Math.round(v) : +v.toFixed(1)) + at[1];
}

// A plan window: how much is used, and how its meter looks (.meter-fill.warn from 70%, .danger from 90%; style.css).
const percentText = p => (p > 0 && p < 1 ? '<1' : String(Math.round(Math.min(Math.max(p || 0, 0), 999)))) + '%';
const meterLevel = p => p >= 90 ? 'danger' : p >= 70 ? 'warn' : '';
const meterValue = p => Math.min(Math.max(p || 0, 0), 100) + '%';

// When a plan window starts again, from now.
function resetText(at, now = Date.now()) {
  if (!at) return '';
  const min = Math.ceil((new Date(at) - now) / 60000);
  if (!(min > 0)) return 'Starts again now';
  const d = Math.floor(min / 1440), hr = Math.floor(min % 1440 / 60), m = min % 60;
  return 'Starts again in ' + (d ? d + (d === 1 ? ' day' : ' days') + (hr ? ' ' + hr + ' h' : '') : hr ? hr + ' h' + (m ? ' ' + m + ' min' : '') : m + ' min');
}

// The plan by tool, in the order the PC sent it.
function planGroups(plan) {
  const out = [];
  for (const w of plan || []) {
    let g = out.find(x => x.tool === w.tool);
    if (!g) out.push(g = { tool: w.tool, name: toolName(w.tool), windows: [] });
    g.windows.push(w);
  }
  return out;
}

// Tokens by tool, each with its periods in the order sent ("Today", "7 days", "30 days", "All time"). A tool with none at all is left out.
function tokenGroups(tokens) {
  const out = [];
  for (const t of tokens || []) {
    let g = out.find(x => x.tool === t.tool);
    if (!g) out.push(g = { tool: t.tool, name: toolName(t.tool), periods: [] });
    g.periods.push({ period: t.period, tokens: t.tokens });
  }
  return out.filter(g => g.periods.some(p => p.tokens > 0));
}

// "2026-03-15" is a date on the PC, so it's read as a local date here, not as midnight UTC.
function localDate(s) {
  const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(s || '');
  return m ? new Date(+m[1], m[2] - 1, +m[3]) : new Date(NaN);
}
const dayText = (d, now = new Date()) => d.toDateString() === now.toDateString() ? 'Today' : d.toLocaleDateString([], { day: 'numeric', month: 'short' });

// One bar per day, oldest first: its height as a share of the busiest day, and a word under the first and the last.
// null when none of the days has any tokens, so there's nothing to draw.
function dayBars(daily, now = new Date()) {
  const days = daily || [], most = Math.max(0, ...days.map(d => d.tokens || 0));
  if (!most) return null;
  return days.map((d, i) => {
    const date = localDate(d.date);
    return { date, tokens: d.tokens || 0, value: +((d.tokens || 0) / most * 100).toFixed(1) + '%', text: dayText(date, now),
             label: i === 0 || i === days.length - 1 ? dayText(date, now) : null };
  });
}

// Models with their share of the listed models' tokens, most first.
function modelShares(models) {
  const list = (models || []).filter(m => m.tokens > 0), sum = list.reduce((s, m) => s + m.tokens, 0);
  return list.sort((a, b) => b.tokens - a.tokens).map(m => ({ model: m.model, tokens: m.tokens, share: Math.round(m.tokens / sum * 100) }));
}

// Whether a usage has anything to draw.
const hasUsage = u => !!u && u.available !== false && ((u.plan || []).length > 0 || tokenGroups(u.tokens).length > 0 || !!dayBars(u.daily) || modelShares(u.models).length > 0);
