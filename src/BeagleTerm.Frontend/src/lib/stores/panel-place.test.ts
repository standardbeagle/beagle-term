import { beforeEach, describe, expect, it, vi } from 'vitest';

let elsewhere: { processId: string; hostKey: string; sessionManagerId?: string } | undefined;
vi.mock('./console.svelte', () => ({ consoleStore: { shellAt: () => elsewhere } }));
vi.mock('./environment.svelte', () => ({ environmentStore: { getSessionInfo: (id: string) => (id === 'sess-home' ? { cwd: '/home/dev' } : null) } }));
vi.mock('./process-identity', () => ({ daemonFolderOf: (p: { id: string }) => `/folder/of/${p.id}` }));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { getCwd: (id?: string) => (id === 'sm-server' ? '/srv/shop' : undefined) } }));

import { panelFolder, panelSession } from './panel-place';
import type { DesktopProcess } from '../types/desktop';

const row = (type: string): DesktopProcess =>
  ({ id: 'p1', type, name: 'p1', state: 'running', startedAt: '', sessionId: 'sess-home', sessionManagerId: 'sm-home' }) as DesktopProcess;

beforeEach(() => { elsewhere = undefined; });

describe('what the panels beside a desktop read', () => {
  it('is the console\'s own machine while its commands run there', () => {
    expect([panelSession(row('powershell')), panelFolder(row('powershell'))]).toEqual(['sm-home', '/home/dev']);
  });

  it('is the machine its next command runs on, session and folder together', () => {
    elsewhere = { processId: 'm2', hostKey: 'ssh:server', sessionManagerId: 'sm-server' };
    expect([panelSession(row('powershell')), panelFolder(row('powershell'))]).toEqual(['sm-server', '/srv/shop']);
  });

  it('is nothing while that machine is not connected, never the console\'s own', () => {
    elsewhere = { processId: 'm2', hostKey: 'ssh:server' };
    expect([panelSession(row('powershell')), panelFolder(row('powershell'))]).toEqual([undefined, undefined]);
  });

  it('is a terminal\'s own folder, and none for a page', () => {
    expect([panelSession(row('pty')), panelFolder(row('pty'))]).toEqual(['sm-home', '/folder/of/p1']);
    expect(panelFolder(row('browser'))).toBeUndefined();
    expect(panelSession(undefined)).toBeUndefined();
  });
});
