// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { refuseStrayDrops } from './stray-drop';

let stop = () => {};
afterEach(() => { stop(); document.body.replaceChildren(); });

function fire(target: EventTarget, type: string, types = ['Files']) {
  const event = Object.assign(new Event(type, { bubbles: true, cancelable: true }), { dataTransfer: { types, dropEffect: 'copy' } });
  target.dispatchEvent(event);
  return event;
}

function place<K extends keyof HTMLElementTagNameMap>(tag: K): HTMLElementTagNameMap[K] {
  return document.body.appendChild(document.createElement(tag));
}

describe('files let go where nothing takes them', () => {
  it('are refused, and the user is told once', () => {
    const refused = vi.fn();
    stop = refuseStrayDrops(window, refused);
    const rail = place('div');
    const over = fire(rail, 'dragover');
    expect(over.defaultPrevented).toBe(true);
    expect(over.dataTransfer.dropEffect).toBe('none');
    expect(refused).not.toHaveBeenCalled();
    expect(fire(rail, 'drop').defaultPrevented).toBe(true);
    expect(refused).toHaveBeenCalledTimes(1);
  });

  it('are left to what takes them, to a file field, and to a drag that is not of files', () => {
    const refused = vi.fn();
    stop = refuseStrayDrops(window, refused);
    const chat = place('div');
    chat.addEventListener('dragover', (e) => e.preventDefault());
    chat.addEventListener('drop', (e) => e.preventDefault());
    expect(fire(chat, 'dragover').dataTransfer.dropEffect).toBe('copy');
    fire(chat, 'drop');
    const field = place('input');
    field.type = 'file';
    expect(fire(field, 'drop').defaultPrevented).toBe(false);
    expect(fire(place('div'), 'drop', ['text/plain']).defaultPrevented).toBe(false);
    expect(refused).not.toHaveBeenCalled();
  });
});
