'use strict';
// How the page signs in and hears what's new, without the page around it (app.js uses it; tests/web/connection.test.mjs runs this in Node).

// A hub's page keeps its token here, in this browser's storage for this one address and port, and sends it in a header. Nothing goes into a
// cookie: cookies don't look at the port, so the Personal and the Work hub on one machine would get each other's (docs/SYNC.md 6). SkreetOs
// on a Windows PC still uses a cookie, never hands the page a token, and then all of this stays empty.
const signIn = (() => {
  let token = null;
  const store = (mode, work) => new Promise((done, fail) => {
    const open = indexedDB.open('skreetos', 1);
    open.onupgradeneeded = () => open.result.createObjectStore('signin');
    open.onerror = () => fail(open.error);
    open.onsuccess = () => {
      const db = open.result;
      try {
        const t = db.transaction('signin', mode), r = work(t.objectStore('signin'));
        t.oncomplete = () => { db.close(); done(r.result); };
        t.onabort = t.onerror = () => { db.close(); fail(t.error); };
      } catch (e) { db.close(); fail(e); }
    };
  });
  return {
    // Before each connection: another tab may have paired meanwhile. Private windows can lack storage, and then it lasts as long as the page.
    async load() { try { token = await store('readonly', s => s.get('token')) || token; } catch {} },
    async keep(fresh) {
      token = fresh;
      try { await store('readwrite', s => s.put(fresh, 'token')); } catch {}
      try { await navigator.storage?.persist?.(); } catch {}
    },
    // Only the one that was refused: another tab may have a newer one.
    async forget(refused) {
      if (!refused || token !== refused) return;
      token = null;
      try { if (await store('readonly', s => s.get('token')) === refused) await store('readwrite', s => s.delete('token')); } catch {}
    },
    get token() { return token; },
    headers: () => token ? { Authorization: 'Bearer ' + token } : {}
  };
})();

// Splits a stream of server-sent events into (name, data), however the network cut it up.
function eventReader(tell) {
  let rest = '', name = '', data = [];
  return text => {
    const lines = (rest + text).split('\n');
    rest = lines.pop();
    for (const l of lines) {
      if (l === '') { if (data.length) tell(name || 'message', data.join('\n')); name = ''; data = []; }
      else if (l.startsWith('event: ')) name = l.slice(7);
      else if (l.startsWith('data: ')) data.push(l.slice(6));
    }
  };
}

// Live updates over fetch, because EventSource can't send a header. ended: once, whichever way it stops, but not after close(),
// with 'error' when SkreetOs answered but refused the stream, else 'lost'.
function listen(url, headers, tell, ended) {
  const stop = new AbortController();
  let why = 'lost';
  (async () => {
    try {
      const r = await fetch(url, { headers, signal: stop.signal, cache: 'no-store' });
      if (!r.ok) { why = 'error'; return; }
      const read = eventReader(tell), reader = r.body.getReader(), text = new TextDecoder();
      for (let part; !(part = await reader.read()).done && !stop.signal.aborted;) read(text.decode(part.value, { stream: true }));
    } catch (e) { if (!stop.signal.aborted) console.warn(e); }
    finally { if (!stop.signal.aborted) { stop.abort(); ended(why); } }
  })();
  return { close: () => stop.abort() };
}

// What the bar under the header says about the connection to SkreetOs (the hub, or SkreetOs for Linux), or null for no bar.
// state: 'connected', 'back' (connected again a moment ago), 'connecting' or 'offline'. online: what the browser thinks
// (navigator.onLine). tries: failed tries in a row. retryIn: ms until the next one. why: 'lost' (no answer) or 'error' (it answered, with an error).
// Never says more than that: no address, header or token.
function linkStatus({ state, online = true, tries = 0, retryIn = 0, why = 'lost' }) {
  if (state === 'connected') return null;
  if (state === 'back') return { tone: 'good', text: 'Connected to SkreetOs again.', retry: false };
  if (online === false) return { tone: 'offline', text: 'This phone is offline. SkreetOs reconnects when the network is back.', retry: false };
  if (state === 'connecting' || tries < 2) return { tone: 'connecting', text: 'Reconnecting to SkreetOs…', retry: false };
  const s = Math.max(1, Math.ceil(retryIn / 1000)), next = ` Trying again in ${s} s.`;
  return why === 'error'
    ? { tone: 'offline', text: 'SkreetOs answered with an error.' + next, retry: true }
    : { tone: 'offline', text: "Can't reach SkreetOs. The hub may be asleep or switched off, or Tailscale may be off on this phone." + next, retry: true };
}
