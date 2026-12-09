/**
 * Moves an element to `document.body` for its lifetime, so a popover escapes every ancestor that
 * would clip it or capture `position: fixed` (overflow, transform, contain). Svelte still owns it:
 * the node is removed when the component that rendered it is destroyed.
 */
export function portal(node: HTMLElement, target: HTMLElement = document.body) {
  // Moving a node blurs whatever inside it has the focus, and a child's effects run before this
  // action: a menu that focused its first item as it mounted (ContextMenu) lost it here, the focus
  // stayed on the button that opened it, and Escape never reached the menu. Keep it where it was.
  const active = document.activeElement;
  target.appendChild(node);
  if (active instanceof HTMLElement && node.contains(active) && document.activeElement !== active) {
    active.focus({ preventScroll: true });
  }
  return {
    destroy() {
      node.remove();
    }
  };
}
