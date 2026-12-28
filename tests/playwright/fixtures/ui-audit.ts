import type { Page } from '@playwright/test';

/**
 * What a person would call broken in a layout, measured from the page: a control they cannot reach, one drawn under
 * another, text cut without a way to read it, text over text, a target too small for a finger, something only a mouse
 * can use. It names no component, so a new screen is covered by being opened in `ui-configs.spec.ts`.
 *
 * It measures what is IN FRONT: with a dialog, a menu or a screen that fills the window open, only that (the work
 * behind it is measured when nothing covers it). A terminal's and an editor's own drawing (xterm, CodeMirror) is
 * theirs and is skipped.
 *
 * A control under a panel or a toast that has its own Close is not a fault: one press brings the control back.
 */
export type UiFaultRule =
  | 'window-scrolls'   // the page itself is wider or taller than the window
  | 'unreachable'      // a control outside the window, or clipped by a box that does not scroll
  | 'covered'          // a control whose middle is under something the user can neither close nor scroll away
  | 'text-over-text'   // two pieces of text drawn over each other
  | 'text-cut'         // text cut off at the side or the foot with no ellipsis
  | 'no-full-text'     // cut with an ellipsis or after so many lines, and no tooltip or label on it holds the whole
  | 'small-target'     // under 24 x 24 px in a touch configuration, and nearer to another target than WCAG 2.5.8 allows
  | 'mouse-only';      // looks clickable, and the keyboard cannot reach it (`data-no-tab`: its keys do the same, and it says so)

export interface UiFault { rule: UiFaultRule; what: string; detail: string }

/** `secret`: elements whose text must not reach a report (a selector); the fault is still reported. */
export async function auditUi(page: Page, opts: { touch?: boolean; secret?: string } = {}): Promise<UiFault[]> {
  return page.evaluate(({ touch, secret }) => {
    type Rect = { l: number; t: number; r: number; b: number };
    const faults: { rule: string; what: string; detail: string }[] = [];
    const seen = new Set<string>();
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    const CONTROL = 'button, a[href], input:not([type=hidden]), select, textarea, summary, [role=button], [role=menuitem], '
      + '[role=menuitemradio], [role=menuitemcheckbox], [role=tab], [role=option], [role=switch], [role=checkbox], [role=radio]';
    /** Inside these one item is in the tab order and the arrow keys reach the rest. What is inside such an item counts as reached with it. */
    const ROVING = '[role=menu], [role=menubar], [role=tablist], [role=listbox], [role=tree], [role=grid], [role=treegrid], '
      + '[role=radiogroup], [role=toolbar], [role=dialog] nav, [data-roving]';
    const SKIP = '.xterm, .cm-editor, [aria-hidden=true], [inert], .visually-hidden, .sr-only, .sk-visually-hidden';

    const name = (el: Element): string => {
      const id = el.getAttribute('data-testid');
      const cls = [...el.classList].filter((c) => !/^svelte-|^s-/.test(c)).slice(0, 2).join('.');
      const own = `${el.tagName.toLowerCase()}${id ? `[${id}]` : cls ? `.${cls}` : ''}`;
      const host = id ? null : el.parentElement?.closest('[data-testid]')?.getAttribute('data-testid');
      return host ? `${host} > ${own}` : own;
    };
    const text = (el: Element) => (secret && (el.closest(secret) || el.querySelector(secret))) ? '(not shown)' : (el.getAttribute('aria-label') || el.textContent || (el as HTMLInputElement).placeholder || '')
      .replace(/\s+/g, ' ').trim().slice(0, 60);
    const report = (rule: string, el: Element, detail: string) => {
      const what = name(el);
      const key = `${rule}|${what}|${rule === 'small-target' ? detail.split('px')[0] : detail.slice(0, 40)}`;
      if (seen.has(key)) return;
      seen.add(key);
      faults.push({ rule, what, detail: `"${text(el)}" ${detail}` });
    };
    const rectOf = (el: Element): Rect => { const r = el.getBoundingClientRect(); return { l: r.left, t: r.top, r: r.right, b: r.bottom }; };
    const shown = (el: Element) => {
      if (!el.checkVisibility({ opacityProperty: true, visibilityProperty: true } as CheckVisibilityOptions)) return false;
      const r = el.getBoundingClientRect();
      return r.width > 2 && r.height > 2;
    };

    /** The part of `el` a person can see, and whether a box that does not scroll (or the window) cuts it. */
    function visiblePart(el: Element): { rect: Rect | null; cut: string | null } {
      let r = rectOf(el);
      let cut: string | null = null;
      let position = getComputedStyle(el).position;
      for (let a = el.parentElement; a && a !== document.documentElement; a = a.parentElement) {
        const cs = getComputedStyle(a);
        const contains = cs.position !== 'static' || cs.transform !== 'none' || cs.contain.includes('paint');
        // A fixed or absolute element is not clipped by the boxes between it and its containing block.
        if (position === 'fixed' && cs.transform === 'none' && !cs.contain.includes('paint')) continue;
        if (position === 'absolute' && !contains) continue;
        const box = rectOf(a);
        const before = r;
        for (const axis of ['x', 'y'] as const) {
          const o = axis === 'x' ? cs.overflowX : cs.overflowY;
          if (o === 'visible') continue;
          const [lo, hi] = axis === 'x' ? (['l', 'r'] as const) : (['t', 'b'] as const);
          if (r[lo] >= box[lo] - 2 && r[hi] <= box[hi] + 2) continue;
          if (o === 'auto' || o === 'scroll') {
            // Scrolled away is reachable; what matters from here out is the scroller itself.
            if (r[hi] <= box[lo] || r[lo] >= box[hi]) return { rect: null, cut };
          } else {
            const lost = Math.max(box[lo] - before[lo], before[hi] - box[hi]);
            cut ??= `${Math.round(lost)}px cut by ${name(a)}`;
          }
          r = { ...r, [lo]: Math.max(r[lo], box[lo]), [hi]: Math.min(r[hi], box[hi]) };
        }
        position = cs.position;
      }
      const lost = Math.max(-r.l, -r.t, r.r - vw, r.b - vh);
      if (lost > 2) cut ??= `${Math.round(lost)}px outside the ${vw}x${vh} window`;
      r = { l: Math.max(r.l, 0), t: Math.max(r.t, 0), r: Math.min(r.r, vw), b: Math.min(r.b, vh) };
      // Under 2 px its middle is less than one pixel from the edge, and the browser's rounding decides who is hit there.
      return { rect: r.r - r.l > 2 && r.b - r.t > 2 ? r : null, cut };
    }

    // ---- what is in front ----
    // The last dialog or menu that is really on top: its own middle is its own.
    const layers = [...document.querySelectorAll('[aria-modal=true], dialog[open], [role=menu], [role=dialog]')].filter((e) => {
      if (!shown(e)) return false;
      const r = e.getBoundingClientRect();
      const at = document.elementFromPoint(Math.min(vw - 2, Math.max(1, (r.left + r.right) / 2)), Math.min(vh - 2, Math.max(1, (r.top + r.bottom) / 2)));
      return !!at && e.contains(at);
    });
    // Or a screen laid over the whole window: a terminal opened on the phone, over the list it came from.
    const filling = () => {
      let found: Element | null = null;
      for (let a = document.elementFromPoint(vw / 2, vh / 2); a && a !== document.body; a = a.parentElement) {
        const r = rectOf(a);
        if (getComputedStyle(a).position === 'fixed' && r.l <= 1 && r.t <= 1 && r.r >= vw - 1 && r.b >= vh - 1) found ??= a;
      }
      return found;
    };
    const scope: Element = layers[layers.length - 1] ?? filling() ?? document.body;
    const all = <T extends Element>(sel: string) => [...scope.querySelectorAll<T>(sel)].filter((e) => !e.closest(SKIP) && shown(e));

    const root = document.scrollingElement ?? document.documentElement;
    if (root.scrollWidth > vw + 1) faults.push({ rule: 'window-scrolls', what: 'window', detail: `${root.scrollWidth}px of content in ${vw}px of width` });
    if (root.scrollHeight > vh + 1) faults.push({ rule: 'window-scrolls', what: 'window', detail: `${root.scrollHeight}px of content in ${vh}px of height` });
    // The front layer itself: a card taller than the window has its top or bottom out of reach.
    if (scope !== document.body) {
      const { cut } = visiblePart(scope);
      if (cut) report('unreachable', scope, `the whole layer: ${cut}`);
    }

    // ---- controls ----
    const controls = all<HTMLElement>(CONTROL);
    const CLOSE = '[data-panel-close], [aria-label^="Close" i], [title^="Close" i], [aria-label^="Dismiss" i], [title^="Dismiss" i]';
    /** The boxes `top` is laid in over `el`: positioned, and not holding `el` themselves. */
    const laidOver = (top: Element, el: Element) => {
      const boxes: Element[] = [];
      for (let a: Element | null = top; a && !a.contains(el); a = a.parentElement) {
        if (['fixed', 'absolute', 'sticky'].includes(getComputedStyle(a).position)) boxes.push(a);
      }
      return boxes;
    };
    /** Whether the user can take `top` off `el`: a tooltip (it goes with the pointer), a box with a Close of its own, or
     *  one that `el` scrolls out from under. */
    const movable = (top: Element, el: Element) => !!top.closest('[role=tooltip]') || laidOver(top, el).some((box) => {
      if (getComputedStyle(box).position !== 'sticky') return [...box.querySelectorAll(CLOSE)].some(shown);
      for (let a = box.parentElement; a; a = a.parentElement) {
        const o = getComputedStyle(a).overflowY;
        if (o === 'auto' || o === 'scroll') return a.contains(el) && a.scrollHeight > a.clientHeight + 1;
      }
      return false;
    });
    /** One of a set the arrow keys move in: it, or the row it is on, has a twin that holds the set's place in the tab order. */
    const roves = (el: Element) => {
      for (let a = el.closest('[tabindex="-1"]'); a && a !== scope; a = a.parentElement?.closest('[tabindex="-1"]') ?? null) {
        const own = name(a);
        if ([...scope.querySelectorAll('[tabindex="0"]')].some((twin) => name(twin) === own)) return true;
      }
      return false;
    };
    /** The one button of a card, laid over all of it beside its text (DockOpen): it does the card's click and says its name. */
    const coverButton = (card: Element) => [...card.children].find((c) => {
      if (c.tagName !== 'BUTTON' || getComputedStyle(c).position !== 'absolute') return false;
      const [over, whole] = [rectOf(c), rectOf(card)];
      return over.l <= whole.l + 2 && over.t <= whole.t + 2 && over.r >= whole.r - 2 && over.b >= whole.b - 2;
    });
    const small: { el: HTMLElement; hit: DOMRect }[] = [];
    const targets: { el: HTMLElement; hit: DOMRect }[] = [];
    for (const el of controls) {
      const { rect, cut } = visiblePart(el);
      if (cut) report('unreachable', el, cut);
      if (rect && !cut) {
        const x = (rect.l + rect.r) / 2;
        const y = (rect.t + rect.b) / 2;
        const top = document.elementFromPoint(x, y);
        const label = (el as HTMLInputElement).labels?.[0];
        if (top && !el.contains(top) && !top.contains(el) && !label?.contains(top) && getComputedStyle(el).pointerEvents !== 'none'
          && !movable(top, el)) {
          const strip = Math.min(rect.r - rect.l, rect.b - rect.t);
          report('covered', el, `under ${name(top)}${strip < 8 ? `, ${strip.toFixed(1)}px of it showing` : ''}`);
        }
      }
      if (touch && !(el as HTMLButtonElement).disabled) {
        const hit = (el as HTMLInputElement).labels?.[0]?.getBoundingClientRect() ?? el.getBoundingClientRect();
        const inline = getComputedStyle(el).display === 'inline';
        const undersized = hit.width < 23.5 || hit.height < 23.5;
        // A control may take presses beyond its drawing (an ::after around it), so a small one is pressed 11 px out.
        const cx = (hit.left + hit.right) / 2;
        const cy = (hit.top + hit.bottom) / 2;
        const takes = (dx: number, dy: number) => { const at = document.elementFromPoint(cx + dx, cy + dy); return !!at && el.contains(at); };
        if (!cut && rect) targets.push({ el, hit });
        if (!inline && !cut && rect && undersized && !(takes(-11, 0) && takes(11, 0) && takes(0, -11) && takes(0, 11))) small.push({ el, hit });
      }
      if (el.tabIndex < 0 && !(el as HTMLButtonElement).disabled && !el.closest(ROVING) && !el.matches('[data-no-tab]') && !roves(el)) {
        report('mouse-only', el, 'not in the tab order');
      }
    }
    // WCAG 2.5.8's spacing: a small target is fine while the 24 px circle on it meets no other target, nor another small one's circle.
    for (const { el, hit } of small) {
      const cx = (hit.left + hit.right) / 2;
      const cy = (hit.top + hit.bottom) / 2;
      const near = targets.find((o) => {
        if (o.el === el || el.contains(o.el)) return false;
        const dx = Math.max(o.hit.left - cx, 0, cx - o.hit.right);
        const dy = Math.max(o.hit.top - cy, 0, cy - o.hit.bottom);
        if (Math.hypot(dx, dy) < 12) return true;
        return small.some((s) => s.el === o.el) && Math.hypot((o.hit.left + o.hit.right) / 2 - cx, (o.hit.top + o.hit.bottom) / 2 - cy) < 24;
      });
      if (near) report('small-target', el, `${Math.round(hit.width)}x${Math.round(hit.height)}px, next to ${name(near.el)}`);
    }
    for (const el of all<HTMLElement>('*')) {
      // tabindex -1 is no way in for the keyboard: a list or a panel has it only to take the focus itself.
      if (getComputedStyle(el).cursor !== 'pointer' || el.closest(`${CONTROL}, label, [tabindex]:not([tabindex="-1"]), [data-no-tab], ${ROVING}`)) continue;
      if (roves(el) || coverButton(el)) continue;
      if (el.parentElement && getComputedStyle(el.parentElement).cursor === 'pointer') continue;
      if (el.querySelector('.xterm textarea')) continue; // a click on a terminal's frame puts the keys in it, as Tab does
      report('mouse-only', el, 'a pointer cursor and no focusable control');
    }

    // ---- text ----
    const pieces: { el: Element; layer: Element | null; r: DOMRect }[] = [];
    const layerOf = (el: Element): Element | null => {
      for (let a: Element | null = el; a; a = a.parentElement) {
        const p = getComputedStyle(a).position;
        if (p === 'fixed' || p === 'absolute' || p === 'sticky') return a;
      }
      return null;
    };
    for (const el of all<HTMLElement>('*')) {
      const own = [...el.childNodes].filter((n) => n.nodeType === Node.TEXT_NODE && n.textContent!.trim() !== '');
      if (own.length === 0) continue;
      const cs = getComputedStyle(el);
      const clips = (o: string) => o === 'hidden' || o === 'clip';
      const wide = clips(cs.overflowX) && el.clientWidth > 0 && el.scrollWidth > el.clientWidth + 1;
      // Half a line: a tight line box cuts a px or two of an empty descender, which is no text lost.
      const tall = clips(cs.overflowY) && el.clientHeight > 0 && el.scrollHeight > el.clientHeight + (parseFloat(cs.lineHeight) || parseFloat(cs.fontSize)) / 2;
      if (wide || tall) {
        const lost = wide ? `${el.scrollWidth}px of text in ${el.clientWidth}px` : `${el.scrollHeight}px of text in ${el.clientHeight}px of height`;
        if ((wide && cs.textOverflow === 'ellipsis') || cs.webkitLineClamp !== 'none') {
          const plain = (s: string | null) => (s ?? '').replace(/\s+/g, ' ').trim().toLowerCase();
          // A name already shortened in its middle: the pieces on both sides of the "…", in their order.
          const parts = plain(el.textContent).split('…');
          const holds = (s: string | null) => {
            let at = 0;
            return parts.every((piece) => { const i = plain(s).indexOf(piece, at); at = i + piece.length; return i >= 0; });
          };
          let ok = false;
          for (let i = 0, n: Element | null = el; i < 4 && n; i++, n = n.parentElement) {
            ok ||= holds(n.getAttribute('title')) || holds(n.getAttribute('aria-label'));
            ok ||= holds(coverButton(n)?.getAttribute('aria-label') ?? null);
          }
          if (!ok) report('no-full-text', el, lost);
        } else report('text-cut', el, lost);
      }
      const { rect } = visiblePart(el);
      if (!rect) continue;
      const range = document.createRange();
      const layer = layerOf(el);
      for (const n of own) {
        range.selectNodeContents(n);
        for (const r of range.getClientRects()) {
          const c = new DOMRect(Math.max(r.left, rect.l), Math.max(r.top, rect.t), 0, 0);
          c.width = Math.min(r.right, rect.r) - c.left;
          c.height = Math.min(r.bottom, rect.b) - c.top;
          if (c.width > 3 && c.height > 3) pieces.push({ el, layer, r: c });
        }
      }
    }
    // From the top down, so each piece meets only those that start above its foot, however many there are.
    pieces.sort((a, b) => a.r.top - b.r.top);
    for (let i = 0; i < pieces.length; i++) {
      for (let j = i + 1; j < pieces.length && pieces[j].r.top < pieces[i].r.bottom; j++) {
        const a = pieces[i];
        const b = pieces[j];
        if (a.el === b.el || a.layer !== b.layer) continue;
        const w = Math.min(a.r.right, b.r.right) - Math.max(a.r.left, b.r.left);
        const h = Math.min(a.r.bottom, b.r.bottom) - Math.max(a.r.top, b.r.top);
        // Line boxes of tight lines touch by a few px without the glyphs meeting.
        if (w > 4 && h > Math.min(a.r.height, b.r.height) * 0.5) report('text-over-text', a.el, `with ${name(b.el)} "${text(b.el)}"`);
      }
    }
    return faults as { rule: UiFaultRule; what: string; detail: string }[];
  }, { touch: opts.touch === true, secret: opts.secret ?? '' });
}
