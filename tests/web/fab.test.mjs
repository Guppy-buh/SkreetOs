// src/Web/fab.js, the phone's floating section button: `node --test tests/web` (dotnet run --project tests runs it too).
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../src/Web/fab.js', import.meta.url), 'utf8');
function load() {
  const page = vm.createContext({});
  vm.runInContext(source + '\nglobalThis.it = { fabBounds, fabClamp, fabSnap, fabPoint, fabDefault, fabIsDrag, fabMenuPlace };', page);
  return page.it;
}
const plain = o => JSON.parse(JSON.stringify(o));   // objects made in the vm have another Object prototype
const phone = { width: 390, height: 844 };
const inset = { top: 59, right: 16, bottom: 50, left: 16 };   // notch and home bar + margin

test('the button stays inside the screen and its safe area, and above the composer', () => {
  const { fabBounds, fabClamp } = load();
  const b = fabBounds(phone, inset, 56);
  assert.deepEqual(plain(b), { minX: 16, minY: 59, maxX: 390 - 16 - 56, maxY: 844 - 50 - 56 });
  assert.deepEqual(plain(fabClamp({ x: -300, y: 5000 }, b)), { x: 16, y: b.maxY });
  assert.deepEqual(plain(fabClamp({ x: 9999, y: -10 }, b)), { x: b.maxX, y: 59 });
  assert.equal(fabBounds(phone, inset, 56, 700).maxY, 700 - 56);
  assert.equal(fabBounds(phone, inset, 56, 900).maxY, 844 - 50 - 56, 'a composer below the screen changes nothing');
  const tiny = fabBounds({ width: 50, height: 50 }, inset, 56);
  assert.ok(tiny.maxX >= tiny.minX && tiny.maxY >= tiny.minY, 'never an empty range');
});

test('let go, it settles against the nearer side at the same height, and lands there again after a turn', () => {
  const { fabBounds, fabSnap, fabPoint } = load();
  const b = fabBounds(phone, inset, 56);
  assert.deepEqual(plain(fabSnap({ x: 100, y: b.minY }, b)), { side: 'left', t: 0 });
  assert.deepEqual(plain(fabSnap({ x: 250, y: b.maxY }, b)), { side: 'right', t: 1 });
  const middle = fabSnap({ x: 200, y: (b.minY + b.maxY) / 2 }, b);
  assert.equal(middle.t, 0.5);
  assert.deepEqual(plain(fabPoint(middle, b)), { x: b.maxX, y: (b.minY + b.maxY) / 2 });
  const turned = fabBounds({ width: 844, height: 390 }, inset, 56);
  const p = fabPoint(middle, turned);
  assert.ok(p.x === turned.maxX && p.y > turned.minY && p.y < turned.maxY);
  assert.deepEqual(plain(fabPoint({ side: 'left', t: 7 }, b)), { x: 16, y: b.maxY }, 'a share past the end is clamped');
});

test('whenever the app opens it starts at the bottom right, above the composer if it shows', () => {
  const { fabBounds, fabPoint, fabDefault } = load();
  const b = fabBounds(phone, inset, 56);
  assert.deepEqual(plain(fabPoint(fabDefault, b)), { x: b.maxX, y: b.maxY });
  const above = fabBounds(phone, inset, 56, 700);
  assert.deepEqual(plain(fabPoint(fabDefault, above)), { x: above.maxX, y: 700 - 56 });
});

test('a finger that wanders a little is still a tap', () => {
  const { fabIsDrag } = load();
  assert.ok(!fabIsDrag(0, 0) && !fabIsDrag(5, 5) && !fabIsDrag(-8, 0));
  assert.ok(fabIsDrag(9, 0) && fabIsDrag(-7, -7));
});

test('the menu opens toward the room there is, on the button\'s side, and never off screen', () => {
  const { fabMenuPlace } = load();
  const area = { top: 59, left: 16, right: 374, bottom: 794 }, menu = { width: 220, height: 260 }, size = 56;
  const at = (x, y) => fabMenuPlace({ left: x, top: y, width: size, height: size }, menu, area);

  const bottomRight = at(318, 738);
  assert.ok(bottomRight.up && bottomRight.right);
  assert.equal(bottomRight.top, 738 - 12 - 260);
  assert.equal(bottomRight.left, 318 + size - 220);

  const topLeft = at(16, 59);
  assert.ok(!topLeft.up && !topLeft.right);
  assert.equal(topLeft.top, 59 + size + 12);
  assert.equal(topLeft.left, 16);

  const topRight = at(318, 59), bottomLeft = at(16, 738);
  assert.ok(!topRight.up && topRight.right && bottomLeft.up && !bottomLeft.right);

  for (const [x, y] of [[16, 59], [318, 59], [16, 738], [318, 738], [170, 400], [318, 300]]) {
    const p = at(x, y);
    assert.ok(p.top >= area.top && p.top + p.maxHeight <= area.bottom, `inside top to bottom at ${x},${y}`);
    assert.ok(p.left >= area.left && p.left + menu.width <= area.right, `inside left to right at ${x},${y}`);
  }
});

test('on a short screen the menu takes the bigger side and scrolls', () => {
  const { fabMenuPlace } = load();
  const area = { top: 12, left: 60, right: 784, bottom: 374 }, menu = { width: 220, height: 260 };
  const p = fabMenuPlace({ left: 712, top: 150, width: 56, height: 56 }, menu, area);
  assert.ok(!p.up, 'more room below');
  assert.equal(p.maxHeight, 374 - (150 + 56 + 12));
  assert.ok(p.top + p.maxHeight <= area.bottom);
});
