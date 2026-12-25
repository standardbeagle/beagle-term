import { beforeEach, describe, expect, it, vi } from 'vitest';

/** What the press on the way to a terminal opens (`revealAskOf`): model terminal-press-shows-question. */

const { world } = vi.hoisted(() => ({
  world: {
    posts: [] as Record<string, unknown>[],
    surfaces: [] as Record<string, unknown>[],
    column: null as string | null,
    openPost: vi.fn(),
    openPopup: vi.fn()
  }
}));
vi.mock('./desktop.svelte', () => ({ desktopStore: { activeDesktopId: 'd1', liveInlineDaemonIds: () => [] } }));
vi.mock('./posts.svelte', () => ({ posts: { get all() { return world.posts; } } }));
vi.mock('./surfaces.svelte', () => ({ surfaces: { get all() { return world.surfaces; } } }));
vi.mock('./interview-popup.svelte', () => ({ interviewPopup: { open: world.openPopup }, surfaceWaits: (s: { waits: boolean }) => s.waits }));
vi.mock('./notice-column.svelte', () => ({
  noticeColumn: { isShown: (desktopId: string, p: { id: string }) => desktopId === 'd1' && world.column === p.id }
}));
vi.mock('$lib/utils/post-open', () => ({ openPostInColumn: world.openPost, surfaceRoute: (s: { route: string }) => s.route }));
vi.mock('./messages-popover.svelte', () => ({ messagesPopover: {} }));
vi.mock('./process-activity.svelte', () => ({ processActivity: {} }));
vi.mock('./process-messages.svelte', () => ({ processMessages: {} }));
vi.mock('./project-summary.svelte', () => ({ projectSummaryStore: { hosts: [] } }));

import { revealAskOf } from './terminal-marks';

const question = (id: string, processId: string, createdAt: string, extra: Record<string, unknown> = {}) => ({
  id, hostKey: 'local', from: { processId }, createdAt, state: 'open', answerable: true, dismissedAt: null, waits: 'seen', surface: null, resolved: null, ...extra
});

beforeEach(() => {
  Object.assign(world, { posts: [], surfaces: [], column: null });
  world.openPost.mockReset();
  world.openPopup.mockReset();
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

  it('opens nothing for a terminal that asks nothing', () => {
    world.posts = [question('other', 'p2', '2026-12-24T15:00:00Z')];
    revealAskOf(['p1']);
    revealAskOf([]);
    expect(world.openPost).not.toHaveBeenCalled();
    expect(world.openPopup).not.toHaveBeenCalled();
  });

  it('a host from before posts: its question opens in the popup, a surface that is a post does not', () => {
    world.surfaces = [
      { id: 'post', ownerProcessId: 'p1', waits: true, route: 'post' },
      { id: 'note', ownerProcessId: 'p1', waits: false, route: 'display' },
      { id: 'asks', ownerProcessId: 'p1', waits: true, route: 'legacy' }
    ];
    revealAskOf(['p1']);
    expect(world.openPopup).toHaveBeenCalledTimes(1);
    expect(world.openPopup).toHaveBeenCalledWith(expect.objectContaining({ id: 'asks' }));
  });
});
