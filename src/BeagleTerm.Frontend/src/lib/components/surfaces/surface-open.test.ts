import { describe, it, expect, vi } from 'vitest';
import { classifyOpenTarget, openSurfaceTarget, OPEN_ERRORS, type SurfaceOpenDeps } from './surface-open';

// The case that failed: a surface posted by an agent on a Linux host, viewed in the Windows window.
const surface = { ownerProcessId: 'daemon-proc-1', sessionManagerId: 'sm-wsl' };
const png = '/home/beagle/work/core/bt-public-sbglow/docs/design/sb-glow-logo/contact-sheet.png';

function deps(over: Partial<SurfaceOpenDeps> = {}) {
  let active: string | null = 'desk-a';
  const d: SurfaceOpenDeps = {
    openPage: vi.fn(async () => null),
    locatePane: vi.fn((id: string) => (id === 'daemon-proc-1' ? { desktopId: 'desk-b', processId: 'tile-7' } : undefined)),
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
  it('a path on the posting host opens in the viewer, bound to the owning terminal, on its desktop', async () => {
    const d = deps();
    await expect(openSurfaceTarget(surface, png, d)).resolves.toBeNull();
    expect(d.openViewer).toHaveBeenCalledWith('desk-b', png, 'tile-7');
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

  it('a path whose terminal is not on an open desktop says so', async () => {
    const d = deps({ locatePane: () => undefined });
    await expect(openSurfaceTarget(surface, png, d)).resolves.toBe(OPEN_ERRORS.noTerminal);
    expect(d.openViewer).not.toHaveBeenCalled();
  });

  it('a path where no viewer is mounted says so', async () => {
    const d = deps({ openViewer: undefined });
    await expect(openSurfaceTarget(surface, png, d)).resolves.toBe(OPEN_ERRORS.noViewer);
  });
});
