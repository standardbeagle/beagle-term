// @vitest-environment happy-dom
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { hasTerminalBox, onFirstBox } from './first-box';

let report: (() => void) | null = null;
let el: HTMLElement;
const size = (width: number, height: number) =>
  vi.spyOn(el, 'getBoundingClientRect').mockReturnValue({ width, height } as DOMRect);

beforeEach(() => {
  el = document.createElement('div');
  vi.stubGlobal('ResizeObserver', class {
    constructor(private callback: () => void) {}
    observe() { report = this.callback; }
    disconnect() { report = null; }
  });
});
afterEach(() => { vi.unstubAllGlobals(); report = null; });

it('answers once, at the first report of a box a terminal fits in', () => {
  const boxed = vi.fn();
  size(0, 0);
  onFirstBox(el, boxed);
  report!();
  size(99, 300);
  report!();
  size(300, 29);
  report!();
  expect(boxed).not.toHaveBeenCalled();
  size(100, 30);
  expect(hasTerminalBox(el)).toBe(true);
  report!();
  expect(boxed).toHaveBeenCalledTimes(1);
  expect(report).toBeNull();
});

it('answers nothing once stopped', () => {
  const boxed = vi.fn();
  size(0, 0);
  onFirstBox(el, boxed)();
  expect(report).toBeNull();
  expect(boxed).not.toHaveBeenCalled();
});
