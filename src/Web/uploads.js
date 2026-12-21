'use strict';
// Getting files to the PC, without the page around it (app.js draws them; tests/web/uploads.test.mjs runs this in Node).
// Every upload ends: with an ID, or with an error to show. A browser never gives up on a connection that died without a
// word (the phone slept, changed network, or lost its VPN), so the clock here does, and tries again by itself first.
const uploadTimes = {
  check: 1000,      // how often to look
  stall: 20000,     // no byte went out for this long
  finish: 45000,    // everything went out, and no answer came
  convert: 20000,   // turning a HEIC photo into a JPEG
  pause: 1500,      // before another try; longer each time
  tries: 3
};

const later = ms => new Promise(done => setTimeout(done, ms));
const within = (ms, work, otherwise) => {
  let timer;
  return Promise.race([work, new Promise(done => timer = setTimeout(done, ms, otherwise))]).finally(() => clearTimeout(timer));
};

// One file at a time, in order. work must not throw: a file that failed never holds up the next one.
function uploadQueue(work) {
  const waiting = [];
  let busy = false;
  const next = async () => {
    if (busy || !waiting.length) return;
    busy = true;
    try { await work(waiting.shift()); } catch (e) { console.error(e); }
    busy = false;
    next();
  };
  return f => { waiting.push(f); next(); };
}

const isHeic = file => /\.(heic|heif)$/i.test(file.name) || /^image\/hei[cf]/.test(file.type);

// iPhones usually hand photos over as JPEG, but one picked under Files stays HEIC, which agents can't open. Safari can.
// The same file comes back when this browser can't open it either, or takes too long.
async function readable(file) {
  if (!isHeic(file)) return file;
  const convert = async () => {
    const photo = await createImageBitmap(file), scale = Math.min(1, 4032 / Math.max(photo.width, photo.height));
    const canvas = document.createElement('canvas');
    canvas.width = Math.round(photo.width * scale);
    canvas.height = Math.round(photo.height * scale);
    canvas.getContext('2d').drawImage(photo, 0, 0, canvas.width, canvas.height);
    photo.close();
    const jpeg = await new Promise(done => canvas.toBlob(done, 'image/jpeg', 0.92));
    return jpeg ? new File([jpeg], file.name.replace(/\.hei[cf]$/i, '') + '.jpg', { type: 'image/jpeg' }) : file;
  };
  return within(uploadTimes.convert, convert().catch(() => file), file);
}

// iOS clears a picked photo's temporary copy when it likes: then no retry can work.
const stillThere = file => within(5000, file.slice(0, 1).arrayBuffer().then(() => true, () => false), true);

const problem = (message, again, status) => Object.assign(new Error(message), { again, status });

// One try. XMLHttpRequest, because fetch can't say how far an upload is.
function sendOnce(f, url, show) {
  return new Promise((done, fail) => {
    const x = f.xhr = new XMLHttpRequest();
    let heard = Date.now(), looked = heard, sent = false;
    const clock = setInterval(() => {
      const now = Date.now();
      if (now - looked > uploadTimes.check * 5) heard = now;   // the page itself was asleep: the connection gets another chance
      looked = now;
      if (now - heard <= (sent ? uploadTimes.finish : uploadTimes.stall)) return;
      end(fail, problem(sent ? "SkreetOs didn't confirm it" : 'The connection stalled', true));
      x.abort();
    }, uploadTimes.check);
    const end = (how, value) => { clearInterval(clock); how(value); };

    x.open('POST', url);
    x.setRequestHeader('Content-Type', 'application/octet-stream');
    for (const [name, value] of Object.entries(f.headers || {})) x.setRequestHeader(name, value);   // the sign-in, on a hub
    x.responseType = 'json';
    x.upload.onprogress = e => {
      heard = Date.now();
      if (e.lengthComputable && e.loaded < e.total) show(Math.floor(e.loaded / e.total * 100) + '%');
    };
    x.upload.onload = () => { heard = Date.now(); sent = true; show('Finishing…'); };
    x.onload = () => {
      if (x.status === 200 && x.response?.id) end(done, x.response.id);
      else end(fail, problem(x.response?.error || 'The upload failed.', [408, 502, 503, 504].includes(x.status), x.status));
    };
    x.onerror = () => end(fail, problem('The connection dropped', true));
    x.onabort = () => end(fail, problem('Removed'));
    x.send(f.file);
  });
}

// The file's ID on the PC. f.removed (with f.xhr.abort()) ends it at any point.
async function sendFile(f, url, show) {
  for (let n = 1; ; n++) {
    try { return await sendOnce(f, url, show); }
    catch (e) {
      if (f.removed || !e.again) throw e;
      if (!await stillThere(f.file)) throw problem("This device can't read it any more. Remove it and add it again.");
      if (n >= uploadTimes.tries) throw e;
      show('Trying again…');
      await later(uploadTimes.pause * n);
      if (f.removed) throw e;
    }
  }
}
