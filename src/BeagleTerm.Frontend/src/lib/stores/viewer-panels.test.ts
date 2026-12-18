import { describe, it, expect, vi } from 'vitest';

// The real stores are not needed: the panels speak to the layout through the host they are given.
vi.mock('./desktop.svelte', () => ({ desktopStore: {} }));
vi.mock('./dock.svelte', () => ({ dockStore: {} }));

import { createViewerPanels, viewerPanelName, type ViewerPanelHost } from './viewer-panels';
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
        ...(viewer.owner ? { viewerOwnerProcessId: viewer.owner } : {})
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
  return { host, processes, panels: createViewerPanels(host) };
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

  it('a folder whose file panel was closed opens the next file in a new one', () => {
    const { host, panels, processes } = setup();
    const folder = panels.open('d1', '/srv/clips', { owner: 'term' })!;
    const first = panels.openFromFolder('d1', folder, '/srv/clips/take1.mp4')!;
    processes.splice(processes.findIndex((p) => p.id === first), 1);
    expect(panels.openFromFolder('d1', folder, '/srv/clips/take2.mp4')).not.toBe(first);
    expect(host.add).toHaveBeenCalledTimes(3);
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
