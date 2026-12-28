/**
 * A turning mark that is scrolled or clipped out of view stands still.
 *
 * Chromium keeps moving a mark nobody can see: a transform animation on the compositor makes a frame for the renderer
 * and the graphics process whether or not its element is inside the visible part of its scroller. A dock taller than
 * the window, or a transcript scrolled past its working blocks, paid for every one of them.
 *
 * Only the movement stops (global.css pauses `[data-out-of-view]`). The mark keeps following its state: colour, shape
 * and label are drawn as ever, so what scrolls in is right in its first frame, and turns on from the angle it held.
 * Until the browser has said where a mark is, it turns.
 */
import type { Attachment } from 'svelte/attachments';

const ATTRIBUTE = 'data-out-of-view';
let observer: IntersectionObserver | null = null;
/** A report already on its way when a mark stops turning may still be delivered (WebKit): it must not hold its next
    animation, the needs-you pulse, for good. */
const watched = new WeakSet<Element>();

/** `{@attach turnInView}` on the element whose animation (or whose ::before's) turns. */
export const turnInView: Attachment<Element> = (el) => {
  if (typeof IntersectionObserver === 'undefined') return;
  // Entries come in order, so an element that left and came back within one delivery ends as it is now.
  observer ??= new IntersectionObserver((entries) => {
    for (const entry of entries) if (watched.has(entry.target)) entry.target.toggleAttribute(ATTRIBUTE, !entry.isIntersecting);
  });
  const watching = observer;
  watched.add(el);
  watching.observe(el);
  return () => {
    watched.delete(el);
    watching.unobserve(el);
    el.removeAttribute(ATTRIBUTE);
  };
};
