import { beforeEach, describe, expect, it, vi } from 'vitest';

/** What the press on the way to a terminal opens (`revealAskOf`): model terminal-press-shows-question. */

const { world } = vi.hoisted(() => ({
  world: {
    posts: [] as Record<string, unknown>[],
    surfaces: [] as Record<string, unknown>[],
    column: null as string | null,
    out: [] as string[],
    openPost: vi.fn(),
    openSurfaceInPanel: vi.fn()
  }
}));
vi.mock('./desktop.svelte', () => ({ desktopStore: { activeDesktopId: 'd1', liveInlineDaemonIds: () => [] } }));
vi.mock('./posts.svelte', () => ({ posts: { get all() { return world.posts; } } }));
vi.mock('./surfaces.svelte', () => ({ surfaces: { get all() { return world.surfaces; } } }));
vi.mock('./interview-popup.svelte', () => ({ surfaceWaits: (s: { waits: boolean }) => s.waits }));
vi.mock('./notice-column.svelte', () => ({
  noticeColumn: { isShown: (p: { id: string }) => world.column === p.id },
  surfaceItemKey: (s: { id: string }) => s.id
}));
vi.mock('./pane-tab-peel', () => ({ isTakenOut: (i: { id: string } | string) => world.out.includes(typeof i === 'string' ? i : i.id) }));
vi.mock('$lib/utils/post-open', () => ({ openPostInColumn: world.openPost, openSurfaceInPanel: world.openSurfaceInPanel, surfaceRoute: (s: { route: string }) => s.route }));
vi.mock('./messages-popover.svelte', () => ({ messagesPopover: {} }));
vi.mock('./process-activity.svelte', () => ({ processActivity: {} }));
vi.mock('./process-messages.svelte', () => ({ processMessages: {} }));
vi.mock('./project-summary.svelte', () => ({ projectSummaryStore: { hosts: [] } }));

import { revealAskOf } from './terminal-marks';

const question = (id: string, processId: string, createdAt: string, extra: Record<string, unknown> = {}) => ({
  id, hostKey: 'local', from: { processId }, createdAt, state: 'open', answerable: true, dismissedAt: null, waits: 'seen', surface: null, resolved: null, ...extra
});

beforeEach(() => {
  Object.assign(world, { posts: [], surfaces: [], column: null, out: [] });
  world.openPost.mockReset();
  world.openSurfaceInPanel.mockReset();
});

describe('revealAskOf', () => {
  it("opens the terminal's oldest question, one marked read already too, and leaves the keyboard alone", () => {
    world.posts = [question('later', 'p1', '2026-12-24T15:08:08Z'), question('first', 'p1', '2026-12-24T15:04:09Z'), question('other', 'p2', '2026-12-24T14:00:00Z')];
    revealAskOf(['p1']);
    expect(world.openPost).toHaveBeenCalledTimes(1);
    expect(world.openPost).toHaveBeenCalledWith(expect.objectContaining({ id: 'first' }), { focus: false });
  });

  it('takes the place of a card that is finished', () => {
    world.posts = [question('done', 'p1', '2026-12-24T14:00:00Z', { state: 'answered', answerable: false, waits: 'none' }), question('open', 'p1', '2026-12-24T15:00:00Z')];
    world.column = 'done';
    revealAskOf(['p1']);
    expect(world.openPost).toHaveBeenCalledWith(expect.objectContaining({ id: 'open' }), { focus: false });
  });

  it("stays on the terminal's question the user has open, though an older one waits", () => {
    world.posts = [question('first', 'p1', '2026-12-24T15:04:09Z'), question('later', 'p1', '2026-12-24T15:08:08Z')];
    world.column = 'later';
    revealAskOf(['p1']);
    expect(world.openPost).not.toHaveBeenCalled();
  });

  it('leaves a question in the pane the user gave it, and opens the next one that has none', () => {
    world.posts = [question('first', 'p1', '2026-12-24T15:04:09Z')];
    world.surfaces = [{ id: 'asks', ownerProcessId: 'p2', waits: true, route: 'legacy' }];
    world.out = ['first', 'asks'];
    revealAskOf(['p1']);
    revealAskOf(['p2']);
    expect(world.openPost).not.toHaveBeenCalled();
    expect(world.openSurfaceInPanel).not.toHaveBeenCalled();
    world.posts.push(question('later', 'p1', '2026-12-24T15:08:08Z'));
    revealAskOf(['p1']);
    expect(world.openPost).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ id: 'later' }), { focus: false });
  });

  it('opens nothing for a terminal that asks nothing', () => {
    world.posts = [question('other', 'p2', '2026-12-24T15:00:00Z')];
    revealAskOf(['p1']);
    revealAskOf([]);
    expect(world.openPost).not.toHaveBeenCalled();
    expect(world.openSurfaceInPanel).not.toHaveBeenCalled();
  });

  it('a host from before posts: its question opens in the panel, a surface that is a post does not', () => {
    world.surfaces = [
      { id: 'post', ownerProcessId: 'p1', waits: true, route: 'post' },
      { id: 'note', ownerProcessId: 'p1', waits: false, route: 'display' },
      { id: 'asks', ownerProcessId: 'p1', waits: true, route: 'legacy' }
    ];
    revealAskOf(['p1']);
    expect(world.openSurfaceInPanel).toHaveBeenCalledTimes(1);
    expect(world.openSurfaceInPanel).toHaveBeenCalledWith(expect.objectContaining({ id: 'asks' }), { focus: false });
  });
});
