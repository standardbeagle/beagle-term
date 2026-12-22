// @vitest-environment happy-dom
import { describe, it, expect } from 'vitest';
import { moveInto, paneHeaderSlots } from './pane-header-slots.svelte';

/**
 * A tile's own header moves into its pane's tab row while the pane has tabs (one row, one name), and back into
 * its block when the tabs go — the same element, so its state, menu and × are the tile's own.
 */
describe('a tile header lent to its pane\'s tab row', () => {
  function block() {
    const root = document.createElement('div');
    const header = document.createElement('div');
    header.className = 'command-header';
    const body = document.createElement('div');
    root.append(header, body);
    document.body.append(root);
    return { root, header, body };
  }

  it('moves in while a slot is offered and back to its own place when it is not', () => {
    const { root, header, body } = block();
    const slot = document.createElement('div');
    document.body.append(slot);
    const action = moveInto(header, slot);
    expect(slot.contains(header)).toBe(true);
    expect(paneHeaderSlots.isLent(slot)).toBe(true);
    action.update(null);
    expect(paneHeaderSlots.isLent(slot)).toBe(false);
    expect(header.parentElement).toBe(root);
    expect(header.nextElementSibling).toBe(body);
    action.update(slot);
    action.destroy();
    expect(slot.contains(header), 'a destroyed block leaves nothing in the tab row').toBe(false);
  });

  it('a block destroyed while its header is lent takes the header with it', () => {
    const { root, header } = block();
    const slot = document.createElement('div');
    document.body.append(slot);
    const action = moveInto(header, slot);
    root.remove();
    action.destroy();
    expect(header.isConnected).toBe(false);
  });

  it('a pane offers one slot; the newest offer wins, and only its owner takes it back', () => {
    const a = document.createElement('div');
    const b = document.createElement('div');
    const offA = paneHeaderSlots.offer('tile-1', a);
    const offB = paneHeaderSlots.offer('tile-1', b);
    expect(paneHeaderSlots.slotOf('tile-1')).toBe(b);
    offA();
    expect(paneHeaderSlots.slotOf('tile-1')).toBe(b);
    offB();
    expect(paneHeaderSlots.slotOf('tile-1')).toBeNull();
    expect(paneHeaderSlots.slotOf(null)).toBeNull();
  });

  it('a slot holds one header: the newest block\'s, and the older comes back when the newer goes', () => {
    const one = block();
    const two = block();
    const slot = document.createElement('div');
    document.body.append(slot);
    const a = moveInto(one.header, slot);
    const b = moveInto(two.header, slot);
    expect(slot.children.length).toBe(1);
    expect(slot.contains(two.header)).toBe(true);
    expect(one.header.parentElement).toBe(one.root);
    b.destroy();
    expect(slot.contains(one.header)).toBe(true);
    expect(paneHeaderSlots.isLent(slot)).toBe(true);
    a.destroy();
    expect(paneHeaderSlots.isLent(slot)).toBe(false);
  });
});

