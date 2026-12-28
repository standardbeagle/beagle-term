import { describe, it, expect } from 'vitest';
import { isTouchFirst, linkActions, linksOnRows, linkText, onComputerOnly, type LinkSurface } from './link-actions';

const ids = (link: Parameters<typeof linkActions>[0], s: LinkSurface) => linkActions(link, s).map((a) => a.id);

const desktop: LinkSurface = { surface: 'desktop', canType: true, hasPanel: true, preferredPage: 'system', hasOverlays: true, canSave: true, hasFileTree: true };
const phone: LinkSurface = { surface: 'phone', canType: true, canSave: true };

describe('a web address’s menu', () => {
  it('desktop: the setting’s place first and marked, the other place, then copy', () => {
    const a = linkActions({ kind: 'url', url: 'https://x.dev' }, desktop);
    expect(a.map((x) => x.id)).toEqual(['open-system', 'open-panel', 'copy-link']);
    expect(a[0]).toMatchObject({ primary: true, label: 'Open in system browser (default)' });
    expect(ids({ kind: 'url', url: 'https://x.dev' }, { ...desktop, preferredPage: 'panel' })).toEqual(['open-panel', 'open-system', 'copy-link']);
  });

  it('phone (no browser panel): open in the browser, or copy', () => {
    const a = linkActions({ kind: 'url', url: 'https://x.dev' }, phone);
    expect(a.map((x) => [x.id, x.label])).toEqual([['open', 'Open in browser'], ['copy-link', 'Copy link']]);
  });

  it('a page on the computer itself is never opened on the phone, only there', () => {
    for (const url of ['http://localhost:5173/', 'https://127.0.0.1/x', 'http://[::1]:80/', 'http://0.0.0.0:3000']) {
      const link = { kind: 'url', url } as const;
      expect(onComputerOnly(link), url).toBe(true);
      expect(linkActions(link, { ...phone, hasComputer: true }).map((x) => x.label)).toEqual(['Open on the computer', 'Copy link']);
      expect(ids(link, phone)).toEqual(['copy-link']);
      expect(ids(link, desktop)).toEqual(['open-system', 'open-panel', 'copy-link']);
    }
    expect(onComputerOnly({ kind: 'url', url: 'https://localhost.example.com/' })).toBe(false);
  });

  it('a plain-HTTP page on the computer opens on the phone where the host does that', () => {
    const pages = { ...phone, hasPages: true };
    const link = { kind: 'url', url: 'http://localhost:5173/' } as const;
    const offered = linkActions(link, { ...pages, hasComputer: true });
    expect(offered.map((x) => x.label)).toEqual(['Open on this phone', 'Open on the computer', 'Copy link']);
    expect(offered.filter((x) => x.primary).map((x) => x.id)).toEqual(['open-on-phone']);
    expect(ids(link, pages)).toEqual(['open-on-phone', 'copy-link']);
    expect(ids({ kind: 'url', url: 'https://localhost:5173/' }, pages)).toEqual(['copy-link']);
    expect(ids({ kind: 'url', url: 'http://x.dev/' }, pages)).toEqual(['open', 'copy-link']);
  });
});

describe('a file path’s menu', () => {
  const path = { kind: 'path', path: 'src/a.ts', line: 3 } as const;

  it('desktop: viewer (the click), editor, save, copy, insert, reveal', () => {
    const a = linkActions(path, desktop);
    expect(a.map((x) => x.id)).toEqual(['open-viewer', 'open-editor', 'save-local', 'copy-path', 'insert-path', 'reveal']);
    expect(a.find((x) => x.primary)?.id).toBe('open-viewer');
  });

  it('desktop with panels: the viewer as a panel beside the terminal, and the folder as one', () => {
    const a = linkActions(path, { ...desktop, hasPanels: true });
    expect(a.map((x) => x.id)).toEqual(['open-viewer', 'open-viewer-panel', 'open-editor', 'open-folder-panel', 'save-local', 'copy-path', 'insert-path', 'reveal']);
    expect(a.find((x) => x.primary)?.id).toBe('open-viewer');
    expect(a.find((x) => x.id === 'open-viewer-panel')?.label).toBe('Open in panel beside');
    // A phone has no panes: never offered there.
    expect(ids(path, { ...phone, hasPanels: true })).not.toContain('open-viewer-panel');
  });

  it('leaves out what the surface cannot do', () => {
    expect(ids(path, { surface: 'desktop', canType: false })).toEqual(['copy-path']);
    expect(ids(path, { ...desktop, canType: false, hasFileTree: false })).toEqual(['open-viewer', 'open-editor', 'save-local', 'copy-path']);
  });

  it('phone with its file viewer: Open first, then download, copy, insert — never a panel, the editor or the tree', () => {
    const withViewer = { ...phone, hasOverlays: true, hasPanels: true, hasFileTree: true };
    expect(ids(path, withViewer)).toEqual(['open-viewer', 'save-local', 'copy-path', 'insert-path']);
    expect(linkActions(path, withViewer)[0]).toEqual({ id: 'open-viewer', label: 'Open', primary: true });
  });

  it('phone without a viewer: download, copy, insert — no viewer, editor or tree', () => {
    expect(ids(path, phone)).toEqual(['save-local', 'copy-path', 'insert-path']);
    expect(linkActions(path, phone)[2].label).toBe('Add to message');
    expect(ids(path, { ...phone, canType: false })).toEqual(['save-local', 'copy-path']);
    expect(linkActions(path, phone)[0].label).toBe('Download to this phone');
  });

  it('a path is shown as printed', () => {
    expect(linkText(path)).toBe('src/a.ts:3');
    expect(linkText({ kind: 'path', path: 'a/b.c', line: 1, column: 2 })).toBe('a/b.c:1:2');
    expect(linkText({ kind: 'url', url: 'https://x' })).toBe('https://x');
  });
});

describe('the links on a screen', () => {
  it('addresses and paths, newest first, each once, and no address read as a path', () => {
    const rows = ['see https://x.dev/a/b.ts', 'error in src/lib/app.ts:12:4', 'again https://x.dev/a/b.ts and ./run.sh'];
    expect(linksOnRows(rows)).toEqual([
      { kind: 'path', path: './run.sh' },
      { kind: 'url', url: 'https://x.dev/a/b.ts' },
      { kind: 'path', path: 'src/lib/app.ts', line: 12, column: 4 }
    ]);
  });

  it('is bounded', () => {
    const rows = Array.from({ length: 40 }, (_, i) => `https://x.dev/${i}`);
    expect(linksOnRows(rows, 5)).toHaveLength(5);
  });
});

describe('a touch-first display', () => {
  it('is a coarse pointer, not a user agent', () => {
    const win = (coarse: boolean) => ({ matchMedia: (q: string) => ({ matches: coarse && q === '(pointer: coarse)' }) as MediaQueryList });
    expect(isTouchFirst(win(true))).toBe(true);
    expect(isTouchFirst(win(false))).toBe(false);
    expect(isTouchFirst(undefined)).toBe(false);
  });
});
