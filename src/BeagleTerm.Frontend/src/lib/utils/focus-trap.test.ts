// @vitest-environment happy-dom
import { describe, it, expect, beforeEach } from 'vitest';
import { focusTrap } from './focus-trap';

/**
 * Our dialogs are plain <div role="dialog">, not <dialog showModal>, so without a trap
 * Tab walks straight out of the dialog into the page behind it. The trap wraps past both
 * ends and pulls focus back in when it lands outside.
 */
describe('focusTrap', () => {
  let outside: HTMLButtonElement;
  let first: HTMLInputElement;
  let middle: HTMLButtonElement;
  let last: HTMLButtonElement;
  let trap: HTMLDivElement;
  let destroy: () => void;

  function tab(target: EventTarget, shiftKey = false) {
    const event = new KeyboardEvent('keydown', { key: 'Tab', shiftKey, bubbles: true, cancelable: true });
    target.dispatchEvent(event);
    return event;
  }

  beforeEach(() => {
    document.body.innerHTML = '';
    outside = document.createElement('button');
    document.body.appendChild(outside);
    trap = document.createElement('div');
    trap.tabIndex = -1; // the real dialogs are focusable containers
    first = document.createElement('input');
    middle = document.createElement('button');
    last = document.createElement('button');
    trap.append(first, middle, last);
    document.body.appendChild(trap);
    // happy-dom reports no layout; offsetParent is null for everything, so the action's
    // visibility filter keeps only the active element. Make every item "visible" here.
    for (const el of [first, middle, last]) {
      Object.defineProperty(el, 'offsetParent', { get: () => trap, configurable: true });
    }
    destroy = focusTrap(trap).destroy;
  });

  it('wraps Tab from the last focusable back to the first', () => {
    last.focus();
    const event = tab(last);
    expect(event.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(first);
  });

  it('wraps Shift+Tab from the first focusable to the last', () => {
    first.focus();
    const event = tab(first, true);
    expect(event.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(last);
  });

  it('lets Tab move freely inside the trap', () => {
    first.focus();
    const event = tab(first);
    expect(event.defaultPrevented).toBe(false);
  });

  it('a Tab dispatched inside the trap while focus is outside still wraps to the first', () => {
    // The listener lives on the node, so a real Tab with focus outside never reaches it;
    // this pins the defensive branch for a programmatic focus steal mid-keydown.
    outside.focus();
    const inner = tab(trap);
    expect(inner.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(first);
  });

  it('wraps when focus sits on the container itself (clicked non-focusable text)', () => {
    // The container is focusable via tabindex="-1", and a click on non-focusable content
    // focuses IT. That state must wrap like an edge, or the browser walks to the page behind.
    trap.focus();
    const forward = tab(trap);
    expect(forward.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(first);

    trap.focus();
    const back = tab(trap, true);
    expect(back.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(last);
  });

  it('stops trapping after destroy', () => {
    destroy();
    last.focus();
    const event = tab(last);
    expect(event.defaultPrevented).toBe(false);
  });
});

describe('focusTrap gives focus back on close (spec v11 §3.6)', () => {
  beforeEach(() => {
    document.body.innerHTML = '';
  });

  function openDialog(fallback?: () => void) {
    const dialog = document.createElement('div');
    dialog.tabIndex = -1;
    const btn = document.createElement('button');
    dialog.appendChild(btn);
    document.body.appendChild(dialog);
    const action = focusTrap(dialog, { fallback });
    btn.focus();
    return {
      close() {
        action.destroy();
        dialog.remove();
      }
    };
  }

  it('returns focus to the element that had it when the dialog opened', async () => {
    const opener = document.createElement('button');
    document.body.appendChild(opener);
    opener.focus();
    const d = openDialog();
    d.close();
    await Promise.resolve();
    expect(document.activeElement).toBe(opener);
  });

  it('uses the fallback when the opener is gone', async () => {
    const opener = document.createElement('button');
    document.body.appendChild(opener);
    opener.focus();
    const target = document.createElement('input');
    document.body.appendChild(target);
    const d = openDialog(() => target.focus());
    opener.remove();
    d.close();
    await Promise.resolve();
    expect(document.activeElement).toBe(target);
  });

  it('leaves focus alone when the user had already moved it out of the dialog', async () => {
    const opener = document.createElement('button');
    const elsewhere = document.createElement('button');
    document.body.append(opener, elsewhere);
    opener.focus();
    const d = openDialog();
    elsewhere.focus();
    d.close();
    await Promise.resolve();
    expect(document.activeElement).toBe(elsewhere);
  });
});
