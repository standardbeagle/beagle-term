// @vitest-environment happy-dom
import { describe, it, expect, beforeEach } from 'vitest';
import { captureFocusReturn, resolveFocusReturn, restoreFocusReturn, withFocusOrigin } from './focus-return';

/** The terminal layer of the overlay stack, as OverlayStack renders it: where every listing lives. */
function terminalLayer(): HTMLElement {
  let layer = document.querySelector<HTMLElement>('.overlay-layer.terminal-layer');
  if (!layer) {
    layer = document.createElement('div');
    layer.className = 'overlay-layer terminal-layer';
    document.body.appendChild(layer);
  }
  return layer;
}

function listing(execId: string, rows: string[]): HTMLElement {
  const block = document.createElement('div');
  block.dataset.executionId = execId;
  for (const id of rows) {
    const row = document.createElement('div');
    row.setAttribute('data-tree-row', id);
    row.tabIndex = -1;
    row.textContent = id;
    block.appendChild(row);
  }
  terminalLayer().appendChild(block);
  return block;
}

const row = (root: ParentNode, id: string) => root.querySelector<HTMLElement>(`[data-tree-row="${id}"]`)!;

describe('focus-return', () => {
  beforeEach(() => { document.body.innerHTML = ''; });

  it('captures the focused row and puts focus back on it', () => {
    const block = listing('e1', ['a', 'b']);
    row(block, 'b').focus();
    const target = captureFocusReturn();
    document.body.focus();
    (document.activeElement as HTMLElement | null)?.blur();
    expect(restoreFocusReturn(target)).toBe(true);
    expect(document.activeElement).toBe(row(block, 'b'));
  });

  it('finds the rebuilt row when the original element is gone (a desktop switch re-renders)', () => {
    const first = listing('e1', ['a', 'b']);
    row(first, 'b').focus();
    const target = captureFocusReturn();
    first.remove();
    listing('e0', ['b']); // another listing with the same row id: must not be chosen
    const rebuilt = listing('e1', ['a', 'b']);
    expect(resolveFocusReturn(target)).toBe(row(rebuilt, 'b'));
  });

  it('a menu action records the menu opener, not the menu item that has focus', () => {
    const block = listing('e1', ['a']);
    const menu = document.createElement('button');
    document.body.appendChild(menu);
    menu.focus();
    const target = withFocusOrigin(row(block, 'a'), () => captureFocusReturn());
    expect(target?.element).toBe(row(block, 'a'));
    // Outside the wrapper, the focused element again.
    expect(captureFocusReturn()?.element).toBe(menu);
  });

  it('records nothing for the page itself or an element inside the overlay stack', () => {
    expect(captureFocusReturn()).toBeNull();
    const layer = document.createElement('div');
    layer.className = 'overlay-layer';
    const btn = document.createElement('button');
    layer.appendChild(btn);
    document.body.appendChild(layer);
    btn.focus();
    expect(captureFocusReturn()).toBeNull();
  });

  it('records a row in the terminal layer — itself a layer of the overlay stack', () => {
    // Regression: the terminal layer carries `.overlay-layer` too, and excluding the whole class
    // rejected every opener, so focus always fell back to the command input.
    const block = listing('e1', ['a']);
    row(block, 'a').focus();
    expect(block.closest('.overlay-layer')).not.toBeNull();
    expect(captureFocusReturn()?.element).toBe(row(block, 'a'));
  });

  it('does not focus into a hidden desktop', () => {
    const desk = document.createElement('div');
    desk.className = 'desktop-content hidden';
    document.body.appendChild(desk);
    const block = listing('e1', ['a']);
    desk.appendChild(block);
    row(block, 'a').focus();
    const target = captureFocusReturn();
    (document.activeElement as HTMLElement).blur();
    expect(restoreFocusReturn(target)).toBe(false);
  });
});
