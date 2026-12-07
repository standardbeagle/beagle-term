/**
 * Keeps a full-screen view inside what the user can actually see. On Android Chrome the on-screen keyboard shrinks
 * the VISUAL viewport only (the layout viewport, which `position: fixed; inset: 0` is measured against, stays tall),
 * so a fixed view's compose box and key bar would sit under the keyboard. `mobile.html` asks for
 * `interactive-widget=resizes-content`, which makes Chrome resize the layout viewport instead; this covers the
 * browsers that ignore it, and a page the user has zoomed.
 *
 * Styles go through the CSSOM (the web host's CSP refuses style attributes from markup).
 */

export interface ViewportLike {
  height: number;
  offsetTop: number;
}

/** The fixed view's box for a visual viewport: its top and height in CSS px, or null to leave the stylesheet's. */
export function viewportBox(vv: ViewportLike | null | undefined, layoutHeight: number): { top: number; height: number } | null {
  if (!vv || !(vv.height > 0)) return null;
  // The whole layout viewport is visible: the stylesheet's `inset: 0` is already right.
  if (Math.abs(vv.height - layoutHeight) < 1 && Math.abs(vv.offsetTop) < 1) return null;
  return { top: Math.max(0, Math.round(vv.offsetTop)), height: Math.round(vv.height) };
}

/** Svelte action: sizes `node` (a `position: fixed` view) to the visual viewport as it changes. */
export function fitVisualViewport(node: HTMLElement) {
  const vv = typeof window === 'undefined' ? undefined : window.visualViewport;
  if (!vv) return {};
  const apply = () => {
    const box = viewportBox(vv, window.innerHeight);
    if (box) {
      node.style.top = `${box.top}px`;
      node.style.height = `${box.height}px`;
      node.style.bottom = 'auto';
    } else {
      node.style.top = '';
      node.style.height = '';
      node.style.bottom = '';
    }
  };
  apply();
  vv.addEventListener('resize', apply);
  vv.addEventListener('scroll', apply);
  return {
    destroy() {
      vv.removeEventListener('resize', apply);
      vv.removeEventListener('scroll', apply);
    }
  };
}
