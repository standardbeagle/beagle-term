import { beforeEach, describe, expect, it, vi } from 'vitest';

/** What the window's side panel shows, taken out as a panel process and put back. The desktop's own layout is desktop.test.ts. */
type Proc = { id: string; type: string; name: string; command?: string; panelHostProcessId?: string };
const h = vi.hoisted(() => ({
  desktops: [] as { id: string; foregroundProcessId?: string; processes: Proc[] }[],
  drop: vi.fn(),
  front: vi.fn(),
  surfaces: [] as { ownerProcessId: string; id: string }[],
  posts: [] as { hostKey: string; id: string; title: string; windowKey: string }[]
}));

vi.mock('./messages', () => ({ send: () => {}, on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    get desktops() { return h.desktops; },
    get activeDesktop() { return h.desktops[0]; },
    get activeDesktopId() { return h.desktops[0].id; },
    setActiveDesktop: vi.fn(),
    foregroundProcess: h.front,
    dropProcessOnPane: h.drop,
    addPanelProcess: (desktopId: string, panel: { key: string; name: string; host: string }) => {
      h.desktops.find((d) => d.id === desktopId)!.processes.push({ id: 'panel-1', type: 'panel', name: panel.name, command: panel.key, panelHostProcessId: panel.host });
      return 'panel-1';
    },
    removeProcess: (desktopId: string, id: string) => {
      const d = h.desktops.find((x) => x.id === desktopId)!;
      d.processes = d.processes.filter((p) => p.id !== id);
    }
  }
}));
vi.mock('./dock.svelte', () => ({ dockStore: { isDocked: () => false, undock: vi.fn() } }));
vi.mock('./pane-tabs.svelte', () => ({ paneTabs: { select: vi.fn() } }));
vi.mock('./process-close', () => ({ closeActFor: vi.fn() }));
vi.mock('./surfaces.svelte', () => ({ surfaces: { get all() { return h.surfaces; } } }));
vi.mock('./posts.svelte', () => ({ notices: { find: (hostKey: string, id: string) => h.posts.find((p) => p.hostKey === hostKey && p.id === id) } }));
vi.mock('./panel-views.svelte', () => ({
  resolvePanelView: (key: string) => (key.startsWith('post:') && h.posts.length ? { key, kind: 'post', title: h.posts[0].title }
    : key.startsWith('side:') && h.surfaces.length ? { key, kind: 'surface', title: 'Status' } : null)
}));

import { isFromSidePanel, isTakenOut, putBack, showTakenOut, takeOutShown } from './pane-tab-peel';
import { noticeColumn, surfaceItemKey } from './notice-column.svelte';
import { parseTabKey, postTabKey, sideTabKey } from '$lib/utils/pane-tabs';

const post = { hostKey: 'dev@build:22', id: 'n-1', title: 'Which layout?', windowKey: 'w' };

beforeEach(() => {
  h.desktops = [{ id: 'd1', foregroundProcessId: 't1', processes: [{ id: 't1', type: 'pty', name: 'claude' }] }];
  h.posts = [post];
  h.surfaces = [];
  vi.clearAllMocks();
  noticeColumn.reset();
});

describe('what the side panel shows, as a panel of its own', () => {
  it('leaves the side panel for a pane beside the terminal in front, and is found and shown there', () => {
    noticeColumn.open(post);
    expect(takeOutShown(true)).toBe('panel-1');
    expect(noticeColumn.isOpen).toBe(false);
    expect(h.drop).toHaveBeenCalledExactlyOnceWith('d1', 'panel-1', 'd1', 't1', { dir: 'h' });
    expect(isTakenOut(post)).toBe(true);
    expect(isFromSidePanel('panel-1')).toBe(true);
    expect(showTakenOut(post)).toBe(true);
    expect(h.front).toHaveBeenCalledWith('d1', 'panel-1');
    expect(isTakenOut({ ...post, id: 'n-2' })).toBe(false);
  });

  it('is only made when a drag places it', () => {
    noticeColumn.open(post);
    expect(takeOutShown()).toBe('panel-1');
    expect(h.drop).not.toHaveBeenCalled();
  });

  it('goes back into the side panel, not to a pane', () => {
    noticeColumn.open(post);
    takeOutShown(true);
    expect(putBack('panel-1')).toBe(true);
    expect(h.desktops[0].processes.map((p) => p.id)).toEqual(['t1']);
    expect(noticeColumn.isShown(post)).toBe(true);
  });

  it('leaves the terminal it stood beside in front, not the desktop\'s first one', () => {
    h.desktops[0].processes.unshift({ id: 'shell', type: 'powershell', name: 'PowerShell' });
    noticeColumn.open(post);
    takeOutShown();
    h.desktops[0].foregroundProcessId = 'panel-1';
    expect(putBack('panel-1')).toBe(true);
    expect(h.front).toHaveBeenCalledExactlyOnceWith('d1', 't1');
  });

  it('leaves another one in front where the user has gone to it', () => {
    h.desktops[0].processes.unshift({ id: 'shell', type: 'powershell', name: 'PowerShell' });
    noticeColumn.open(post);
    takeOutShown();
    h.desktops[0].foregroundProcessId = 'shell';
    expect(putBack('panel-1')).toBe(true);
    expect(h.front).not.toHaveBeenCalled();
  });

  it('does the same with a page that is no post, which is no tab of the terminal in front', () => {
    const s = { ownerProcessId: 'p:1', id: 'status' };
    h.surfaces = [s];
    noticeColumn.openOther(surfaceItemKey(s));
    expect(takeOutShown(true)).toBe('panel-1');
    expect(isTakenOut(surfaceItemKey(s))).toBe(true);
    expect(putBack('panel-1')).toBe(true);
    expect(h.desktops[0].processes.map((p) => p.id)).toEqual(['t1']);
    expect(noticeColumn.shownKey).toBe(surfaceItemKey(s));
  });

  it('is not opened a second time in the side panel, whatever asks for it', () => {
    noticeColumn.wireTakenOut(showTakenOut);
    noticeColumn.open(post);
    takeOutShown(true);
    expect(noticeColumn.open(post)).toBe(false);
    expect(noticeColumn.isOpen).toBe(false);
    expect(h.front).toHaveBeenCalledWith('d1', 'panel-1');
    expect(putBack('panel-1')).toBe(true);
    expect(noticeColumn.isShown(post)).toBe(true);
  });

  it('stays where it is when there is nothing to take out, or no terminal to stand beside', () => {
    expect(takeOutShown(true)).toBeNull();
    noticeColumn.open(post);
    h.desktops[0].processes = [];
    h.desktops[0].foregroundProcessId = undefined;
    expect(takeOutShown(true)).toBeNull();
    expect(noticeColumn.isShown(post)).toBe(true);
  });

  it('has a key that names its host whole', () => {
    expect(parseTabKey(postTabKey(post.hostKey, post.id))).toEqual({ kind: 'post', hostKey: post.hostKey, id: post.id });
    expect(parseTabKey(sideTabKey('p:1', 'a:b'))).toEqual({ kind: 'side', owner: 'p:1', id: 'a:b' });
  });
});
