/**
 * The keyboard of a menu drawn in place (`use:menuKeys` on the `role="menu"` element): the first item takes focus as
 * it opens, the arrows, Home and End move between items and scroll the one they reach into view, and Escape closes
 * it. The caller's `close` puts the focus back on the button that opened it.
 */
export interface MenuKeysOptions {
  close: () => void;
}

const ITEMS = '[role="menuitem"], [role="menuitemcheckbox"], [role="menuitemradio"]';

export function menuKeys(menu: HTMLElement, options: MenuKeysOptions) {
  let current = options;
  const items = () => [...menu.querySelectorAll<HTMLElement>(ITEMS)].filter((i) => !(i as HTMLButtonElement).disabled);

  function onKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      current.close();
      return;
    }
    const list = items();
    if (list.length === 0) return;
    const at = list.indexOf(document.activeElement as HTMLElement);
    let next: number;
    switch (e.key) {
      case 'ArrowDown': next = (at + 1) % list.length; break;
      case 'ArrowUp': next = (at <= 0 ? list.length : at) - 1; break;
      case 'Home': next = 0; break;
      case 'End': next = list.length - 1; break;
      default: return;
    }
    e.preventDefault();
    e.stopPropagation();
    list[next].focus();
  }

  menu.addEventListener('keydown', onKeydown);
  items()[0]?.focus();
  return {
    update(next: MenuKeysOptions) { current = next; },
    destroy() { menu.removeEventListener('keydown', onKeydown); }
  };
}
