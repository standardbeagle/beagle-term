<script lang="ts" module>
  import { MAX_HREF, type PageLink } from './page-links';
  import { frameFocus, ON_THE_WAY_MS } from './frame-focus';

  /**
   * The document a `frame` surface runs in. The policy is the FIRST thing in the head, before any of
   * the program's markup: a page's own `<head>` cannot come earlier, and a policy met later (in the
   * body, where a second head's tags land) can only narrow this one. `connect-src`, `frame-src` and
   * `form-action` are 'none': the page can draw and script itself, never reach out.
   */
  export const FRAME_CSP =
    "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; " +
    "font-src data:; media-src data: blob:; connect-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'";

  /**
   * What a page reaches the app through: window.beagle.action(id, values), onData(fn), data. It also tells the
   * window the page's height and scroll position, and takes a new body in place (`html`, see `swapsInPlace`) or a
   * scroll position to return to (`scroll`). All of it goes over one port, made here and handed to the window
   * with the load's key (frame-life.ts); `there` asks whether the page is still in its frame.
   * What the window sends is handed on over a second channel, so the program's code never runs inside an event of that port.
   *
   * The height is the root's box, never `scrollHeight`: that is at least the frame's own viewport, so a page
   * could only ever report itself taller and its panel never shrank back after its content did.
   */
  const bridge = (key: string) => `(() => {
    'use strict';
    const { port1: port, port2 } = new MessageChannel();
    const say = port.postMessage.bind(port);
    const { port1: relay, port2: inner } = new MessageChannel();
    const pass = relay.postMessage.bind(relay);
    const get = Object.getOwnPropertyDescriptor(MessageEvent.prototype, 'data').get;
    const read = get.call.bind(get);
    const copy = structuredClone;
    parent.postMessage({ beagle: 1, type: 'hello', key: ${JSON.stringify(key)} }, '*', [port2]);
    // The focus is the user's: until they went in here themselves (frame-focus.ts), no key reaches the page.
    let keys = false;
    // The window's word alone: they are still in here when the whole app is in the background, and the page may move its focus then (after the half second below).
    let within = false, blurredAt = -Infinity;
    // As they are now: a page can put its own in their place.
    const own = (of, name) => Object.getOwnPropertyDescriptor(of.prototype, name);
    const call = (fn) => Function.prototype.call.bind(fn);
    const refuse = call(Event.prototype.preventDefault), end = call(Event.prototype.stopImmediatePropagation);
    const madeAt = call(own(Event, 'timeStamp').get), now = performance.now.bind(performance);
    const target = call(own(Event, 'target').get), kind = call(own(InputEvent, 'inputType').get);
    // What the user drops into the page is meant for it.
    const dropped = (e) => { try { return kind(e) === 'insertFromDrop'; } catch { return false; } };
    const block = (e) => {
      if (keys || !e.isTrusted || dropped(e)) return;
      refuse(e);
      end(e);
    };
    let pressedAt = -Infinity;
    const pressed = (e) => {
      if (!e.isTrusted) return;
      pressedAt = now();
      say({ beagle: 1, type: 'pressed', age: pressedAt - madeAt(e) });
    };
    // A finger that comes down may be about to swipe, which leads nowhere: it has pressed when it is lifted where it came down.
    const pointerOf = call(own(PointerEvent, 'pointerType').get), xOf = call(own(MouseEvent, 'clientX').get), yOf = call(own(MouseEvent, 'clientY').get);
    const far = Math.hypot;
    let finger = null;
    const down = (e) => {
      if (!e.isTrusted) return;
      if (pointerOf(e) === 'touch') finger = { x: xOf(e), y: yOf(e) }; else pressed(e);
    };
    const up = (e) => {
      if (!e.isTrusted) return;
      if (pointerOf(e) !== 'touch' || (finger && far(xOf(e) - finger.x, yOf(e) - finger.y) < 10)) pressed(e);
    };
    // A page that asks for the focus while the user is elsewhere is not heard: each time it got it, a key typed in that instant was dropped.
    // Before the user's first press in here the browser does not give it away, and the page may choose its field. This is no protection:
    // a page can take the focus in other ways (a modal dialog does), and is then shut (frame-focus.ts).
    const hasFocus = Document.prototype.hasFocus.bind(document);
    // A page that wants the focus back the moment it loses it has to wait too: the window's word that the user left is still on its way.
    const mayAsk = () => (within && now() - blurredAt > ${ON_THE_WAY_MS}) || hasFocus() || navigator.userActivation?.hasBeenActive === false || now() - pressedAt < ${ON_THE_WAY_MS};
    for (const [on, name] of [[window, 'focus'], [HTMLElement.prototype, 'focus'], [SVGElement.prototype, 'focus'],
      [HTMLInputElement.prototype, 'select'], [HTMLTextAreaElement.prototype, 'select']]) {
      const asks = on[name];
      on[name] = function () { if (mayAsk()) return run(asks, this, arguments); };
    }
    // Writing the document anew drops every listener and the root: ours are put back before the program goes on.
    const hear = addEventListener.bind(window), run = Reflect.apply, define = Object.defineProperty;
    const box = Function.prototype.call.bind(Element.prototype.getBoundingClientRect), ceil = Math.ceil;
    const report = () => { const root = document.documentElement; if (root) say({ beagle: 1, type: 'height', height: ceil(box(root).height) }); };
    const sizes = new ResizeObserver(report), observe = sizes.observe.bind(sizes), forget = sizes.disconnect.bind(sizes);
    const measure = () => {
      forget();
      if (document.documentElement) observe(document.documentElement);
      if (document.body) observe(document.body);
    };
    const hrefOf = (a) => {
      const href = (a.getAttribute('href') ?? a.getAttributeNS('http://www.w3.org/1999/xlink', 'href') ?? '\\0').trim();
      // An empty javascript: address (\`javascript:void(0)\`) belongs to a click handler of the page's, which has done the work.
      return href === '\\0' || /^javascript:(void)?\\W*(0|null)?\\W*$/i.test(href.replace(/[\\t\\n\\r]/g, '')) ? null : href;
    };
    // From the event's path, so a link around a shadow root counts.
    const linkAt = (e) => {
      for (const at of e.composedPath()) if (at instanceof Element && at.matches('a, area') && hrefOf(at) !== null) return at;
      return null;
    };
    // A press the user made while this page was shut, which the window hands on (\`press\` below).
    let handed = null;
    const byUser = (e) => e.isTrusted || e === handed;
    const follow = (e, a, theirs = byUser(e)) => {
      const href = hrefOf(a);
      if (href === null) return;
      if (href[0] !== '#') {
        if (theirs) say({ beagle: 1, type: 'link', href: href.slice(0, ${MAX_HREF + 1}), middle: e.button === 1, shiftKey: e.shiftKey, ctrlKey: e.ctrlKey, metaKey: e.metaKey });
        return;
      }
      if (e.button === 1) return;
      let id = href.slice(1);
      try { id = decodeURIComponent(id); } catch {}
      const part = id && (document.getElementById(id) || document.getElementsByName(id)[0]);
      if (part) part.scrollIntoView(); else if (!id || id === 'top') scrollTo(0, 0);
    };
    const followed = (e) => {
      const a = e.defaultPrevented || e.button > 1 ? null : linkAt(e);
      if (!a) return;
      e.preventDefault();
      follow(e, a);
    };
    // A handler of the page's that stops the event keeps it from \`followed\`; the engine would then load the address in here.
    const later = setTimeout.bind(window);
    const unstopped = (e) => {
      const a = e.button > 1 ? null : linkAt(e);
      if (!a) return;
      const prevent = e.preventDefault.bind(e);
      let declined = false;
      const theirs = byUser(e);
      define(e, 'preventDefault', { value: () => { declined = true; prevent(); } });
      for (const name of ['stopPropagation', 'stopImmediatePropagation']) {
        const stop = e[name].bind(e);
        define(e, name, { value: () => {
          stop();
          if (e.defaultPrevented) return;
          prevent();
          later(() => { if (!declined) follow(e, a, theirs); });
        } });
      }
    };
    const under = Document.prototype.elementFromPoint, underIn = ShadowRoot.prototype.elementFromPoint, dispatch = EventTarget.prototype.dispatchEvent;
    const rootOf = own(Element, 'shadowRoot').get, Mouse = MouseEvent, Pointer = PointerEvent;
    const elementAt = (x, y) => {
      let at = run(under, document, [x, y]);
      for (let root, inner; at && (root = run(rootOf, at, [])) && (inner = run(underIn, root, [x, y])) && inner !== at;) at = inner;
      return at;
    };
    // The element and all that holds it, out of shadow roots too.
    const holders = (at) => { const all = []; for (; at; at = at.parentNode || at.host) if (at instanceof Element) all.push(at); return all; };
    // Does here what the press would have done. As in a browser, one that ends on another element clicks what holds both.
    const press = ({ fromX, fromY, x, y, shiftKey, ctrlKey, altKey, metaKey }) => {
      const at = elementAt(fromX, fromY), end = elementAt(x, y);
      if (!at || !end) return;
      pressedAt = now();
      const from = holders(at), both = holders(end).find((el) => from.includes(el));
      const off = 'button:disabled, input:disabled, select:disabled, textarea:disabled';
      const send = (Kind, type, on, clientX, clientY) => {
        if (!on || on.closest(off)) return false;
        const e = new Kind(type, { bubbles: true, cancelable: true, composed: true, view: window, detail: Kind === Mouse ? 1 : 0, clientX, clientY, shiftKey, ctrlKey, altKey, metaKey });
        if (type === 'click') handed = e;
        try { return run(dispatch, on, [e]); } finally { handed = null; }
      };
      send(Pointer, 'pointerdown', at, fromX, fromY);
      if (send(Mouse, 'mousedown', at, fromX, fromY)) {
        const field = from.find((el) => el.matches('input, textarea, select, button, a[href], summary, iframe, [tabindex], [contenteditable]'));
        // On nothing that takes the keyboard, it leaves the field that had it.
        if (field) field.focus({ preventScroll: true }); else if (document.activeElement) document.activeElement.blur();
      }
      send(Pointer, 'pointerup', end, x, y);
      send(Mouse, 'mouseup', end, x, y);
      send(Mouse, 'click', both, x, y);
    };
    let top = -1;
    const ours = [
      ['pagehide', () => say({ beagle: 1, type: 'gone' }), true],
      ['load', (e) => {
        if (!e.isTrusted) return;
        say({ beagle: 1, type: 'loaded' });
        report();
        measure();
      }, true],
      ['pointerdown', down, true], ['pointerup', up, true], ['click', pressed, true],
      ['blur', (e) => {
        if (!e.isTrusted) return;
        // A field hears it before the window does, and a page may take the focus back there.
        if (target(e) === window) keys = false; else if (hasFocus()) return;
        blurredAt = now();
      }, true],
      ['focus', (e) => { if (e.isTrusted && target(e) === window) say({ beagle: 1, type: 'focused' }); }, true],
      ...['keydown', 'keypress', 'keyup', 'beforeinput', 'input', 'paste', 'compositionstart', 'compositionupdate', 'compositionend'].map((type) => [type, block, true]),
      ['scroll', () => {
        const t = Math.round(scrollY);
        if (t !== top) { top = t; say({ beagle: 1, type: 'scroll', top: t }); }
      }, { passive: true }],
      // This document has no address of its own: left to the browser, "#part" would load the window's page in here.
      // Any other link is the window's to open, and only when the user followed it (page-links.ts).
      ['click', unstopped, true],
      ['auxclick', unstopped, true],
      ['click', followed, false],
      ['auxclick', followed, false],
      // Middle-button down would start the engine's autoscroll over a link.
      ['mousedown', (e) => { if (e.button === 1 && linkAt(e)) e.preventDefault(); }, false],
    ];
    const listen = () => { for (let i = 0; i < ours.length; i++) hear(ours[i][0], ours[i][1], ours[i][2]); };
    listen();
    const write = Document.prototype.write;
    for (const name of ['open', 'write', 'writeln']) {
      const own = Document.prototype[name];
      const ourOwn = function () {
        if (name !== 'open') { run(write, this, ['']); listen(); }
        try { return run(own, this, arguments); } finally { listen(); measure(); }
      };
      // A page may give its document one of its own, as it could before.
      define(Document.prototype, name, {
        get: () => ourOwn, configurable: false,
        set(value) { define(this, name, { value, writable: true, enumerable: true, configurable: true }); },
      });
    }
    let data = null; const fns = [];
    window.beagle = Object.freeze({
      get data() { return data; },
      onData(fn) { if (typeof fn === 'function') { fns.push(fn); if (data !== null) fn(data); } },
      action(id, values) { say({ beagle: 1, type: 'action', actionId: String(id), values: copy(values ?? null) }); },
    });
    port.onmessage = (e) => {
      const m = read(e);
      if (m.type === 'there') say({ beagle: 1, type: 'here', n: m.n }); else if (m.type === 'keys') keys = within = m.allowed === true;
      // Read here, where the page cannot put another in its place, and done outside this port's event.
      else if (m.type === 'press') later(() => press(m)); else pass(m);
    };
    inner.onmessage = (e) => {
      const m = e.data;
      if (m.type === 'data') { data = m.data; for (const fn of fns) { try { fn(data); } catch (err) { console.error(err); } } }
      else if (m.type === 'html' && typeof m.html === 'string') { const top = scrollY; document.body.innerHTML = m.html; scrollTo(0, top); }
      else if (m.type === 'scroll' && typeof m.top === 'number') scrollTo(0, m.top);
    };
  })();`;

  /**
   * The frame's document scrolls itself and never hands a wheel or a swipe on to the panel, the terminal or the
   * column around it (overscroll-behavior on the root scroller is what stops chaining out of an iframe).
   */
  const FRAME_STYLE = 'html{color-scheme:light dark;font:12px system-ui,sans-serif;overscroll-behavior:contain}';

  export function frameDocument(html: string, key: string): string {
    return `<!doctype html><html><head><meta http-equiv="Content-Security-Policy" content="${FRAME_CSP}">` +
      `<meta charset="utf-8"><script>${bridge(key)}<\/script>` +
      `<style>${FRAME_STYLE}</style></head><body>${html}</body></html>`;
  }

  /**
   * Whether a page's next `html` can replace its body in place instead of reloading the frame. A reload restarts
   * the page — its scroll goes back to the top, it flashes, its height is measured again — and a program that
   * re-posts a status page every few seconds did that on every refresh. A page with no script has no state a
   * reload would reset, so its body is swapped. A script (or a document-level tag the body cannot take) reloads,
   * and the frame's scroll position is restored after.
   */
  export function swapsInPlace(html: string): boolean {
    return !/<\s*(script|html|head|body|base)\b/i.test(html);
  }

  /** The tallest a frame is drawn, whatever it reports; the panel's CSS caps it lower (`--surface-frame-max`). */
  export const MAX_FRAME_HEIGHT = 10_000;
  export const MIN_FRAME_HEIGHT = 40;

  /**
   * The frame's height for the content height the page reported, given the height it has. It grows with its
   * content at once, and keeps its height while its content shrinks a little: every change of a panel's height
   * resizes the terminal under it (a redraw of its whole screen) and moves what is below it, and a refreshing
   * page whose rows come and go would otherwise do that on every refresh. Content that halves gives the room
   * back. `current` null: the first measurement, taken as it is.
   */
  export function nextFrameHeight(current: number | null, content: number): number {
    const want = Math.max(MIN_FRAME_HEIGHT, Math.min(MAX_FRAME_HEIGHT, Math.ceil(content)));
    if (current === null || want >= current || want < current / 2) return want;
    return current;
  }

  export const ACTION_ID = /^[A-Za-z0-9_.:-]{1,64}$/;
  export const MAX_VALUES_BYTES = 16 * 1024;
  /** Actions a page may raise: a burst of 5, then 2 a second. */
  export const ACTION_BURST = 5;
  export const ACTION_PER_SECOND = 2;

  /** A message from the frame, if it is one we take. */
  export function readFrameMessage(raw: unknown):
    | { type: 'action'; actionId: string; values: Record<string, unknown> | undefined }
    | { type: 'height'; height: number }
    | { type: 'scroll'; top: number }
    | { type: 'here'; n: number }
    | { type: 'pressed'; age: number }
    | { type: 'gone' | 'loaded' | 'focused' }
    | ({ type: 'link' } & PageLink)
    | null {
    if (!raw || typeof raw !== 'object') return null;
    const m = raw as { beagle?: unknown; type?: unknown; actionId?: unknown; values?: unknown; height?: unknown; top?: unknown; n?: unknown; age?: unknown };
    if (m.beagle !== 1) return null;
    if (m.type === 'here') return typeof m.n === 'number' ? { type: 'here', n: m.n } : null;
    if (m.type === 'pressed') return typeof m.age === 'number' && m.age >= 0 ? { type: 'pressed', age: m.age } : null;
    if (m.type === 'gone' || m.type === 'loaded' || m.type === 'focused') return { type: m.type };
    if (m.type === 'link') {
      const { href, middle, shiftKey, ctrlKey, metaKey } = raw as Record<string, unknown>;
      if (typeof href !== 'string') return null;
      // One too long keeps a character over the limit, so it is refused in words.
      return { type: 'link', href: href.slice(0, MAX_HREF + 1), middle: middle === true, shiftKey: shiftKey === true, ctrlKey: ctrlKey === true, metaKey: metaKey === true };
    }
    if (m.type === 'height') return typeof m.height === 'number' && Number.isFinite(m.height) ? { type: 'height', height: m.height } : null;
    if (m.type === 'scroll') return typeof m.top === 'number' && Number.isFinite(m.top) && m.top >= 0 ? { type: 'scroll', top: m.top } : null;
    if (m.type !== 'action' || typeof m.actionId !== 'string' || !ACTION_ID.test(m.actionId)) return null;
    let values: Record<string, unknown> | undefined;
    if (m.values !== null && m.values !== undefined) {
      if (typeof m.values !== 'object' || Array.isArray(m.values)) return null;
      let text: string;
      try { text = JSON.stringify(m.values); } catch { return null; }
      if (text.length > MAX_VALUES_BYTES) return null;
      values = JSON.parse(text) as Record<string, unknown>;
    }
    return { type: 'action', actionId: m.actionId, values };
  }
</script>

<script lang="ts">
  /**
   * A program's HTML page, in an iframe with an opaque origin (`sandbox="allow-scripts"` and nothing else — no same-origin, forms,
   * popups or navigation of this window). The only way out is the port of the document the window put there (frame-life.ts), in the
   * shapes `readFrameMessage` accepts (an action, a link the user followed, its height, its scroll position). An action goes to `onaction`, which sends it to the
   * emitter like a button press; without one the page answers nothing. A page that leaves its frame is put back once, then taken down.
   */
  import { onMount, untrack } from 'svelte';
  import { originOf } from '$lib/stores/link-open.svelte';
  import { followPageLink, notNow, type LinkOutcome } from './page-links';
  import { FrameLife, LAST_WORD_MS, STILL_THERE_MS } from './frame-life';

  interface Props {
    html: string;
    title: string;
    /** Pushed into the page (`beagle.data`). */
    data?: Record<string, unknown>;
    /** Sends an action the page raised; resolves to a refusal in words, or null. */
    onaction?: (actionId: string, values: Record<string, unknown> | undefined) => Promise<string | null>;
    /** Takes the height it is given, not its content's. */
    fill?: boolean;
  }

  let { html, title, data, onaction, fill = false }: Props = $props();

  let iframe = $state<HTMLIFrameElement | null>(null);
  /** Null until the page has reported its height once; drawn at 160px until then. */
  let height = $state<number | null>(null);
  let error = $state<string | null>(null);
  /** The last link the user followed. */
  let link = $state<LinkOutcome | null>(null);
  const actions = allowance();
  const links = allowance();

  const life = new FrameLife();
  /** The page left twice: its frame is taken down. */
  let left = $state(false);
  // Only a new `html` changes the page; other data is pushed. A new `html` is swapped into the running page
  // when it can be (swapsInPlace), and otherwise reloads it, back at the scroll position the user left it at.
  // The first document is set before the frame is first drawn, so it loads once and never as an empty page.
  let srcdoc = $state(untrack(() => frameDocument(html, life.key)));
  /** Plain: the html the frame shows (or is loading), whether its document has loaded, where it was scrolled. */
  let shownHtml: string = untrack(() => html);
  let loaded = false;
  let scrollTop = 0;
  /** The frame's window when its document spoke: another one means the frame was moved in this window's own document. */
  let frameWindow: Window | null = null;
  let asked: ReturnType<typeof setTimeout> | undefined;
  /** Numbers the questions, so a late answer to an earlier one does not stand for the last. */
  let question = 0;

  /** The user was in the page when the window put another in its place: they still are. */
  let wasWithin = false;

  function open(key: string, keepFocus = true) {
    clearTimeout(asked);
    wasWithin = keepFocus && frameFocus.holds(iframe);
    loaded = false;
    left = false;
    srcdoc = frameDocument(shownHtml, key);
  }

  $effect(() => {
    const next = html;
    untrack(() => {
      if (next === shownHtml) return;
      const prior = shownHtml;
      shownHtml = next;
      if (loaded && life.state === 'live' && swapsInPlace(prior) && swapsInPlace(next)) life.tell({ type: 'html', html: next });
      else {
        link = null;
        open(life.openFresh());
      }
    });
  });
  const pageData = $derived.by(() => {
    const { html: _html, ...rest } = data ?? {};
    return rest;
  });

  function push() {
    if (data) life.tell({ type: 'data', data: $state.snapshot(pageData) });
  }

  $effect(() => {
    void pageData;
    push();
  });

  $effect(() => {
    const frame = iframe;
    if (!frame) return;
    const unguard = frameFocus.guard(frame, (allowed) => life.tell({ type: 'keys', allowed }), (press) => life.tell({ type: 'press', ...press }));
    if (wasWithin) frameFocus.enter(frame);
    wasWithin = false;
    return unguard;
  });

  function gone() {
    clearTimeout(asked);
    const moved = !!iframe && iframe.contentWindow !== frameWindow;
    // A page that left does not get the keyboard back by itself: the user may be typing elsewhere by the time it is there.
    if (life.gone(moved) === 'again') open(life.open(), moved);
    else left = true;
  }

  /** Asks the page whether it is still there (frame-life.ts). */
  function check() {
    clearTimeout(asked);
    if (!life.doubtful) return;
    asked = setTimeout(() => (asked = setTimeout(gone, LAST_WORD_MS)), STILL_THERE_MS);
    life.tell({ type: 'there', n: ++question });
  }

  function onLoad() {
    loaded = true;
    life.loaded();
    if (scrollTop > 0) life.tell({ type: 'scroll', top: scrollTop });
    check();
  }

  /** What a page may send of one kind; the user's links do not wait for its actions. */
  function allowance(): () => boolean {
    let tokens = ACTION_BURST;
    let refilled = Date.now();
    return () => {
      const now = Date.now();
      tokens = Math.min(ACTION_BURST, tokens + ((now - refilled) / 1000) * ACTION_PER_SECOND);
      refilled = now;
      if (tokens < 1) return false;
      tokens -= 1;
      return true;
    };
  }

  async function onPage(port: MessagePort, raw: unknown) {
    if (!life.speaks(port)) return;
    const m = readFrameMessage(raw);
    if (!m) return;
    if (m.type === 'gone') return gone();
    if (m.type === 'here') {
      if (m.n === question) clearTimeout(asked);
      return;
    }
    if (m.type === 'pressed') return iframe ? frameFocus.pressed(iframe, m.age) : undefined;
    if (m.type === 'focused') return iframe ? frameFocus.arrived(iframe) : undefined;
    if (m.type === 'loaded') {
      life.saidLoaded();
      return check();
    }
    if (m.type === 'height') {
      const next = nextFrameHeight(height, m.height);
      if (next !== height) height = next;
      return;
    }
    if (m.type === 'scroll') {
      scrollTop = m.top;
      return;
    }
    if (m.type === 'link') {
      if (iframe) link = links() ? await followPageLink(m, originOf(iframe)) : notNow(m);
      return;
    }
    if (m.type !== 'action' || !onaction || !actions()) return;
    error = await onaction(m.actionId, m.values);
  }

  onMount(() => {
    const onHello = (event: MessageEvent) => {
      if (!iframe || event.source !== iframe.contentWindow) return;
      const m = event.data as { beagle?: unknown; type?: unknown; key?: unknown } | null;
      const port = event.ports[0];
      if (!port || m?.beagle !== 1 || m.type !== 'hello') return;
      // The frame was moved in this window's own document, which loads the document it had once more.
      if (life.state === 'live' && m.key === life.key && iframe.contentWindow !== frameWindow) return gone();
      if (!life.hello(m.key, port)) return;
      frameWindow = iframe.contentWindow;
      port.onmessage = (e) => void onPage(port, e.data);
      // Chromium tells when the document is gone.
      port.addEventListener('close', () => { if (life.speaks(port)) gone(); });
      push();
      frameFocus.fresh(iframe);
      // A small page can be done loading before its first word is read here.
      if (loaded && scrollTop > 0) life.tell({ type: 'scroll', top: scrollTop });
      check();
    };
    window.addEventListener('message', onHello);
    return () => {
      window.removeEventListener('message', onHello);
      clearTimeout(asked);
      life.end();
    };
  });
</script>

{#if left}
  <div class="left" role="status" data-testid="frame-left">
    <p>This page left or reloaded itself twice within a few seconds, so it was closed.</p>
    <button type="button" onclick={() => open(life.openFresh())}>Show the page again</button>
  </div>
{:else}
  <!-- A screen reader can move the focus into a frame by ways nobody can tell from the page's own; this one is always the user's. -->
  <div class="way-in">
    <button type="button" class="go-in" data-testid="frame-go-in" aria-label={`Go into the page: ${title}`}
      onclick={() => iframe && frameFocus.enter(iframe)}>Go into the page</button>
  </div>
  <!-- A new frame for each load the window starts (each has a key of its own). -->
  {#key srcdoc}
    <iframe bind:this={iframe} {title} sandbox="allow-scripts" {srcdoc} class:fill
      referrerpolicy="no-referrer" style:height={fill ? null : `${height ?? 160}px`} onload={onLoad}></iframe>
  {/key}
{/if}
{#if link}
  <div class="link" class:error={!link.opened} role={link.opened ? 'status' : 'alert'} data-testid="frame-link">
    {link.opened ? 'Opened' : 'Not opened:'}{' '}<span class="address">{link.address}</span>{#if link.why}{'. '}{link.why}{/if}
  </div>
{/if}
{#if error}<div class="error" role="alert">{error}</div>{/if}

<style>
  /* The page's own document is the panel's one scroller: the frame is as tall as its content up to the cap its
     container sets (`--surface-frame-max`; SurfaceCard), or shrinks to the room a fixed box leaves it (a flex
     item there: the agent carousel), and the page scrolls past that. */
  iframe {
    width: 100%;
    border: none;
    display: block;
    background: transparent;
    max-height: var(--surface-frame-max, 60vh);
    flex: 0 1 auto;
    min-height: 40px;
  }
  iframe.fill {
    flex: 1 1 0;
    max-height: none;
  }
  /* Seen while it has the focus; out of the layout, so the frame does not move. At the end of the line: a page's heading is at its start. */
  .way-in {
    position: relative;
    z-index: 1;
    flex: none;
    height: 0;
  }
  .go-in {
    position: absolute;
    top: 4px;
    right: 14px;
    padding: 1px 8px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    font-size: calc(11 * var(--px));
    cursor: pointer;
  }
  .go-in:hover {
    background: var(--bg-hover);
  }
  .go-in:focus {
    outline: 1px solid var(--accent);
    outline-offset: 1px;
  }
  .go-in:not(:focus) {
    width: 1px;
    height: 1px;
    padding: 0;
    border: 0;
    overflow: hidden;
    clip-path: inset(50%);
    white-space: nowrap;
  }
  .left {
    padding: 12px;
    color: var(--text-muted);
  }
  .link {
    flex: none;
    max-height: 5em;
    overflow: auto;
    padding: 4px 14px;
    color: var(--text-muted);
    font-size: calc(11 * var(--px));
  }
  .address {
    overflow-wrap: anywhere;
    user-select: text;
  }
  .error {
    padding: 4px 14px;
    color: var(--accent-red, #d66);
    font-size: calc(11 * var(--px));
  }
</style>
