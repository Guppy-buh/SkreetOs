// src/Web/uploads.js with a pretend XMLHttpRequest: `node --test tests/web` (dotnet run --project tests runs it too).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Web/uploads.js', import.meta.url), 'utf8');

// script: what each try does, in order; the last one repeats.
function load(...script) {
  const tries = [];
  class XMLHttpRequest {
    upload = {}; status = 0; response = null;
    open(method, url) { this.url = url; }
    setRequestHeader() {}
    abort() { this.aborted = true; this.onabort?.(); }
    send(file) { tries.push(this); this.file = file; setTimeout(() => script[Math.min(tries.length, script.length) - 1](this), 1); }
  }
  const page = vm.createContext({ XMLHttpRequest, File, setTimeout, clearTimeout, setInterval, clearInterval, console });
  vm.runInContext(source + '\nObject.assign(uploadTimes, { check: 10, stall: 60, finish: 90, convert: 50, pause: 5 });\n' +
    'globalThis.it = { sendFile, uploadQueue, readable, uploadTimes };', page);
  return { ...page.it, page, tries };
}
const progress = (x, loaded) => x.upload.onprogress({ lengthComputable: true, loaded, total: 100 });
const works = x => { progress(x, 50); x.upload.onload(); x.status = 200; x.response = { id: 'abc' }; x.onload(); };
const stalls = x => progress(x, 39);                            // and then nothing, ever
const unanswered = x => { progress(x, 60); x.upload.onload(); }; // all sent, no answer
const drops = x => x.onerror();
const refuses = (status, error) => x => { x.status = status; x.response = { error }; x.onload(); };
const photo = (name = 'a.jpg', type = 'image/jpeg') => ({ file: new File(['x'], name, { type }) });

test('a good upload ends with its ID', async () => {
  const { sendFile, tries } = load(works), shown = [];
  assert.equal(await sendFile(photo(), '/u', t => shown.push(t)), 'abc');
  assert.deepEqual(shown, ['50%', 'Finishing…']);
  assert.equal(tries.length, 1);
});

for (const [name, dead, says] of [['stuck at a percentage', stalls, /stalled/], ['never answered', unanswered, /didn't confirm/], ['dropped', drops, /dropped/]]) {
  test(`an upload that is ${name} is tried again, and works`, async () => {
    const { sendFile, tries } = load(dead, works);
    assert.equal(await sendFile(photo(), '/u', () => {}), 'abc');
    assert.equal(tries.length, 2);
  });
  test(`an upload that keeps being ${name} ends with an error`, async () => {
    const { sendFile, tries } = load(dead);
    await assert.rejects(sendFile(photo(), '/u', () => {}), says);
    assert.equal(tries.length, 3);
  });
}

test('a slow upload that still moves is left alone', async () => {
  const { sendFile, tries } = load(async x => { for (let i = 1; i < 8; i++) { progress(x, i * 10); await new Promise(r => setTimeout(r, 25)); } works(x); });
  assert.equal(await sendFile(photo(), '/u', () => {}), 'abc');
  assert.equal(tries.length, 1);
});

test("SkreetOs's reason is shown, without trying again", async () => {
  const { sendFile, tries } = load(refuses(404, "That agent isn't open in SkreetOs any more."));
  await assert.rejects(sendFile(photo(), '/u', () => {}), /isn't open/);
  assert.equal(tries.length, 1);
});

test('busy is tried again', async () => {
  const { sendFile } = load(refuses(503, 'Other files'), works);
  assert.equal(await sendFile(photo(), '/u', () => {}), 'abc');
});

test('a photo the phone has cleared says so', async () => {
  const { sendFile, tries } = load(drops);
  const f = { file: { slice: () => ({ arrayBuffer: () => Promise.reject(new Error('NotFoundError')) }) } };
  await assert.rejects(sendFile(f, '/u', () => {}), /add it again/);
  assert.equal(tries.length, 1);
});

test('removing one ends it at once', async () => {
  const { sendFile, tries } = load(stalls), f = photo();
  const ends = assert.rejects(sendFile(f, '/u', () => {}), /Removed/);
  setTimeout(() => { f.removed = true; f.xhr.abort(); }, 10);
  await ends;
  assert.equal(tries.length, 1);
});

test('a failed file never holds up the next', async () => {
  const { sendFile, uploadQueue } = load(stalls, stalls, stalls, works), ended = [];
  await new Promise(done => {
    const add = uploadQueue(async name => {
      try { ended.push(name + ' ' + await sendFile(photo(name), '/u', () => {})); } catch { ended.push(name + ' failed'); }
      if (ended.length === 2) done();
    });
    add('one'); add('two');
  });
  assert.deepEqual(ended, ['one failed', 'two abc']);
});

test('a HEIC conversion that fails or never ends sends the photo as it is', async () => {
  const { readable, page } = load(works), { file } = photo('IMG_1.HEIC', 'image/heic');
  page.createImageBitmap = () => new Promise(() => {});
  assert.equal(await readable(file), file);
  page.createImageBitmap = () => Promise.reject(new Error('not supported'));
  assert.equal(await readable(file), file);
});

test('a HEIC photo becomes a JPEG where the browser can open it', async () => {
  const { readable, page } = load(works);
  page.createImageBitmap = async () => ({ width: 8064, height: 6048, close() {} });
  const canvas = { getContext: () => ({ drawImage() {} }), toBlob: (done, type) => done(new Blob(['jpeg'], { type })) };
  page.document = { createElement: () => canvas };
  const made = await readable(photo('IMG_1.HEIC', '').file);
  assert.deepEqual([made.name, made.type, canvas.width, canvas.height], ['IMG_1.jpg', 'image/jpeg', 4032, 3024]);
});
