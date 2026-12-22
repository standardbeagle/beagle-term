import type { Page } from '@playwright/test';

/**
 * What a person would call broken in a layout, measured from the page: a control they cannot reach, one drawn under
 * another, text cut without a way to read it, text over text, a target too small for a finger, something only a mouse
 * can use. It names no component, so a new screen is covered by being opened in `ui-configs.spec.ts`.
 *
 * It measures what is IN FRONT: with a dialog or a menu open, only that (the work behind it is measured when nothing
 * covers it). A terminal's and an editor's own drawing (xterm, CodeMirror) is theirs and is skipped.
 */
export type UiFaultRule =
  | 'window-scrolls'   // the page itself is wider or taller than the window
  | 'unreachable'      // a control outside the window, or clipped by a box that does not scroll
  | 'covered'          // a control whose middle is under something else
  | 'text-over-text'   // two pieces of text drawn over each other
  | 'text-cut'         // text cut off with no ellipsis
  | 'no-full-text'     // cut with an ellipsis, and neither a tooltip nor a label holds the whole
  | 'small-target'     // under 24 x 24 px in a touch configuration (WCAG 2.5.8)
  | 'mouse-only';      // looks clickable, and the keyboard cannot reach it

export interface UiFault { rule: UiFaultRule; what: string; detail: string }

export async function auditUi(page: Page, opts: { touch?: boolean } = {}): Promise<UiFault[]> {
  return page.evaluate(({ touch }) => {
    type Rect = { l: number; t: number; r: number; b: number };
    const faults: { rule: string; what: string; detail: string }[] = [];
    const seen = new Set<string>();
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    const CONTROL = 'button, a[href], input:not([type=hidden]), select, textarea, summary, [role=button], [role=menuitem], '
      + '[role=menuitemradio], [role=menuitemcheckbox], [role=tab], [role=option], [role=switch], [role=checkbox], [role=radio]';
    /** Inside these one item is in the tab order and the arrow keys reach the rest. */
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
    const text = (el: Element) => (el.getAttribute('aria-label') || el.textContent || (el as HTMLInputElement).placeholder || '')
      .replace(/\s+/g, ' ').trim().slice(0, 60);
    const report = (rule: string, el: Element, detail: string) => {
      const what = name(el);
      const key = `${rule}|${what}|${rule === 'small-target' ? '' : detail.slice(0, 40)}`;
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
      return { rect: r.r - r.l > 1 && r.b - r.t > 1 ? r : null, cut };
    }

    // ---- what is in front ----
    // The last dialog or menu that is really on top: its own middle is its own.
    const layers = [...document.querySelectorAll('[aria-modal=true], dialog[open], [role=menu], [role=dialog]')].filter((e) => {
      if (!shown(e)) return false;
      const r = e.getBoundingClientRect();
      const at = document.elementFromPoint(Math.min(vw - 2, Math.max(1, (r.left + r.right) / 2)), Math.min(vh - 2, Math.max(1, (r.top + r.bottom) / 2)));
      return !!at && e.contains(at);
    });
    const scope: Element = layers[layers.length - 1] ?? document.body;
    const all = <T extends Element>(sel: string) => [...scope.querySelectorAll<T>(sel)].filter((e) => !e.closest(SKIP) && shown(e));

    const root = document.scrollingElement ?? document.documentElement;
    if (root.scrollWidth > vw + 1) faults.push({ rule: 'window-scrolls', what: 'window', detail: `${root.scrollWidth}px of content in ${vw}px` });
    // The front layer itself: a card taller than the window has its top or bottom out of reach.
    if (scope !== document.body) {
      const { cut } = visiblePart(scope);
      if (cut) report('unreachable', scope, `the whole layer: ${cut}`);
    }

    // ---- controls ----
    for (const el of all<HTMLElement>(CONTROL)) {
      const { rect, cut } = visiblePart(el);
      if (cut) report('unreachable', el, cut);
      if (rect && !cut) {
        const x = (rect.l + rect.r) / 2;
        const y = (rect.t + rect.b) / 2;
        const top = document.elementFromPoint(x, y);
        const label = (el as HTMLInputElement).labels?.[0];
        if (top && !el.contains(top) && !top.contains(el) && !label?.contains(top) && getComputedStyle(el).pointerEvents !== 'none') {
          report('covered', el, `under ${name(top)}`);
        }
      }
      if (touch && !(el as HTMLButtonElement).disabled) {
        const hit = (el as HTMLInputElement).labels?.[0]?.getBoundingClientRect() ?? el.getBoundingClientRect();
        const inline = getComputedStyle(el).display === 'inline';
        const small = hit.width < 23.5 || hit.height < 23.5;
        // A control may take presses beyond its drawing (an ::after around it), so a small one is pressed 11 px out.
        const cx = (hit.left + hit.right) / 2;
        const cy = (hit.top + hit.bottom) / 2;
        const takes = (dx: number, dy: number) => { const at = document.elementFromPoint(cx + dx, cy + dy); return !!at && el.contains(at); };
        if (!inline && !cut && rect && small && !(takes(-11, 0) && takes(11, 0) && takes(0, -11) && takes(0, 11))) {
          report('small-target', el, `${Math.round(hit.width)}x${Math.round(hit.height)}px`);
        }
      }
      if (el.tabIndex < 0 && !(el as HTMLButtonElement).disabled && !el.closest(ROVING) && !el.matches('[data-no-tab]')) {
        report('mouse-only', el, 'not in the tab order');
      }
    }
    for (const el of all<HTMLElement>('*')) {
      if (getComputedStyle(el).cursor !== 'pointer' || el.closest(`${CONTROL}, label, [tabindex], ${ROVING}`)) continue;
      if (el.parentElement && getComputedStyle(el.parentElement).cursor === 'pointer') continue;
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
      if (cs.overflowX !== 'visible' && cs.overflowX !== 'auto' && cs.overflowX !== 'scroll' && el.scrollWidth > el.clientWidth + 1 && el.clientWidth > 0) {
        if (cs.textOverflow === 'ellipsis' || cs.webkitLineClamp !== 'none') {
          const holds = (n: Element | null) => !!n && (!!n.getAttribute('title') || !!n.getAttribute('aria-label'));
          let n: Element | null = el;
          let ok = false;
          for (let i = 0; i < 4 && n; i++, n = n.parentElement) ok ||= holds(n);
          if (!ok) report('no-full-text', el, `${el.scrollWidth}px of text in ${el.clientWidth}px`);
        } else report('text-cut', el, `${el.scrollWidth}px of text in ${el.clientWidth}px`);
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
    for (let i = 0; i < pieces.length && pieces.length < 4000; i++) {
      for (let j = i + 1; j < pieces.length; j++) {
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
  }, { touch: opts.touch === true });
}
