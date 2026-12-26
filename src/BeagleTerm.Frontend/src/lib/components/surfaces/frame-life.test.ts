import { describe, it, expect, vi } from 'vitest';
import { FrameLife, PUT_BACK_EVERY_MS } from './frame-life';

const port = () => ({ postMessage: vi.fn(), close: vi.fn() });

function live() {
  let now = 1000;
  const life = new FrameLife<ReturnType<typeof port>>(() => now);
  const first = port();
  expect(life.hello(life.load, first)).toBe(true);
  return { life, first, later: (ms: number) => (now += ms) };
}

describe('FrameLife', () => {
  it('takes the first word of the load the window started, once', () => {
    const { life, first } = live();
    const again = port();
    expect(life.hello(life.load, again)).toBe(false);
    expect(again.close).toHaveBeenCalled();
    life.tell({ type: 'data', data: 1 });
    expect(first.postMessage).toHaveBeenCalledWith({ beagle: 1, type: 'data', data: 1 });
    expect(again.postMessage).not.toHaveBeenCalled();
  });

  it('takes no word from an earlier load, or before the window started it', () => {
    const life = new FrameLife<ReturnType<typeof port>>();
    const earlier = life.load;
    expect(life.open()).not.toBe(earlier);
    for (const load of [earlier, 0]) expect(life.hello(load, port())).toBe(false);
    expect(life.state).toBe('opening');
  });

  it('tells nobody before the page speaks and after it left', () => {
    const { life, first } = live();
    expect(life.gone()).toBe('again');
    life.tell({ type: 'data' });
    expect(first.close).toHaveBeenCalled();
    expect(first.postMessage).not.toHaveBeenCalled();
    expect(life.speaks(first)).toBe(false);
  });

  it('puts a page back, and takes down one that leaves again at once', () => {
    const { life } = live();
    expect(life.gone()).toBe('again');
    life.hello(life.open(), port());
    expect(life.gone()).toBe('stop');
    expect(life.state).toBe('left');
    expect(life.hello(life.load, port())).toBe(false);
  });

  it('counts from when the page was there again, however long it took to open', () => {
    const { life, later } = live();
    life.gone();
    const load = life.open();
    later(PUT_BACK_EVERY_MS + 1);
    life.hello(load, port());
    expect(life.gone()).toBe('stop');
  });

  it('puts a page back again when it stayed for a while', () => {
    const { life, later } = live();
    life.gone();
    life.hello(life.open(), port());
    later(PUT_BACK_EVERY_MS);
    expect(life.gone()).toBe('again');
  });

  it('starts over for another page and for the user, from every state', () => {
    const { life } = live();
    for (let i = 0; i < 3; i++) {
      life.gone();
      life.hello(life.open(), port());
      expect(life.gone()).toBe('stop');
      expect(life.hello(life.openFresh(), port())).toBe(true);
    }
    expect(life.gone()).toBe('again');
  });

  it('doubts a load the page did not speak of, and not a page that is only busy', () => {
    const { life } = live();
    expect(life.doubtful).toBe(false);
    life.loaded();
    expect(life.doubtful, 'the empty page').toBe(false);
    life.loaded();
    expect(life.doubtful, 'a load, and no word of it').toBe(true);
    life.saidLoaded();
    expect(life.doubtful, 'it was its own').toBe(false);
    life.loaded();
    expect(life.doubtful, 'another one').toBe(true);
    life.saidLoaded();
    expect(life.doubtful, 'the page wrote itself anew').toBe(false);
    life.hello(life.open(), port());
    life.loaded();
    life.saidLoaded();
    expect(life.doubtful, 'its word can come before the load is seen').toBe(false);
    life.loaded();
    expect(life.doubtful).toBe(false);
  });

  it('starts over for another page while one is opening or shown', () => {
    const { life, first } = live();
    const shown = life.load;
    life.openFresh();
    expect(first.close).toHaveBeenCalled();
    const opening = life.load;
    life.openFresh();
    for (const load of [shown, opening]) expect(life.hello(load, port())).toBe(false);
    expect(life.hello(life.load, port())).toBe(true);
  });

  it('does not count a frame the window moved itself', () => {
    const { life } = live();
    for (let i = 0; i < 5; i++) {
      expect(life.gone(true)).toBe('again');
      life.hello(life.open(), port());
    }
  });
});

