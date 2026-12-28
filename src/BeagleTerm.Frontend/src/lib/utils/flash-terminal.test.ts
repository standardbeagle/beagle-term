// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

/** The visible answer to "Go to terminal", also from inside that terminal, and the Inbox's own button for it. */

const { d, opened } = vi.hoisted(() => ({
  d: {
    activeDesktopId: 'd1',
    desktops: [{ id: 'd1', processes: [{ id: 'tile' }] }],
    pane: { desktopId: 'd1', processId: 'tile' } as { desktopId: string; processId: string; executionId?: string } | undefined
  },
  opened: vi.fn()
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: {
  get activeDesktopId() { return d.activeDesktopId; },
  get desktops() { return d.desktops; },
  locateDaemonProcessPane: () => d.pane
} }));
vi.mock('./rail-open', () => ({ openNode: opened }));

import { FLASH_MS, flashTerminal } from './flash-terminal';
import { performInboxAct } from './inbox-open';

const mark = () => document.querySelector<HTMLElement>('[data-testid="terminal-flash"]');
const box = (el: Element, left: number, top: number, width: number, height: number) => {
  el.getBoundingClientRect = () => ({ left, top, right: left + width, bottom: top + height, width, height, x: left, y: top, toJSON: () => ({}) });
};

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'requestAnimationFrame', 'cancelAnimationFrame', 'performance'] });
  document.body.innerHTML = `
    <div class="desktop-content hidden"><div data-testid="layout-pane" data-process-id="tile"></div></div>
    <div class="desktop-content"><div data-testid="layout-pane" data-process-id="tile"><div data-execution-id="ex1"></div></div></div>`;
  box(document.querySelector('.desktop-content:not(.hidden)')!, 0, 0, 500, 400);
  box(document.querySelector('.desktop-content:not(.hidden) [data-testid="layout-pane"]')!, 10, 20, 300, 200);
  box(document.querySelector('[data-execution-id]')!, 12, 30, 280, 90);
  d.activeDesktopId = 'd1';
  d.pane = { desktopId: 'd1', processId: 'tile' };
});
afterEach(() => {
  vi.advanceTimersByTime(10_000);
  vi.useRealTimers();
  opened.mockReset();
});

describe('flashTerminal', () => {
  it('marks the pane on the desktop in front, then goes', () => {
    flashTerminal('p1');
    vi.advanceTimersByTime(50);
    expect([mark()!.style.left, mark()!.style.top, mark()!.style.width, mark()!.style.height]).toEqual(['10px', '20px', '300px', '200px']);
    vi.advanceTimersByTime(FLASH_MS + 50);
    expect(mark()).toBeNull();
  });

  it('marks the one block that is meant', () => {
    d.pane = { desktopId: 'd1', processId: 'tile', executionId: 'ex1' };
    flashTerminal('p1');
    vi.advanceTimersByTime(50);
    expect([mark()!.style.left, mark()!.style.height]).toEqual(['12px', '90px']);
  });

  it('waits for a desktop that is still coming back, and gives up on one that does not', () => {
    d.pane = undefined;
    flashTerminal('p1');
    vi.advanceTimersByTime(1_000);
    expect(mark()).toBeNull();
    d.pane = { desktopId: 'd1', processId: 'tile' };
    vi.advanceTimersByTime(50);
    expect(mark()).not.toBeNull();
    vi.advanceTimersByTime(FLASH_MS + 50);
    d.pane = undefined;
    flashTerminal('p1');
    vi.advanceTimersByTime(6_000);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('a second press starts it again, with one mark', () => {
    flashTerminal('p1');
    vi.advanceTimersByTime(FLASH_MS - 100);
    flashTerminal('p1');
    vi.advanceTimersByTime(200);
    expect(document.querySelectorAll('[data-testid="terminal-flash"]')).toHaveLength(1);
  });
});

describe("the Inbox's Go to terminal", () => {
  const go = (processId: string, notice = vi.fn(), focusWork = vi.fn()) => {
    performInboxAct({ act: 'go-terminal', ref: { to: 'process', desktopId: 'd1', processId } }, { notice, focusWork });
    vi.advanceTimersByTime(50);
    return { notice, focusWork };
  };

  it('marks the terminal, also when the user is there already', () => {
    const { notice, focusWork } = go('tile');
    expect(opened).toHaveBeenCalled();
    expect(mark()).not.toBeNull();
    expect(focusWork).toHaveBeenCalled();
    expect(notice).not.toHaveBeenCalled();
  });

  it('says so when the terminal has left its desktop', () => {
    const { notice } = go('gone');
    expect(notice).toHaveBeenCalledWith('That terminal is no longer on its desktop.');
    expect(mark()).toBeNull();
  });
});
