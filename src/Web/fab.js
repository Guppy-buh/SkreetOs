'use strict';
// On a phone the sections (the links in #tabs, which a wider screen shows as a sidebar: sideBar() at the end) sit behind one round button that floats over the page.
// Drag it anywhere: it settles against the nearer side. Each time the app opens it starts at the bottom right. Tap it for a menu of the sections. style.css decides
// when it shows (#fab is display: none otherwise). The geometry is plain functions, so tests/web/fab.test.mjs runs them without a page.

const fabKey = 'skreetos.fab';   // where it used to be saved; the app no longer keeps it, and clears what an older version left
const fabSlop = 8;   // px a finger may wander before a tap counts as a drag

// Where the button's top-left corner may go. view: { width, height }; inset: the room to keep at each edge (safe area + margin);
// floor: the y it must stay above (the composer's top), if any.
function fabBounds(view, inset, size, floor) {
  const bottom = Math.min(view.height - inset.bottom, floor ?? Infinity);
  const minX = inset.left, minY = inset.top;
  return { minX, minY, maxX: Math.max(minX, view.width - inset.right - size), maxY: Math.max(minY, bottom - size) };
}

const clampTo = (v, lo, hi) => Math.min(hi, Math.max(lo, v));
const fabClamp = (p, b) => ({ x: clampTo(p.x, b.minX, b.maxX), y: clampTo(p.y, b.minY, b.maxY) });

// Kept as a side and a share of the height, so it lands in the same spot after the phone turns or the composer comes and goes.
function fabSnap(p, b) {
  const c = fabClamp(p, b), range = b.maxY - b.minY;
  return { side: c.x - b.minX < b.maxX - c.x ? 'left' : 'right', t: range > 0 ? (c.y - b.minY) / range : 1 };
}
const fabPoint = (spot, b) => ({ x: spot.side === 'left' ? b.minX : b.maxX, y: b.minY + clampTo(spot.t, 0, 1) * (b.maxY - b.minY) });

const fabDefault = { side: 'right', t: 1 };   // bottom right: where it is whenever the app opens

const fabIsDrag = (dx, dy) => Math.hypot(dx, dy) > fabSlop;

// Where the menu goes: above the button when there's room there (or more room than below), lined up with the button's outer side,
// and always inside `area` ({ top, left, right, bottom }). fab: the button's rect; menu: { width, height }.
function fabMenuPlace(fab, menu, area, gap = 12) {
  const above = fab.top - gap - area.top, below = area.bottom - (fab.top + fab.height + gap);
  const up = above >= menu.height || above >= below;
  const right = fab.left + fab.width / 2 > (area.left + area.right) / 2;
  // As tall as the room on that side (it scrolls past that), but at least a couple of items, even if it then covers the button.
  const height = Math.min(menu.height, area.bottom - area.top, Math.max(up ? above : below, 120));
  const top = up ? fab.top - gap - height : fab.top + fab.height + gap;
  const left = right ? fab.left + fab.width - menu.width : fab.left;
  return {
    up, right, maxHeight: height,
    top: clampTo(top, area.top, Math.max(area.top, area.bottom - height)),
    left: clampTo(left, area.left, Math.max(area.left, area.right - menu.width)),
  };
}

// ---------------- the page ----------------
const fabIcons = {   // 24×24, drawn with a 2px stroke
  tasks: 'M4 6.5l1.5 1.5L8 5.5M11 7h9M4 12.5l1.5 1.5L8 11.5M11 13h9M4 18.5l1.5 1.5L8 17.5M11 19h9',
  agents: 'M7 8h10a3 3 0 0 1 3 3v5a3 3 0 0 1-3 3H7a3 3 0 0 1-3-3v-5a3 3 0 0 1 3-3zM12 8V5.5M12 3.5h.01M9 13.5h.01M15 13.5h.01',
  needs: 'M6 16v-5a6 6 0 0 1 12 0v5l1.5 2h-15zM10 20.5a2 2 0 0 0 4 0',
  chat: 'M5 4.5h14a1.5 1.5 0 0 1 1.5 1.5v9a1.5 1.5 0 0 1-1.5 1.5H10l-5 4v-4.5a1.5 1.5 0 0 1-1.5-1.5V6A1.5 1.5 0 0 1 5 4.5z',
  usage: 'M4 20h16M7 16v-4M12 16V7M17 16v-7',
  control: 'M4 7h9M17 7h3M4 17h3M11 17h9M15 5v4M9 15v4',
  open: 'M5 5h5v5H5zM14 5h5v5h-5zM5 14h5v5H5zM14 14h5v5h-5z',
  close: 'M6 6l12 12M18 6L6 18',
  other: 'M12 5v14M5 12h14',
};
function fabIcon(name, cls) {
  const ns = 'http://www.w3.org/2000/svg', svg = document.createElementNS(ns, 'svg'), path = document.createElementNS(ns, 'path');
  for (const [k, v] of Object.entries({ viewBox: '0 0 24 24', width: 24, height: 24, fill: 'none', stroke: 'currentColor', 'stroke-width': 2,
    'stroke-linecap': 'round', 'stroke-linejoin': 'round', 'aria-hidden': 'true', focusable: 'false', class: cls || '' })) svg.setAttribute(k, v);
  path.setAttribute('d', fabIcons[name] || fabIcons.other);
  svg.append(path);
  return svg;
}

// tabs: the bar's <nav>, whose links are the sections. root: the empty #fab. backdrop: #fab-backdrop. composer: the button stays above it while it shows.
function mobileNav(tabs, root, backdrop, composer) {
  try { localStorage.removeItem(fabKey); } catch {}
  let spot = { ...fabDefault }, open = false, at = null;

  const button = document.createElement('button');
  button.id = 'fab-button'; button.type = 'button';
  button.setAttribute('aria-haspopup', 'menu'); button.setAttribute('aria-controls', 'fab-menu'); button.setAttribute('aria-expanded', 'false');
  const count = document.createElement('span');
  count.className = 'badge'; count.hidden = true; count.setAttribute('aria-hidden', 'true');
  button.append(fabIcon('open', 'when-closed'), fabIcon('close', 'when-open'), count);

  const menu = document.createElement('ul');
  menu.id = 'fab-menu'; menu.setAttribute('role', 'menu'); menu.setAttribute('aria-label', 'Sections');
  const sources = [...tabs.querySelectorAll('a')];
  const items = sources.map((a, i) => {
    const name = [...a.childNodes].filter(n => n.nodeType === 3).map(n => n.textContent).join('').trim();
    const link = document.createElement('a');
    link.href = a.hash; link.setAttribute('role', 'menuitem'); link.tabIndex = -1;
    link.style.setProperty('--i', i);
    link.source = a;   // a section the bar hides (Control, with no PC paired) is left out here too: current() follows it
    const label = document.createElement('span');
    label.className = 'label'; label.textContent = name;
    const icon = document.createElement('span');
    icon.className = 'icon'; icon.append(fabIcon(a.hash.slice(1)));
    link.append(icon, label);
    if (a.querySelector('#badge')) { const b = document.createElement('span'); b.className = 'badge'; b.hidden = true; link.append(b); link.dataset.badge = ''; }
    link.addEventListener('click', () => toggle(false, false));   // the address changes, draw() moves the focus to the new page
    const li = document.createElement('li');
    li.setAttribute('role', 'none'); li.hidden = a.hidden; li.append(link);
    menu.append(li);
    return link;
  });
  root.append(menu, button);
  const shownItems = () => items.filter(a => !a.parentNode.hidden);

  const shown = () => !root.hidden && getComputedStyle(root).display !== 'none';
  // The safe area and margin come from #fab's own padding (style.css), so env() stays in CSS.
  function inset() {
    const s = getComputedStyle(root), px = k => parseFloat(s[k]) || 0;
    return { top: px('paddingTop'), right: px('paddingRight'), bottom: px('paddingBottom'), left: px('paddingLeft') };
  }
  function bounds() {
    const view = { width: root.clientWidth, height: root.clientHeight };
    return fabBounds(view, inset(), button.offsetWidth, composer.hidden ? null : composer.getBoundingClientRect().top - 8);
  }
  function put(p) {
    const first = !at;
    at = p;
    button.style.setProperty('--x', p.x + 'px');
    button.style.setProperty('--y', p.y + 'px');
    // The first spot is taken at once: gliding there from where it waited off screen looked like it slid across the page as the app opened.
    if (first) { void button.offsetWidth; button.classList.add('placed'); }
  }
  function place() {
    if (!shown()) { if (open) toggle(false, false); return; }
    if (!drag?.moving) put(fabPoint(spot, bounds()));
    if (open) placeMenu();
  }
  function placeMenu() {
    const size = button.offsetWidth, s = inset();
    const r = { left: at.x, top: at.y, width: size, height: size };   // where it rests: its rect now is scaled down by the press
    menu.style.setProperty('--max', 'none');
    const p = fabMenuPlace(r, { width: menu.offsetWidth, height: menu.scrollHeight },
      { top: s.top, left: s.left, right: root.clientWidth - s.right, bottom: root.clientHeight - s.bottom });
    menu.style.setProperty('--top', p.top + 'px');
    menu.style.setProperty('--left', p.left + 'px');
    menu.style.setProperty('--max', p.maxHeight + 'px');
    menu.dataset.up = p.up; menu.dataset.side = p.right ? 'right' : 'left';
  }

  function toggle(want = !open, refocus = true) {
    if (want === open) return;
    open = want;
    if (open) placeMenu();
    root.classList.toggle('open', open);
    backdrop.classList.toggle('open', open);
    button.setAttribute('aria-expanded', open);
    if (open) (shownItems().find(a => a.hasAttribute('aria-current')) || shownItems()[0])?.focus({ preventScroll: true });
    else if (refocus && (root.contains(document.activeElement) || document.activeElement === document.body)) button.focus({ preventScroll: true });
    label();
  }
  let waiting = 0;
  function label() { button.setAttribute('aria-label', (open ? 'Close sections' : 'Sections') + (waiting ? `, ${waiting} need${waiting === 1 ? 's' : ''} you` : '')); }

  // A finger or mouse opens it on release, if it stayed within fabSlop: past that it's a drag, which never opens it. The browser's click
  // that may follow is swallowed (it doesn't always come: Chrome drops it for the first tap after a drag). A click with no press before it
  // is the keyboard or a screen reader.
  let drag = null, swallow = false, swallowTimer;
  button.addEventListener('pointerdown', e => {
    if (e.button !== 0 || !at) return;
    e.preventDefault();   // no mousedown after it, which would take the focus back from the menu
    swallow = false;
    drag = { id: e.pointerId, x: e.clientX, y: e.clientY, from: at, moving: false };
    button.setPointerCapture?.(e.pointerId);   // from the start: a quick flick leaves the button before its first move
  });
  button.addEventListener('pointermove', e => {
    if (!drag || e.pointerId !== drag.id) return;
    const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
    if (!drag.moving) {
      if (!fabIsDrag(dx, dy)) return;
      drag.moving = true;
      button.classList.add('dragging');
      toggle(false, false);
    }
    put(fabClamp({ x: drag.from.x + dx, y: drag.from.y + dy }, bounds()));
  });
  function drop(e) {
    if (!drag || e.pointerId !== drag.id) return;
    const moved = drag.moving;
    drag = null;
    if (e.type === 'pointerup' || moved) {
      swallow = true;
      clearTimeout(swallowTimer); swallowTimer = setTimeout(() => swallow = false, 400);
    }
    if (!moved) { if (e.type === 'pointerup') toggle(); return; }
    button.classList.remove('dragging');
    spot = fabSnap(at, bounds());   // until the app is next opened
    put(fabPoint(spot, bounds()));
  }
  button.addEventListener('pointerup', drop);
  button.addEventListener('pointercancel', drop);
  button.addEventListener('lostpointercapture', drop);
  button.addEventListener('contextmenu', e => e.preventDefault());   // a long press is a drag starting, not the system menu
  button.addEventListener('click', e => { if (swallow) { swallow = false; e.preventDefault(); return; } toggle(); });
  button.addEventListener('keydown', e => { if (e.key === 'Enter' || e.key === ' ') swallow = false; });   // never mistaken for a tap's click

  button.addEventListener('keydown', e => {
    if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
    e.preventDefault();
    toggle(true);
    const list = shownItems();
    list[e.key === 'ArrowUp' ? list.length - 1 : 0]?.focus();
  });
  menu.addEventListener('keydown', e => {
    const list = shownItems(), i = list.indexOf(document.activeElement), n = list.length;
    const go = { ArrowDown: i + 1, ArrowUp: i - 1, Home: 0, End: n - 1 }[e.key];
    if (go !== undefined) { e.preventDefault(); list[(go + n) % n].focus(); }
    else if (e.key === 'Tab') toggle(false, false);
    else if (e.key === ' ' && i >= 0) { e.preventDefault(); list[i].click(); }
  });
  document.addEventListener('keydown', e => { if (open && e.key === 'Escape') { e.preventDefault(); toggle(false); } });
  backdrop.addEventListener('click', () => toggle(false));
  addEventListener('hashchange', () => toggle(false, false));
  addEventListener('resize', place);
  visualViewport?.addEventListener('resize', place);
  if (typeof ResizeObserver === 'function') new ResizeObserver(place).observe(composer);   // more lines, or files attached
  label();

  return {
    place,
    close: () => toggle(false, false),
    current(hash) {
      for (const a of items) {
        a.hash === hash ? a.setAttribute('aria-current', 'page') : a.removeAttribute('aria-current');
        a.parentNode.hidden = a.source.hidden;
      }
      if (open) placeMenu();
    },
    badge(n) {
      waiting = n;
      count.hidden = !n; count.textContent = n > 99 ? '99+' : n;
      for (const a of items) if ('badge' in a.dataset) { const b = a.querySelector('.badge'); b.hidden = !n; b.textContent = n; }
      label();
    },
  };
}

// On a computer the same sections are icons in a sidebar that stays out of sight. Resting the mouse on the right edge of the page slides
// it in, and it goes again once the mouse has been away for a while. The Tab key brings it too. Without a mouse (a tablet) it stays.
// style.css lays it out (and hides it on a phone, where mobileNav() takes over).
const sideEdge = 8;      // px from the right edge that call it
const sideWait = 200;    // ms the mouse has to stay there: just passing over doesn't count
const sideStay = 5000;   // ms it stays once the mouse has left
function sideBar(tabs) {
  for (const a of tabs.querySelectorAll('a')) {
    const name = [...a.childNodes].filter(n => n.nodeType === 3);
    const label = document.createElement('span');
    label.className = 'label'; label.textContent = name.map(n => n.textContent).join('').trim();
    name.forEach(n => n.remove());
    a.prepend(fabIcon(a.hash.slice(1), 'icon'), label);
  }
  const mouse = matchMedia('(hover: hover)');
  let open = false, over = false, timer;
  function set(on) { clearTimeout(timer); open = on; document.body.classList.toggle('side-open', on); }
  function leave() {
    clearTimeout(timer);
    timer = setTimeout(() => { if (mouse.matches && !tabs.querySelector(':focus-visible')) set(false); }, sideStay);
  }
  function hover(on) {
    if (on === over) return;
    over = on;
    clearTimeout(timer);
    if (on && !open) timer = setTimeout(() => set(true), sideWait);
    else if (!on && open) leave();
  }
  // A button held down is a selection or a drag, not a call for the sidebar.
  document.addEventListener('pointermove', e => {
    if (e.pointerType !== 'touch') hover(e.clientX >= innerWidth - (open ? tabs.offsetWidth : sideEdge) && (open || !e.buttons));
  });
  document.documentElement.addEventListener('pointerleave', () => hover(false));
  tabs.addEventListener('focusin', e => { if (e.target.matches(':focus-visible')) set(true); });
  tabs.addEventListener('focusout', () => { if (open && !over) leave(); });
  mouse.addEventListener('change', () => mouse.matches ? leave() : set(true));
  if (!mouse.matches) set(true);
}
