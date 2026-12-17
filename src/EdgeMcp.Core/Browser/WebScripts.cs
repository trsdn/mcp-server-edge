namespace EdgeMcp.Core.Browser;

/// <summary>
/// Page scripts, evaluated in an isolated world. Elements get stable numeric IDs through a
/// WeakMap, so a decision can be applied to exactly the element that was observed.
/// Field values are never read; only labels, roles and state leave the page.
/// </summary>
internal static class WebScripts
{
    public const string Observe = """
(() => {
  const state = globalThis.__edgemcp ??= { seq: 0, ids: new WeakMap(), byId: new Map() };
  const selector = 'a[href],button,input,select,textarea,summary,[role=button],[role=link],[role=checkbox],[role=radio],' +
    '[role=tab],[role=menuitem],[role=menuitemcheckbox],[role=option],[role=switch],[role=combobox],[role=textbox],' +
    '[role=searchbox],[contenteditable=""],[contenteditable=true],[onclick],[draggable=true]';
  const clean = t => (t || '').replace(/\s+/g, ' ').trim();
  const textOf = n => clean(n && (n.innerText ?? n.textContent));
  const visibleRect = el => {
    const r = el.getBoundingClientRect();
    if (r.width < 1 || r.height < 1) return null;
    const s = getComputedStyle(el);
    if (s.visibility === 'hidden' || s.display === 'none' || Number(s.opacity) === 0) return null;
    if (el.closest('[aria-hidden="true"],[inert]')) return null;
    return r;
  };
  const kindOf = el => {
    const tag = el.tagName, role = (el.getAttribute('role') || '').toLowerCase();
    if (tag === 'INPUT') {
      const type = (el.type || 'text').toLowerCase();
      if (type === 'hidden') return null;
      if (type === 'file') return ['file upload', 50000, 'Upload'];
      if (type === 'checkbox') return ['check box', 50002, 'Toggle'];
      if (type === 'radio') return ['radio button', 50013, 'SelectionItem'];
      if (['submit', 'button', 'reset', 'image'].includes(type)) return ['button', 50000, 'Invoke'];
      if (type === 'range' || type === 'color') return null;
      return [type === 'search' ? 'search box' : type === 'password' ? 'password field' : 'edit', 50004, 'Value'];
    }
    if (tag === 'TEXTAREA' || el.isContentEditable || role === 'textbox' || role === 'searchbox') return ['edit', 50004, 'Value'];
    if (tag === 'SELECT') return ['list box', 50003, 'Value'];
    if (role === 'checkbox' || role === 'switch' || role === 'menuitemcheckbox') return ['check box', 50002, 'Toggle'];
    if (role === 'radio') return ['radio button', 50013, 'SelectionItem'];
    if (role === 'tab') return ['tab', 50019, 'Invoke'];
    if (role === 'menuitem') return ['menu item', 50011, 'Invoke'];
    if (role === 'option') return ['option', 50007, 'SelectionItem'];
    if (tag === 'A' || role === 'link') return ['link', 50005, 'Invoke'];
    if (el.getAttribute('draggable') === 'true' && !role && !el.onclick) return ['draggable item', 50000, 'Drag'];
    return ['button', 50000, 'Invoke'];
  };
  const nameOf = (el, field) => {
    let n = el.getAttribute('aria-label');
    if (!n && el.hasAttribute('aria-labelledby'))
      n = el.getAttribute('aria-labelledby').split(/\s+/).map(i => document.getElementById(i)).filter(Boolean).map(textOf).join(' ');
    if (!n && el.labels && el.labels.length) n = [...el.labels].map(textOf).join(' ');
    if (!n && el.tagName === 'INPUT' && /^(submit|button|reset)$/i.test(el.type)) n = el.value;
    if (!n && el.tagName === 'INPUT' && el.type === 'image') n = el.alt;
    if (!n && !field) n = textOf(el);
    if (!n && el.querySelector) { const img = el.querySelector('img[alt]'); if (img) n = img.alt; }
    n = n || el.getAttribute('title') || el.getAttribute('placeholder') || el.getAttribute('name') || '';
    return clean(n).slice(0, 80);
  };
  const contextOf = el => {
    const area = el.closest('[aria-label],section,article,li,form,nav,header,footer,aside,main,dialog');
    if (!area) return '';
    const heading = area.getAttribute('aria-label') || textOf(area.querySelector('h1,h2,h3,h4,h5,h6,legend,caption'));
    return clean(heading || area.tagName.toLowerCase()).slice(0, 40);
  };
  const roots = [document];
  for (const el of document.querySelectorAll('*')) if (el.shadowRoot) roots.push(el.shadowRoot);
  const found = [];
  const seen = new Set();
  for (const root of roots) {
    for (const el of root.querySelectorAll(selector)) {
      if (seen.has(el)) continue;
      const outer = el.parentElement && el.parentElement.closest(selector);
      if (outer && seen.has(outer) && !['INPUT', 'SELECT', 'TEXTAREA'].includes(el.tagName)) continue;
      const kind = kindOf(el);
      if (!kind) continue;
      // File inputs are often hidden behind a styled button; keep them so upload can target them.
      const rect = visibleRect(el) || (kind[2] === 'Upload' ? el.getBoundingClientRect() : null);
      if (!rect) continue;
      seen.add(el);
      const field = kind[2] === 'Value';
      const name = nameOf(el, field);
      if (!name) continue;
      const inView = rect.bottom > 0 && rect.top < innerHeight && rect.right > 0 && rect.left < innerWidth;
      found.push({ el, kind, name, inView });
      if (found.length >= 400) break;
    }
  }
  found.sort((a, b) => (b.inView - a.inView));
  const counts = new Map();
  for (const f of found) counts.set(f.name, (counts.get(f.name) || 0) + 1);
  state.byId = new Map();
  const items = found.slice(0, 250).map(f => {
    let id = state.ids.get(f.el);
    if (!id) { id = ++state.seq; state.ids.set(f.el, id); }
    state.byId.set(id, new WeakRef(f.el));
    let name = f.name;
    if (counts.get(name) > 1) { const ctx = contextOf(f.el); if (ctx && ctx !== name) name = `${name} (in ${ctx})`; }
    return {
      id, name, role: f.kind[0], controlType: f.kind[1], patterns: [f.kind[2]],
      enabled: !(f.el.disabled || f.el.getAttribute('aria-disabled') === 'true'),
      password: f.el.type === 'password'
    };
  });
  const texts = [];
  const textSelector = 'h1,h2,h3,[role=alert],[role=status],[aria-live]:not([aria-live=off]),output,' +
    '[class*=result i],[class*=message i],[class*=error i],[class*=success i],[class*=notice i],[id*=status i],[id*=result i]';
  for (const el of document.querySelectorAll(textSelector)) {
    if (texts.length >= 30) break;
    const rect = visibleRect(el);
    if (!rect || rect.bottom < 0 || rect.top > innerHeight) continue;
    const t = textOf(el).slice(0, 120);
    if (t && !texts.includes(t)) texts.push(t);
  }
  return {
    // Local files show only their name, never a path that may contain the user name.
    title: `${document.title} — ${location.protocol === 'file:' ? location.pathname.split('/').pop() : location.host + location.pathname}`.slice(0, 200),
    ready: document.readyState,
    items,
    texts
  };
})()
""";

    public const string Prepare = """
(id, verb, value) => {
  const ref = globalThis.__edgemcp && globalThis.__edgemcp.byId.get(id);
  const el = ref && ref.deref();
  if (!el || !el.isConnected) return { stale: true };
  if (verb === 'set-value') {
    if (el.tagName === 'SELECT') {
      const want = String(value).trim().toLowerCase();
      const options = [...el.options];
      const option = options.find(o => o.text.trim().toLowerCase() === want || o.value.toLowerCase() === want)
        || options.find(o => o.text.trim().toLowerCase().includes(want));
      if (!option) return { error: 'No option of the list matches the supplied value.' };
      el.value = option.value;
      el.dispatchEvent(new Event('input', { bubbles: true }));
      el.dispatchEvent(new Event('change', { bubbles: true }));
      return { method: 'select-option' };
    }
    el.scrollIntoView({ block: 'center', inline: 'nearest', behavior: 'instant' });
    el.focus();
    if (el.isContentEditable) {
      const range = document.createRange();
      range.selectNodeContents(el);
      const selection = getSelection();
      selection.removeAllRanges();
      selection.addRange(range);
      document.execCommand('insertText', false, value);
      return { method: 'insert-text' };
    }
    // The prototype setter bypasses frameworks' instance trackers, so they see the change event.
    const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
    Object.getOwnPropertyDescriptor(proto, 'value').set.call(el, value);
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
    return { method: 'value' };
  }
  el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
  const r = el.getBoundingClientRect();
  const x = r.left + r.width / 2, y = r.top + r.height / 2;
  const root = el.getRootNode();
  const top = (root.elementFromPoint ? root.elementFromPoint(x, y) : document.elementFromPoint(x, y));
  return { x, y, hit: !!top && (top === el || el.contains(top)) };
}
""";

    public const string Focus = """
(id) => {
  const ref = globalThis.__edgemcp && globalThis.__edgemcp.byId.get(id);
  const el = ref && ref.deref();
  if (!el || !el.isConnected) return { stale: true };
  el.scrollIntoView({ block: 'center', inline: 'nearest', behavior: 'instant' });
  el.focus();
  return { focused: true };
}
""";

    public const string Center = """
(id, scroll) => {
  const ref = globalThis.__edgemcp && globalThis.__edgemcp.byId.get(id);
  const el = ref && ref.deref();
  if (!el || !el.isConnected) return { stale: true };
  if (scroll) el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
  const r = el.getBoundingClientRect();
  return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
}
""";

    /// <summary>Returns the file input for a control: the input itself, one it labels, or one inside it.</summary>
    public const string FileInput = """
(id) => {
  const ref = globalThis.__edgemcp && globalThis.__edgemcp.byId.get(id);
  const el = ref && ref.deref();
  if (!el || !el.isConnected) return undefined;
  if (el.tagName === 'INPUT' && el.type === 'file') return el;
  if (el.control && el.control.type === 'file') return el.control;
  const inner = el.querySelector && el.querySelector('input[type=file]');
  if (inner) return inner;
  const form = el.closest('form');
  const inForm = form && form.querySelectorAll('input[type=file]');
  return inForm && inForm.length === 1 ? inForm[0] : undefined;
}
""";

    public const string FireChange = """
(id) => {
  const ref = globalThis.__edgemcp && globalThis.__edgemcp.byId.get(id);
  const el = ref && ref.deref();
  if (!el) return false;
  const input = el.tagName === 'INPUT' ? el : (el.control || (el.querySelector && el.querySelector('input[type=file]')));
  if (!input) return false;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  input.dispatchEvent(new Event('change', { bubbles: true }));
  return true;
}
""";

    /// <summary>
    /// HTML5 drag-and-drop for draggable sources. Synthetic drag events are what browser automation can offer
    /// here; trusted mouse moves do not start a native HTML5 drag in a background tab.
    /// </summary>
    public const string Html5Drag = """
(sourceId, targetId) => {
  const s = globalThis.__edgemcp;
  const src = s && s.byId.get(sourceId) && s.byId.get(sourceId).deref();
  const dst = s && s.byId.get(targetId) && s.byId.get(targetId).deref();
  if (!src || !dst || !src.isConnected || !dst.isConnected) return { stale: true };
  const draggable = src.closest('[draggable=true]');
  if (!draggable) return { done: false };
  const data = new DataTransfer();
  const at = (el, type) => {
    const r = el.getBoundingClientRect();
    el.dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: data,
      clientX: r.left + r.width / 2, clientY: r.top + r.height / 2 }));
  };
  at(draggable, 'dragstart');
  at(dst, 'dragenter');
  at(dst, 'dragover');
  at(dst, 'drop');
  at(draggable, 'dragend');
  return { done: true };
}
""";

    /// <summary>Scrolls the page (id 0) or the nearest scrollable ancestor of a control and reports the position.</summary>
    public const string Scroll = """
(id, dx, dy) => {
  let area = document.scrollingElement || document.documentElement;
  let name = 'page';
  if (id) {
    const ref = globalThis.__edgemcp && globalThis.__edgemcp.byId.get(id);
    const el = ref && ref.deref();
    if (!el || !el.isConnected) return { stale: true };
    for (let n = el; n && n !== document.body && n !== document.documentElement; n = n.parentElement) {
      const s = getComputedStyle(n);
      if ((/(auto|scroll)/.test(s.overflowY) && n.scrollHeight > n.clientHeight) ||
          (/(auto|scroll)/.test(s.overflowX) && n.scrollWidth > n.clientWidth)) { area = n; name = 'element'; break; }
    }
  }
  area.scrollBy({ left: dx, top: dy, behavior: 'instant' });
  const x = area.scrollLeft, y = area.scrollTop;
  const atEnd = dy > 0 ? y + area.clientHeight >= area.scrollHeight - 1
              : dy < 0 ? y <= 0
              : dx > 0 ? x + area.clientWidth >= area.scrollWidth - 1 : x <= 0;
  return { area: name, x, y, atEnd };
}
""";

    public const string DomClick = """
(id) => {
  const ref = globalThis.__edgemcp && globalThis.__edgemcp.byId.get(id);
  const el = ref && ref.deref();
  if (!el || !el.isConnected) return { stale: true };
  el.click();
  return { method: 'dom' };
}
""";

    /// <summary>
    /// Notes which nodes keep changing on their own (clocks, tickers, carousels) while no action is being watched, so
    /// <see cref="Watch"/> can ignore them. Started by every observation; stops a minute after the last one.
    /// Changes within 15 ms of each other count once, so a single burst of rendering is not mistaken for a ticker.
    /// </summary>
    public const string Noise = """
() => {
  const state = globalThis.__edgemcp ??= { seq: 0, ids: new WeakMap(), byId: new Map() };
  const until = performance.now() + 60000;
  if (state.noise) { state.noise.until = until; return; }
  const noise = { changed: new WeakMap(), until };
  noise.observer = new MutationObserver(records => {
    const at = performance.now();
    if (at > noise.until) { noise.observer.disconnect(); if (state.noise === noise) state.noise = null; return; }
    if (state.watch) return;
    for (const r of records) {
      if (r.attributeName === 'style') continue;
      const seen = noise.changed.get(r.target);
      if (!seen || at - seen.last >= 10000) noise.changed.set(r.target, { n: 1, last: at });
      else if (at - seen.last >= 15) { seen.n++; seen.last = at; }
    }
  });
  const options = { subtree: true, childList: true, characterData: true, attributes: true };
  noise.observer.observe(document, options);
  for (const el of document.querySelectorAll('*')) if (el.shadowRoot) noise.observer.observe(el.shadowRoot, options);
  state.noise = noise;
}
""";

    /// <summary>The observation, with <see cref="Noise"/> started or kept alive first.</summary>
    public const string ObserveNotingNoise = "((" + Noise + ")(), " + Observe + ")";

    /// <summary>
    /// Counts DOM changes in the document and its open shadow roots from now on, so the driver can tell when the
    /// page has stopped reacting to an action. Style attributes are skipped: script animations rewrite them every
    /// frame and would keep the page from ever looking settled. Nodes that changed at least three times on their
    /// own shortly before (see <see cref="Noise"/>) are skipped for the same reason.
    /// </summary>
    public const string Watch = """
() => {
  const state = globalThis.__edgemcp ??= { seq: 0, ids: new WeakMap(), byId: new Map() };
  if (state.watch) state.watch.observer.disconnect();
  const watch = { changes: 0, last: 0, start: performance.now() };
  const background = target => {
    const seen = state.noise && state.noise.changed.get(target);
    return !!seen && seen.n >= 3 && watch.start - seen.last < 10000;
  };
  watch.observer = new MutationObserver(records => {
    let n = 0;
    for (const r of records) if (r.attributeName !== 'style' && !background(r.target)) n++;
    if (n) { watch.changes += n; watch.last = performance.now(); }
  });
  const options = { subtree: true, childList: true, characterData: true, attributes: true };
  watch.observer.observe(document, options);
  for (const el of document.querySelectorAll('*')) if (el.shadowRoot) watch.observer.observe(el.shadowRoot, options);
  state.watch = watch;
  return true;
}
""";

    /// <summary>
    /// How much longer the page must stay unchanged: quiet ms after the last change, or grace ms after the watch
    /// started when nothing changed. Stops watching once that is reached and the driver says the network is quiet
    /// (stop); null when no watch is running.
    /// </summary>
    public const string WatchWait = """
(quiet, grace, stop) => {
  const state = globalThis.__edgemcp, watch = state && state.watch;
  if (!watch) return null;
  const now = performance.now();
  const wait = watch.changes ? quiet - (now - watch.last) : grace - (now - watch.start);
  if (wait <= 0 && stop) { watch.observer.disconnect(); state.watch = null; }
  return { wait: Math.max(0, wait), changes: watch.changes, elapsed: now - watch.start };
}
""";

    public const string Unwatch = """
(() => {
  const state = globalThis.__edgemcp;
  if (state && state.watch) { state.watch.observer.disconnect(); state.watch = null; }
  return true;
})()
""";
}
