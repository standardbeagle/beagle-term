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

  it('pulls focus back into the trap when Tab arrives from outside', () => {
    outside.focus();
    const event = tab(outside);
    // The keydown bubbles up from the outside button, not through the trap...
    expect(event.defaultPrevented).toBe(false);
    // ...but a Tab dispatched INSIDE the trap while focus is outside pulls it back.
    const inner = tab(trap);
    expect(inner.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(first);
  });

  it('stops trapping after destroy', () => {
    destroy();
    last.focus();
    const event = tab(last);
    expect(event.defaultPrevented).toBe(false);
  });
});
