/**
 * Moves an element to `document.body` for its lifetime, so a popover escapes every ancestor that
 * would clip it or capture `position: fixed` (overflow, transform, contain). Svelte still owns it:
 * the node is removed when the component that rendered it is destroyed.
 */
export function portal(node: HTMLElement, target: HTMLElement = document.body) {
  target.appendChild(node);
  return {
    destroy() {
      node.remove();
    }
  };
}
