// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { menuKeys } from './menu-keys';

function menu(close = vi.fn()) {
  const el = document.createElement('div');
  el.setAttribute('role', 'menu');
  el.innerHTML = '<button role="menuitem">a</button><button role="menuitem" disabled>b</button>'
    + '<button role="menuitemcheckbox">c</button><div>note</div><button role="menuitemradio">d</button>';
  document.body.append(el);
  const action = menuKeys(el, { close });
  const press = (key: string) => {
    const e = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
    (document.activeElement ?? el).dispatchEvent(e);
    return e;
  };
  return { el, action, press, close, at: () => document.activeElement?.textContent };
}

afterEach(() => { document.body.innerHTML = ''; });

describe('menuKeys', () => {
  it('focuses the first item as the menu opens, and the arrows go round every enabled kind of item', () => {
    const m = menu();
    expect(m.at()).toBe('a');
    for (const want of ['c', 'd', 'a']) { m.press('ArrowDown'); expect(m.at()).toBe(want); }
    m.press('ArrowUp');
    expect(m.at()).toBe('d');
    m.press('Home');
    expect(m.at()).toBe('a');
    m.press('End');
    expect(m.at()).toBe('d');
  });

  it('closes on Escape, which goes no further', () => {
    const m = menu();
    const outer = vi.fn();
    document.body.addEventListener('keydown', outer);
    expect(m.press('Escape').defaultPrevented).toBe(true);
    expect(m.close).toHaveBeenCalledTimes(1);
    expect(outer).not.toHaveBeenCalled();
    document.body.removeEventListener('keydown', outer);
  });

  it('leaves other keys alone, and listens to nothing once it is gone', () => {
    const m = menu();
    expect(m.press('x').defaultPrevented).toBe(false);
    m.action.destroy();
    m.press('Escape');
    expect(m.close).not.toHaveBeenCalled();
  });
});
