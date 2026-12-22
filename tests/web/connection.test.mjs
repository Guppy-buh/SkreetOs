// src/Web/connection.js with a pretend browser storage: `node --test tests/web` (dotnet run --project tests runs it too).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Web/connection.js', import.meta.url), 'utf8');

// Enough of IndexedDB for one value. kept: what's in it, shared by "tabs".
function storage(kept) {
  return {
    open() {
      const open = { result: {
        createObjectStore() {}, close() {},
        transaction() {
          const t = { objectStore: () => ({
            get: k => ({ result: kept.get(k) }), put: (v, k) => ({ result: kept.set(k, v) && k }), delete: k => ({ result: void kept.delete(k) })
          }) };
          setTimeout(() => t.oncomplete());
          return t;
        }
      } };
      setTimeout(() => open.onsuccess());
      return open;
    }
  };
}
function load(kept = new Map(), more = {}) {
  const page = vm.createContext({ indexedDB: storage(kept), navigator: {}, setTimeout, AbortController, TextDecoder, console: { warn() {} }, ...more });
  vm.runInContext(source + '\nglobalThis.it = { signIn, eventReader, listen, linkStatus };', page);
  return page.it;
}
const headers = s => ({ ...s.headers() });

test('the token is kept for the next visit and sent in a header', async () => {
  const kept = new Map(), first = load(kept).signIn;
  await first.load();
  assert.deepEqual(headers(first), {});
  await first.keep('abc');
  assert.deepEqual(headers(first), { Authorization: 'Bearer abc' });
  const next = load(kept).signIn;
  await next.load();
  assert.deepEqual(headers(next), { Authorization: 'Bearer abc' });
});

test('without storage it lasts as long as the page', async () => {
  const s = load(new Map(), { indexedDB: { open() { throw new Error('no'); } } }).signIn;
  await s.load();
  await s.keep('abc');
  await s.load();
  assert.equal(s.token, 'abc');
});

test('only the token that was refused is forgotten', async () => {
  const kept = new Map(), a = load(kept).signIn, b = load(kept).signIn;
  await a.keep('old');
  await b.load();
  await a.keep('new');
  await b.forget('old');            // the other tab only finds out now
  assert.equal(kept.get('token'), 'new');
  await b.load();
  assert.equal(b.token, 'new');
  await a.forget('old');
  assert.equal(a.token, 'new');
  await a.forget('new');
  assert.equal(kept.size, 0);
});

test('events survive being cut anywhere', () => {
  const { eventReader } = load(), text = 'retry: 2000\n\nevent: tasks\ndata: [{"a":"é"}]\n\nevent: ping\ndata: {}\n\n';
  for (let size = 1; size < text.length; size++) {
    const got = [], read = eventReader((name, data) => got.push([name, data]));
    for (let i = 0; i < text.length; i += size) read(text.slice(i, i + size));
    assert.deepEqual(got, [['tasks', '[{"a":"é"}]'], ['ping', '{}']], 'in pieces of ' + size);
  }
});

const body = (...parts) => new ReadableStream({ start(c) { for (const p of parts) c.enqueue(new TextEncoder().encode(p)); c.close(); } });

test('a stream tells, and says once that it ended', async () => {
  let asked;
  const { listen } = load(new Map(), { fetch: async (url, o) => { asked = [url, { ...o.headers }]; return { ok: true, body: body('event: a\nda', 'ta: 1\n\n') }; } });
  const got = [];
  await new Promise(done => listen('/api/v2/events', { Authorization: 'Bearer x' }, (n, d) => got.push(n + d), done));
  assert.deepEqual(got, ['a1']);
  assert.deepEqual(asked, ['/api/v2/events', { Authorization: 'Bearer x' }]);
});

test('a refused or broken stream ends, a closed one is silent', async () => {
  for (const fetch of [async () => ({ ok: false, status: 401 }), async () => { throw new Error('offline'); }])
    await new Promise(done => load(new Map(), { fetch }).listen('/', {}, () => assert.fail(), done));
  let ended = false;
  load(new Map(), { fetch: (_, o) => new Promise((_, fail) => o.signal.addEventListener('abort', () => fail(new Error('aborted')))) }).listen('/', {}, () => {}, () => ended = true).close();
  await new Promise(r => setTimeout(r, 20));
  assert.equal(ended, false);
});

test('a stream says why it ended: an answer with an error, or no answer', async () => {
  const why = async fetch => new Promise(done => load(new Map(), { fetch }).listen('/', {}, () => {}, done));
  assert.equal(await why(async () => ({ ok: false, status: 503 })), 'error');
  assert.equal(await why(async () => { throw new Error('offline'); }), 'lost');
  assert.equal(await why(async () => ({ ok: true, body: body('event: a\ndata: 1\n\n') })), 'lost');   // the server hung up
});

// The bar under the header: connected, connecting, offline, and back again.
test('the connection bar says what is going on, and what to check', () => {
  const { linkStatus } = load();
  assert.equal(linkStatus({ state: 'connected' }), null);
  assert.equal(linkStatus({ state: 'back' }).tone, 'good');
  const first = linkStatus({ state: 'offline', tries: 1, retryIn: 1000 });
  assert.equal(first.tone, 'connecting');
  assert.equal(first.retry, false);
  assert.equal(linkStatus({ state: 'connecting', tries: 5 }).tone, 'connecting');
  const down = linkStatus({ state: 'offline', tries: 3, retryIn: 7200 });
  assert.equal(down.tone, 'offline');
  assert.equal(down.retry, true);
  assert.match(down.text, /asleep/);
  assert.match(down.text, /Tailscale/);
  assert.match(down.text, /Trying again in 8 s\./);
  assert.match(linkStatus({ state: 'offline', tries: 3, retryIn: 0, why: 'error' }).text, /answered with an error\. Trying again in 1 s\./);
  const phone = linkStatus({ state: 'offline', online: false, tries: 9 });
  assert.match(phone.text, /This phone is offline/);
  assert.equal(phone.retry, false);
});

// loadCopy of app.js: the messages of another computer's chat.
test('messages that could not be loaded are asked for again, but not all the time', async () => {
  const app = readFileSync(new URL('../../src/Web/app.js', import.meta.url), 'utf8');
  const part = app.slice(app.indexOf('const copyRetry'), app.indexOf('async function loadEarlier'));
  let now = 1000, fail = true, asked = 0;
  const later = [];
  const page = vm.createContext({
    Date: { now: () => now }, setTimeout: f => later.push(f), encodeURIComponent, view: { name: 'pchat' }, redraws: 0, redraw() { page.redraws++; },
    api: async () => { asked++; if (fail) throw new Error('Offline'); return { first: 0, earlier: false, messages: [{ text: 'a' }] }; }
  });
  vm.runInContext('let copy = { uid: "u" };\n' + part + '\nglobalThis.it = { loadCopy, copyDue, copy: () => copy };', page);
  const c = { uid: 'u', rev: 'abc.1' };
  assert.equal(page.it.copyDue(c), true);
  await page.it.loadCopy(c);
  assert.equal(page.it.copy().problem, 'Offline');
  assert.equal(page.it.copyDue(c), false);
  now += 6000;
  later.shift()();
  assert.equal(page.redraws, 2);
  assert.equal(page.it.copyDue(c), true);
  fail = false;
  await page.it.loadCopy(c);
  assert.equal(page.it.copyDue(c), false);
  assert.equal(page.it.copy().problem, null);
  assert.equal(page.it.copy().messages.length, 1);
  assert.equal(asked, 2);
  assert.equal(page.it.copyDue({ uid: 'u', rev: 'abc.2' }), true);
});
