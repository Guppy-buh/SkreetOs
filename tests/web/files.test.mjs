// src/Web/files.js: `node --test tests/web` (dotnet run --project tests runs it too).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const read = name => readFileSync(new URL('../../src/Web/' + name, import.meta.url), 'utf8');
const page = vm.createContext({});
vm.runInContext(read('files.js') + '\nglobalThis.it = { fileRef, fileRefs, linkedFile, fileBook, fileHash, fileAt };', page);
const { fileRef, fileRefs, linkedFile, fileBook, fileHash, fileAt } = page.it;
const plain = x => JSON.parse(JSON.stringify(x));   // objects made in another context aren't deepEqual to this one's

test('what is in backticks can be a file, with its line, on Windows and Linux', () => {
  for (const [text, path, line] of [['src\\Foo.cs:42', 'src\\Foo.cs', 42], ['src/Foo.cs:42:7', 'src/Foo.cs', 42], ['src/Foo.cs#L42-L50', 'src/Foo.cs', 42], ['Foo.cs(42,7)', 'Foo.cs', 42],
    ['C:\\My Files\\a b.txt:3', 'C:\\My Files\\a b.txt', 3], ['/home/me/my app/x.py', '/home/me/my app/x.py', 0], ['app.js', 'app.js', 0], ['a/New folder (2)', 'a/New folder (2)', 0], ['app/[id]/page.tsx', 'app/[id]/page.tsx', 0]])
    assert.deepEqual(plain(fileRef(text)), { path, line }, text);
  for (const no of [null, '', 'https://example.com/a.html', '\\\\server\\a.txt', '//server/a.txt', '--file=a.txt', 'a\nb.txt', 'src/*.cs', 'main', '\ud800.txt']) assert.equal(fileRef(no), null, no);
});

test('ordinary words, addresses and code are not files', () => {
  const found = text => fileRefs(text).map(f => f.path + '|' + f.line + '|' + text.substr(f.at, f.length)).join(' ');
  assert.equal(found('See src/Foo.cs:42.'), 'src/Foo.cs|42|src/Foo.cs:42');
  assert.equal(found('In src\\Web\\app.js, (/home/me/x.py)'), 'src\\Web\\app.js|0|src\\Web\\app.js /home/me/x.py|0|/home/me/x.py');
  assert.equal(found('Foo.cs(12,3): error'), 'Foo.cs|12|Foo.cs(12,3)');
  for (const no of ['Use Node.js, e.g. and/or 1.5/2 at 10:30.', 'https://example.com/a/b.html', '\\\\server\\share\\a.txt', 'System.IO.File and foo.bar()', '']) assert.equal(found(no), '', no);
});

test('odd text is read quickly', () => {
  const start = Date.now();
  for (const odd of ['a'.repeat(20000), 'a/'.repeat(10000), 'a['.repeat(10000), 'a.'.repeat(10000), '['.repeat(20000)]) fileRefs(odd);
  assert.ok(Date.now() - start < 3000);
});

test("a link's target can be a file, never a script or another address", () => {
  assert.deepEqual(plain(linkedFile('src/my%20file.cs#L4')), { path: 'src/my file.cs', line: 4 });
  assert.deepEqual(plain(linkedFile('<C:/a b/x.cs:9>')), { path: 'C:/a b/x.cs', line: 9 });
  assert.deepEqual(plain(linkedFile('Foo.cs:9')), { path: 'Foo.cs', line: 9 });
  for (const no of ['javascript:alert(1.5)', 'mailto:a@b.c', 'data:text/html,x.y', 'file:///etc/passwd', 'https://x.y/z.html']) assert.equal(linkedFile(no), null, no);
});

test('a page address holds any path', () => {
  for (const path of ['src/a b.cs', 'C:\\x\\ü#1%.txt', '/a/b?c.txt']) {
    const hash = fileHash('a-1', { path, line: 7 });
    assert.deepEqual(plain(fileAt(hash.slice('#file/'.length))), { chat: 'a-1', line: 7, path });
  }
  assert.equal(fileAt('a-1/x/%E0%A4%A').path, '');
});

test('only files SkreetOs can show are linked, and each is asked about once in a while', async () => {
  const asked = [];
  let now = 1000, changed = 0;
  const book = fileBook(async paths => { asked.push(plain(paths)); return { paths: paths.filter(p => p === 'a.cs') }; }, () => changed++, () => now);
  assert.equal(book.has('a.cs'), false); book.has('gone.cs'); book.has('a.cs');
  await book.look();
  assert.deepEqual(asked, [['a.cs', 'gone.cs']]);
  assert.equal(changed, 1);
  assert.equal(book.has('a.cs'), true); assert.equal(book.has('gone.cs'), false);
  await book.look();
  assert.equal(asked.length, 1);
  now += 31000;
  book.has('gone.cs');
  await book.look();
  assert.equal(asked.length, 2);
  assert.equal(changed, 1);
});

test('when asking fails, files stay text and the page goes on', async () => {
  const book = fileBook(async () => { throw new Error('gone'); }, () => assert.fail('nothing changed'));
  book.has('a.cs');
  await book.look();
  assert.equal(book.has('a.cs'), false);
});

test('a message links its files, and everything else in it stays as it was', () => {
  const app = read('app.js').replace(/\r\n/g, '\n'), code = app.slice(app.indexOf('function inline('), app.indexOf('function markdown('));
  const it = vm.createContext({ main: { scrollTop: 0 }, view: {}, place: null, h: (what, p, ...c) => `<${what}${p?.href ? ' ' + p.href : ''}>${c.flat().join('')}</>` });
  vm.runInContext(read('files.js') + code + '\nglobalThis.inline = inline;', it);
  const link = f => f.path.includes('Foo.cs') ? '#' + f.path + ':' + f.line : null, show = (t, l) => it.inline(t, l).join('');
  assert.equal(show('See `src/Foo.cs:4` and src/Foo.cs, not `x.cs`', link), 'See <a.file-link #src/Foo.cs:4><code>src/Foo.cs:4</></> and <a.file-link #src/Foo.cs:0>src/Foo.cs</>, not <code>x.cs</>');
  assert.equal(show('[`Foo`](src/Foo.cs#L2) **src/Foo.cs**', link), '<a.file-link #src/Foo.cs:2>Foo</> <strong><a.file-link #src/Foo.cs:0>src/Foo.cs</></>');
  for (const l of [link, undefined]) {
    assert.equal(show('[`a.cs`](src/a.cs)', l), '[<code>a.cs</>](src/a.cs)');
    assert.equal(show('arr[i](a, `b`) [x](**bold**)', l), 'arr[i](a, <code>b</>) [x](<strong>bold</>)');
    assert.equal(show('[docs](see https://example.com/a) [w](https://x.y/z)', l), '[docs](see <a https://example.com/a>https://example.com/a</>) <a https://x.y/z>w</>');
  }
  assert.equal(show('src/Foo.cs', undefined), 'src/Foo.cs');
});

test('the page loads files.js before app.js, also without a connection, and shows a file as text', () => {
  const html = read('index.html'), app = read('app.js');
  assert.ok(html.indexOf('/files.js') > 0 && html.indexOf('/files.js') < html.indexOf('/app.js'));
  assert.match(read('sw.js'), /'\/files\.js'/);
  assert.doesNotMatch(app + read('files.js'), /innerHTML|insertAdjacentHTML|document\.write/);
  assert.match(app, /They can't be opened on this page/);   // another computer's chats
  assert.doesNotMatch(app, /\.map\(message\)/);   // the index would be taken for its links
});
