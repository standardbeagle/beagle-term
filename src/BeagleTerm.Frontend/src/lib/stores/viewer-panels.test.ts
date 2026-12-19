import { describe, it, expect, vi } from 'vitest';

// The real stores are not needed: the panels speak to the layout through the host they are given.
vi.mock('./desktop.svelte', () => ({ desktopStore: {} }));
vi.mock('./dock.svelte', () => ({ dockStore: {} }));
vi.mock('./messages', () => ({ send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('./layout-commands', () => ({ sendLayoutCommand: vi.fn() }));

import { createViewerPanels, viewerPanelName, type ViewerPanelHost } from './viewer-panels';
import { createViewerFolderLinks, FOLDER_FILE_KIND, type FolderLinkWriter } from './viewer-folder-links';
import type { DesktopProcess } from '$lib/types/desktop';

function setup() {
  const processes: DesktopProcess[] = [
    { id: 'term', type: 'powershell', name: 'pwsh', command: 'pwsh', state: 'running', startedAt: '' } as DesktopProcess
  ];
  let n = 0;
  const host: ViewerPanelHost = {
    desktopsNow: () => [{ id: 'd1', processes }],
    add: vi.fn((_d, viewer, _opts) => {
      const id = `viewer-${++n}`;
      processes.push({
        id, type: 'viewer', name: viewer.name, command: viewer.path, state: 'running', startedAt: '',
        ...(viewer.owner ? { viewerOwnerProcessId: viewer.owner } : {}),
        ...(viewer.host ? { viewerHost: viewer.host } : {})
      } as DesktopProcess);
      return id;
    }),
    update: vi.fn((id, change) => {
      const p = processes.find((x) => x.id === id)!;
      p.command = change.path;
      if (change.name) p.name = change.name;
    }),
    reveal: vi.fn()
  };
  const writer: FolderLinkWriter = { record: vi.fn(), forget: vi.fn() };
  const links = createViewerFolderLinks(writer);
  return { host, processes, writer, links, panels: createViewerPanels(host, links) };
}

describe('viewer panels', () => {
  it('adds a panel beside the terminal that asked, named for the file and read through its owner', () => {
    const { host, panels } = setup();
    expect(panels.open('d1', '/srv/clips/take1.mp4', { owner: 'term', beside: 'term' })).toBe('viewer-1');
    expect(host.add).toHaveBeenCalledWith('d1', { path: '/srv/clips/take1.mp4', name: 'take1.mp4', owner: 'term' }, { beside: 'term' });
  });

  it('the same path through the same owner is the panel already there, put back on screen', () => {
    const { host, panels } = setup();
    panels.open('d1', '/srv/a.mp4', { owner: 'term' });
    expect(panels.open('d1', '/srv/a.mp4', { owner: 'term' })).toBe('viewer-1');
    expect(host.add).toHaveBeenCalledTimes(1);
    expect(host.reveal).toHaveBeenCalledWith('d1', 'viewer-1');
    // Another host's file of the same name is another file.
    expect(panels.open('d1', '/srv/a.mp4', { owner: null })).toBe('viewer-2');
  });

  it('a folder opens the files clicked in it in ONE panel beside it, through the folder\'s owner', () => {
    const { host, panels, processes } = setup();
    const folder = panels.open('d1', '/srv/clips', { owner: 'term', beside: 'term' })!;
    const first = panels.openFromFolder('d1', folder, '/srv/clips/take1.mp4');
    expect(host.add).toHaveBeenLastCalledWith('d1', { path: '/srv/clips/take1.mp4', name: 'take1.mp4', owner: 'term' }, { beside: folder });
    const second = panels.openFromFolder('d1', folder, '/srv/clips/take2.mp4');
    expect(second).toBe(first);
    expect(host.add).toHaveBeenCalledTimes(2);
    expect(processes.find((p) => p.id === first)?.command).toBe('/srv/clips/take2.mp4');
    expect(processes.find((p) => p.id === folder)?.command).toBe('/srv/clips');
  });

  it('a file opened from a remote folder panel is bound to the folder\'s HOST as well as its owner', () => {
    // The reported bug: an agent on a remote host opened a folder panel; its owner could not name a
    // host (gone, or not connected yet) while the folder listed through a session on the recorded
    // host. A file opened from it took its host from the owner alone, recorded none, and read the
    // path on this machine: "File not found".
    const { host, panels, processes } = setup();
    const hub = { kind: 'workspace' as const, uri: 'workspace://me@hub' };
    const folder = panels.open('d1', '/home/me/mockups', { owner: 'gone-term', host: hub })!;
    expect(processes.find((p) => p.id === folder)?.viewerHost).toEqual(hub);
    const file = panels.openFromFolder('d1', folder, '/home/me/mockups/after-states.png')!;
    expect(host.add).toHaveBeenLastCalledWith('d1',
      { path: '/home/me/mockups/after-states.png', name: 'after-states.png', owner: 'gone-term', host: hub }, { beside: folder });
    expect(processes.find((p) => p.id === file)?.viewerHost).toEqual(hub);
  });

  it('a panel on another host is not the same binding, even with the same owner and path', () => {
    const { host, panels } = setup();
    panels.open('d1', '/srv/a.png', { owner: 'term', host: { kind: 'workspace', uri: 'workspace://me@hub' } });
    expect(panels.open('d1', '/srv/a.png', { owner: 'term', host: { kind: 'wsl', uri: 'wsl://Ubuntu' } })).toBe('viewer-2');
    expect(panels.open('d1', '/srv/a.png', { owner: 'term', host: { kind: 'workspace', uri: 'workspace://me@hub' } })).toBe('viewer-1');
    expect(host.add).toHaveBeenCalledTimes(2);
  });

  it('a folder whose file panel was closed opens the next file in a new one', () => {
    const { host, panels, processes } = setup();
    const folder = panels.open('d1', '/srv/clips', { owner: 'term' })!;
    const first = panels.openFromFolder('d1', folder, '/srv/clips/take1.mp4')!;
    processes.splice(processes.findIndex((p) => p.id === first), 1);
    expect(panels.openFromFolder('d1', folder, '/srv/clips/take2.mp4')).not.toBe(first);
    expect(host.add).toHaveBeenCalledTimes(3);
  });

  it('records which panel a folder opens its files in, once per change', () => {
    const { panels, writer } = setup();
    const folder = panels.open('d1', '/srv/clips', { owner: 'term' })!;
    const file = panels.openFromFolder('d1', folder, '/srv/clips/take1.mp4')!;
    panels.openFromFolder('d1', folder, '/srv/clips/take2.mp4');
    expect(writer.record).toHaveBeenCalledTimes(1);
    expect(writer.record).toHaveBeenCalledWith('d1', folder, file);
  });

  it('after a reload a folder panel still opens the next file in the panel it opened the last one in', () => {
    // The panels come back from the layout; the link comes back from the folder panel's attachment.
    const { host, panels, processes, links } = setup();
    processes.push(
      { id: 'folder', type: 'viewer', name: 'clips', command: '/srv/clips', state: 'running', startedAt: '', viewerOwnerProcessId: 'term' } as DesktopProcess,
      { id: 'file', type: 'viewer', name: 'take1.mp4', command: '/srv/clips/take1.mp4', state: 'running', startedAt: '', viewerOwnerProcessId: 'term' } as DesktopProcess
    );
    links.restore('d1', [{ kind: FOLDER_FILE_KIND, payload: { folder: 'folder', file: 'file' } }], processes);
    expect(panels.openFromFolder('d1', 'folder', '/srv/clips/take2.mp4')).toBe('file');
    expect(host.add).not.toHaveBeenCalled();
    expect(processes.find((p) => p.id === 'file')?.command).toBe('/srv/clips/take2.mp4');
  });

  it('a recorded link whose file panel did not come back is forgotten, and the next file opens a panel afresh', () => {
    const { host, panels, processes, links, writer } = setup();
    processes.push({ id: 'folder', type: 'viewer', name: 'clips', command: '/srv/clips', state: 'running', startedAt: '', viewerOwnerProcessId: 'term' } as DesktopProcess);
    links.restore('d1', [
      { kind: FOLDER_FILE_KIND, payload: { folder: 'folder', file: 'closed-panel' } },
      { kind: 'viewer', payload: { path: '/x' } }
    ], processes);
    expect(writer.forget).toHaveBeenCalledWith('folder');
    expect(writer.forget).toHaveBeenCalledTimes(1);
    expect(panels.openFromFolder('d1', 'folder', '/srv/clips/take2.mp4')).toBe('viewer-1');
    expect(host.add).toHaveBeenCalledTimes(1);
  });

  it('pins a panel to the path the host resolved', () => {
    const { host, panels } = setup();
    const id = panels.open('d1', 'clips/take1.mp4', { owner: 'term' })!;
    panels.pin(id, '/home/u/clips/take1.mp4');
    expect(host.update).toHaveBeenCalledWith(id, { path: '/home/u/clips/take1.mp4', name: 'take1.mp4' });
  });

  it('opens nothing for a blank path, and names a folder by its last segment', () => {
    const { host, panels } = setup();
    expect(panels.open('d1', '  ')).toBeNull();
    expect(host.add).not.toHaveBeenCalled();
    expect(viewerPanelName('/srv/clips/')).toBe('clips');
    expect(viewerPanelName('C:\\Users\\u\\Videos')).toBe('Videos');
  });
});
