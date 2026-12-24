'use strict';
// Files an agent names in its chat, without the page around it (app.js uses it; tests/web/files.test.mjs runs this in Node).
// The same shapes as src/FileRefs.cs. What's found only looks like a file: it becomes a link once SkreetOs says it can be shown (fileBook).

const fileName = '\\p{L}\\p{N}_@+~$\\-';   // plus . [ ] inside a name
const fileLine = '(?::(\\d+)(?::\\d+)?(?:-\\d+)?|#L(\\d+)(?:C\\d+)?(?:-L?\\d+(?:C\\d+)?)?|(?<!\\s)\\((\\d+)(?:,\\s?\\d+)?\\))';   // not 'New folder (2)'
const wholeFile = new RegExp('^(.+?)' + fileLine + '?$', 'u');
// Every repeat has a limit, so odd text can't make it slow.
const proseFile = new RegExp(`(?<![${fileName}.:\\\\/])(?!\\[)((?:[A-Za-z]:(?=[\\\\/]))?[\\\\/]?(?:[${fileName}.\\[\\]]{1,120}[\\\\/]){0,24}[${fileName}.\\[\\]]{0,120}\\.[A-Za-z][A-Za-z0-9]{0,9})${fileLine}?(?!\\.*[${fileName}\\\\/])`, 'gu');
const lineOf = m => { const n = +(m[2] || m[3] || m[4] || 0); return n < 1e9 ? n : 0; };

// The whole text is one file: what's in backticks, or a link's target. Spaces are fine here. { path, line } or null.
function fileRef(text) {
  const t = (text || '').trim();
  if (!t || t.length > 400 || /[\n\r\0*?"<>|]|:\/\/|^\/\/|^\\\\|^-|[\uD800-\uDFFF]/u.test(t)) return null;
  const m = wholeFile.exec(t);
  return m && (lineOf(m) || /[\/\\.]/.test(m[1]) || /^(Makefile|Dockerfile|LICENSE|README|CHANGELOG)$/.test(m[1])) ? { path: m[1], line: lineOf(m) } : null;
}

// Files named in plain text. Only with a folder or a line number: "Node.js" and "e.g." are just words. [{ at, length, path, line }]
const fileRefs = text => [...(text || '').matchAll(proseFile)].map(m => ({ at: m.index, length: m[0].length, path: m[1], line: lineOf(m) })).filter(f => f.line || /[\/\\]/.test(f.path));

// A link's target, [name](here): percent codes are read, as in an address. null: it isn't a file.
function linkedFile(target) {
  let t = target.trim().replace(/^<(.*)>$/, '$1');
  try { t = decodeURIComponent(t); } catch {}
  return /^(?!file:)[a-z][a-z0-9+.-]+:(?!\d)/i.test(t) ? null : fileRef(t);
}

// Which files of one chat can be shown. ask(paths): the ones that can, from SkreetOs. changed: there are new ones to link.
// One that can't is asked about again after half a minute: the agent may have written it meanwhile.
function fileBook(ask, changed, now = Date.now) {
  const found = new Set(), asked = new Map(), waiting = new Set();
  let busy = false;
  return {
    has(path) {
      if (found.has(path)) return true;
      if (!(now() - asked.get(path) < 30000)) waiting.add(path);
      return false;
    },
    async look() {
      if (busy) return;
      busy = true;
      let more = false;
      while (waiting.size) {
        const paths = [...waiting].slice(0, 200);
        for (const p of paths) { waiting.delete(p); asked.set(p, now()); }
        try { for (const p of (await ask(paths)).paths) { found.add(p); more = true; } } catch {}   // they stay plain text
      }
      busy = false;
      if (more) changed();
    }
  };
}

// The address of the page that shows a file, and back.
const fileHash = (chat, f) => `#file/${chat}/${f.line}/${encodeURIComponent(f.path)}`;
function fileAt(arg) {
  const [chat, line, ...path] = arg.split('/');
  try { return { chat, line: +line || 0, path: decodeURIComponent(path.join('/')) }; } catch { return { chat, line: 0, path: '' }; }
}
