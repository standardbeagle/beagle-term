/**
 * Draws a finished block's text (screen-text.ts) into its `<pre>`: one node per piece and nothing else.
 *
 * Plain DOM, not a component's `{#each}`: a long output has thousands of pieces, and each one cost a handful of
 * marker nodes, effects and listeners of its own, which made an ended program the largest thing in the window. A
 * link is found from the event instead (`linkAt`), so the block needs one listener however many links it holds.
 */

import type { TextPiece } from './screen-text';

const drawn = new WeakMap<Element, TextPiece[]>();
const links = new WeakMap<Element, TextPiece>();

/** Same text in the same pieces. What is a link follows from the text, so only the colours can differ. */
function sameText(a: TextPiece[], b: TextPiece[]): boolean {
  return a.length === b.length
    && a.every((p, i) => p.text === b[i].text && !p.wrap === !b[i].wrap && !p.style === !b[i].style);
}

/** Draws `pieces` into `pre`. The same text again (another theme) keeps its nodes, and with them the user's selection. */
export function drawPieces(pre: HTMLElement, pieces: TextPiece[]): void {
  const before = drawn.get(pre);
  drawn.set(pre, pieces);
  if (before && pre.childNodes.length === pieces.length && sameText(before, pieces)) {
    let node = pre.firstChild;
    pieces.forEach((piece, i) => {
      if (piece.style !== before[i].style) (node as HTMLElement).style.cssText = piece.style;
      node = node!.nextSibling;
    });
    return;
  }

  const doc = pre.ownerDocument;
  const all = doc.createDocumentFragment();
  // Copies of one element share its parsed style in the browser; a long output has few styles and many runs.
  const spans = new Map<string, HTMLElement>();
  for (const piece of pieces) {
    if (!piece.wrap && !piece.href && !piece.path && !piece.style) {
      all.append(doc.createTextNode(piece.text));
      continue;
    }
    let el: HTMLElement;
    if (piece.wrap) {
      el = doc.createElement('span');
      el.className = 'pty-wrap';
    } else if (piece.href || piece.path) {
      el = doc.createElement('a');
      el.setAttribute('href', piece.href ?? `file://${piece.path!.path}`);
      el.setAttribute('draggable', 'false');
      if (!piece.href) {
        el.className = 'pty-path';
        el.title = `Open ${piece.path!.path}`;
      }
      if (piece.style) el.style.cssText = piece.style;
      links.set(el, piece);
    } else {
      let span = spans.get(piece.style);
      if (!span) {
        span = doc.createElement('span');
        span.style.cssText = piece.style;
        spans.set(piece.style, span);
      }
      el = span.cloneNode(false) as HTMLElement;
    }
    el.append(piece.text);
    all.append(el);
  }
  pre.replaceChildren(all);
}

/** The link an event in the text landed on. */
export function linkAt(event: Event): { el: HTMLElement; piece: TextPiece } | null {
  const el = event.target instanceof Element ? event.target.closest<HTMLElement>('a') : null;
  const piece = el && links.get(el);
  return piece ? { el, piece } : null;
}
