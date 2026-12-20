import { describe, it, expect, vi } from 'vitest';
import { classifyOpenTarget, openSurfaceTarget, pickViewerOwner, OPEN_ERRORS, type SurfaceOpenDeps } from './surface-open';

// The case that failed: a surface posted by an agent on a Linux host, viewed in the Windows window.
const surface = { ownerProcessId: 'daemon-proc-1', sessionManagerId: 'sm-wsl' };
const png = '/home/dev/work/site/docs/design/logo/contact-sheet.png';

function deps(over: Partial<SurfaceOpenDeps> = {}) {
  let active: string | null = 'desk-a';
  const d: SurfaceOpenDeps = {
    openPage: vi.fn(async () => null),
    viewerOwner: vi.fn(() => ({ desktopId: 'desk-b', processId: 'tab-7' })),
    activeDesktopId: () => active,
    setActiveDesktop: vi.fn((id: string) => { active = id; }),
    openViewer: vi.fn(),
    ...over
  };
  return d;
}

describe('classifyOpenTarget', () => {
  it.each([
    ['https://github.com/standardbeagle/beagle-term/pull/250', 'web'],
    ['HTTP://localhost:5173/', 'web'],
    [png, 'file'],
    ['~/notes.md', 'file'],
    ['docs/plan.md', 'file'],
    ['C:\\Users\\me\\report.pdf', 'file'],
    ['file:///home/me/a%20b.png', 'file'],
    ['file:///C:/Users/me/x.md', 'file'],
    ['file://server/share/x.md', 'unsupported'],
    ['mailto:me@example.com', 'unsupported'],
    ['javascript:alert(1)', 'unsupported'],
    ['', 'unsupported'],
    ['   ', 'unsupported']
  ])('%s is %s', (target, kind) => {
    expect(classifyOpenTarget(target).kind).toBe(kind);
  });

  it('a file URL becomes its decoded path', () => {
    expect(classifyOpenTarget('file:///home/me/a%20b.png')).toEqual({ kind: 'file', path: '/home/me/a b.png' });
    expect(classifyOpenTarget('file:///C:/Users/me/x.md')).toEqual({ kind: 'file', path: 'C:/Users/me/x.md' });
  });
});

describe('openSurfaceTarget', () => {
  it('a path on the posting host opens in the viewer, bound to a session on the posting host, on its desktop', async () => {
    const d = deps();
    await expect(openSurfaceTarget(surface, png, d)).resolves.toBeNull();
    expect(d.openViewer).toHaveBeenCalledWith('desk-b', png, 'tab-7');
    // Its desktop was not the one showing: it is brought forward, so the viewer is seen.
    expect(d.setActiveDesktop).toHaveBeenCalledWith('desk-b');
    expect(d.openPage).not.toHaveBeenCalled();
  });

  it('a path whose desktop is already showing does not switch desktops', async () => {
    const d = deps({ activeDesktopId: () => 'desk-b' });
    await openSurfaceTarget(surface, png, d);
    expect(d.setActiveDesktop).not.toHaveBeenCalled();
    expect(d.openViewer).toHaveBeenCalledTimes(1);
  });

  it('a web address goes to the page opener with the surface host, and no terminal process', async () => {
    const d = deps();
    const url = 'https://github.com/standardbeagle/beagle-term/pull/250';
    await expect(openSurfaceTarget(surface, url, d)).resolves.toBeNull();
    // No processId: a panel goes on the desktop the user is looking at, not the owner terminal's.
    expect(d.openPage).toHaveBeenCalledWith({ url, sessionManagerId: 'sm-wsl' });
    expect(d.openViewer).not.toHaveBeenCalled();
  });

  it('a page that does not open is the card\'s error', async () => {
    const d = deps({ openPage: vi.fn(async () => 'The page could not be opened.') });
    await expect(openSurfaceTarget(surface, 'https://example.com/', d)).resolves.toBe('The page could not be opened.');
  });

  it('a target that is neither a page nor a file is refused, never ignored', async () => {
    const d = deps();
    await expect(openSurfaceTarget(surface, 'mailto:me@example.com', d)).resolves.toBe(OPEN_ERRORS.unsupported);
    await expect(openSurfaceTarget(surface, null, d)).resolves.toBe(OPEN_ERRORS.unsupported);
    expect(d.openPage).not.toHaveBeenCalled();
    expect(d.openViewer).not.toHaveBeenCalled();
  });

  it('a path with no session on the posting host in the window says so', async () => {
    const d = deps({ viewerOwner: () => undefined });
    await expect(openSurfaceTarget(surface, png, d)).resolves.toBe(OPEN_ERRORS.noTerminal);
    expect(d.openViewer).not.toHaveBeenCalled();
  });

  it('a path where no viewer is mounted says so', async () => {
    const d = deps({ openViewer: undefined });
    await expect(openSurfaceTarget(surface, png, d)).resolves.toBe(OPEN_ERRORS.noViewer);
  });
});

describe('pickViewerOwner', () => {
  const desktops = [
    { id: 'other', processes: [{ id: 'other-ps', type: 'powershell', sessionManagerId: 'sm-wsl-2' }] },
    { id: 'poster', processes: [
      // The posting terminal is a PTY tile: its session manager is not one the backend serves files through.
      { id: 'tile', type: 'pty', sessionManagerId: 'sm-tile' },
      { id: 'local-ps', type: 'powershell', sessionManagerId: 'sm-local' },
      { id: 'wsl-ps-a', type: 'powershell', sessionManagerId: 'sm-wsl-3' },
      { id: 'wsl-ps', type: 'powershell', sessionManagerId: 'sm-wsl-2' }
    ] },
    { id: 'showing', processes: [{ id: 'show-ps', type: 'powershell', sessionManagerId: 'sm-wsl' }] }
  ];
  const wsl = (sm: string) => sm.startsWith('sm-wsl');

  it('a tile on the posting host serves only when the window has no shell there', () => {
    const tile = (sm: string) => sm === 'sm-tile';
    expect(pickViewerOwner(desktops, ['showing'], tile)).toEqual({ desktopId: 'poster', processId: 'tile' });
    expect(pickViewerOwner(desktops, ['poster'], (sm) => tile(sm) || sm === 'sm-wsl')).toEqual({ desktopId: 'showing', processId: 'show-ps' });
  });

  it('stays on the posting terminal\'s desktop when a session there is on the same host', () => {
    expect(pickViewerOwner(desktops, ['poster', 'showing'], wsl)).toEqual({ desktopId: 'poster', processId: 'wsl-ps-a' });
    expect(pickViewerOwner(desktops, ['showing', 'poster'], wsl)).toEqual({ desktopId: 'showing', processId: 'show-ps' });
  });

  it('on the posting desktop, a PowerShell session on the same host serves, never the PTY tile or another host', () => {
    expect(pickViewerOwner(desktops, ['poster', 'showing'], wsl)).toEqual({ desktopId: 'poster', processId: 'wsl-ps-a' });
  });

  it('falls back to any desktop, and to nothing when no session is on that host', () => {
    expect(pickViewerOwner(desktops, [undefined, null], wsl)).toEqual({ desktopId: 'other', processId: 'other-ps' });
    expect(pickViewerOwner(desktops, ['poster'], (sm) => sm.startsWith('sm-ssh'))).toBeUndefined();
  });
});
