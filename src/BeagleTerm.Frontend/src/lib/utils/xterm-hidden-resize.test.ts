import { describe, expect, it, vi } from 'vitest';
import { resizeWhileHidden } from './xterm-hidden-resize';

function fakeTerminal(core?: unknown) {
  const listeners = new Set<() => void>();
  return {
    _core: core,
    onResize: (fn: () => void) => { listeners.add(fn); return { dispose: () => { listeners.delete(fn); } }; },
    resize: () => { for (const fn of listeners) fn(); }
  };
}

describe('resizeWhileHidden', () => {
  it('runs the resize the renderer put off, at each resize, until disposed', () => {
    const flush = vi.fn();
    const terminal = fakeTerminal({ _renderService: { _pausedResizeTask: { flush } } });
    const subscription = resizeWhileHidden(terminal);
    expect(flush).not.toHaveBeenCalled();
    terminal.resize();
    terminal.resize();
    expect(flush).toHaveBeenCalledTimes(2);
    subscription.dispose();
    terminal.resize();
    expect(flush).toHaveBeenCalledTimes(2);
  });

  it('leaves a later xterm without such a task alone', () => {
    for (const core of [undefined, {}, { _renderService: {} }, { _renderService: { _pausedResizeTask: {} } }]) {
      const terminal = fakeTerminal(core);
      resizeWhileHidden(terminal);
      expect(() => terminal.resize()).not.toThrow();
    }
  });
});
