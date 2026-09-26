import { describe, it, expect, vi } from 'vitest';

vi.mock('svelte', () => ({
  setContext: vi.fn(),
  getContext: vi.fn()
}));

import { provideDesktopLifecycle } from './desktop-lifecycle';

/**
 * onHide/onShow used to return void, so a component that remounted (InlinePtyTerminal
 * remounts on every foreground-process switch) stacked a dead registration — and the
 * DOM refs it captured — per mount for the desktop's whole lifetime. Registration now
 * returns an unsubscribe and the caller's effect cleanup invokes it.
 */
describe('desktop lifecycle registration', () => {
  it('an unsubscribed callback never fires again', () => {
    const c = provideDesktopLifecycle(() => true);
    const cb = vi.fn();
    const off = c.onHide(cb);

    c.fireHide();
    off();
    c.fireHide();

    expect(cb).toHaveBeenCalledTimes(1);
  });

  it('N remounts that unsubscribe leave exactly one live registration', () => {
    const c = provideDesktopLifecycle(() => true);
    const live = vi.fn();

    // Each "mount" registers and its cleanup unsubscribes — except the current one.
    for (let i = 0; i < 5; i++) {
      c.onShow(vi.fn())();
      c.onHide(vi.fn())();
    }
    const offLiveShow = c.onShow(live);

    c.fireShow();
    expect(live).toHaveBeenCalledTimes(1);

    offLiveShow();
    c.fireShow();
    expect(live).toHaveBeenCalledTimes(1);
  });

  it('unsubscribing twice is a no-op and never removes a same-shaped callback', () => {
    const c = provideDesktopLifecycle(() => true);
    const a = vi.fn();
    const off = c.onHide(a);
    off();
    off();
    c.fireHide();
    expect(a).not.toHaveBeenCalled();
  });
});
