import { describe, it, expect } from 'vitest';
import {
  resolveNotificationTarget,
  describeNotificationTarget,
  type NotificationTargetDeps,
  type SourceLocation
} from './notification-target';
import type { NotificationOrigin } from '$lib/types/notification-types';

/**
 * A small world: two tabs (Main, Build) and one detached desktop (Away).
 *   Main  : p-shell (sm-local), p-tile (daemon dp-tile, PTY session pty-7)
 *   Build : p-build (sm-ssh), running a block whose live terminal is daemon dp-block
 *   Away  : p-away (detached)
 */
const processes: Record<string, SourceLocation> = {
  'p-shell': { desktopId: 'main', processId: 'p-shell' },
  'p-tile': { desktopId: 'main', processId: 'p-tile' },
  'p-build': { desktopId: 'build', processId: 'p-build' },
  'p-away': { desktopId: 'away', processId: 'p-away' }
};
const daemon: Record<string, SourceLocation> = {
  'dp-tile': processes['p-tile'],
  'dp-block': processes['p-build']
};
const managers: Record<string, SourceLocation> = {
  'sm-local': processes['p-shell'],
  'sm-ssh': processes['p-build']
};
const sessions: Record<string, SourceLocation> = { 'pty-7': processes['p-tile'] };
const desktops: Record<string, { name: string; detached: boolean }> = {
  main: { name: 'Main', detached: false },
  build: { name: 'Build', detached: false },
  away: { name: 'Away', detached: true }
};

const deps: NotificationTargetDeps = {
  findProcess: (id) => processes[id],
  findDaemonProcess: (id) => daemon[id],
  findSessionManager: (id) => managers[id],
  findSource: (id) => sessions[id] ?? processes[id] ?? daemon[id],
  desktop: (id) => desktops[id]
};

const frontend = (origin?: NotificationOrigin) => ({ sourceId: 'frontend', origin });
const backend = (sourceId: string) => ({ sourceId });

describe('resolveNotificationTarget — frontend origins', () => {
  it('goes to the process the raiser named, on its desktop', () => {
    expect(resolveNotificationTarget(frontend({ processId: 'p-tile' }), deps)).toEqual({
      kind: 'focus', desktopId: 'main', desktopName: 'Main', processId: 'p-tile'
    });
  });

  it('places a daemon process — a block\'s live terminal belongs to the process holding the block', () => {
    expect(resolveNotificationTarget(frontend({ daemonProcessId: 'dp-block' }), deps)).toEqual({
      kind: 'focus', desktopId: 'build', desktopName: 'Build', processId: 'p-build'
    });
  });

  it('places a session manager on the process that uses it', () => {
    expect(resolveNotificationTarget(frontend({ sessionManagerId: 'sm-ssh' }), deps)).toMatchObject({
      kind: 'focus', desktopId: 'build', processId: 'p-build'
    });
  });

  it('goes to just the desktop when that is all the raiser knew', () => {
    expect(resolveNotificationTarget(frontend({ desktopId: 'build' }), deps)).toEqual({
      kind: 'focus', desktopId: 'build', desktopName: 'Build'
    });
  });

  it('falls back to the named desktop when the process has gone', () => {
    // The tile was closed after the notification was raised; its desktop is still a tab.
    expect(resolveNotificationTarget(frontend({ processId: 'p-closed', desktopId: 'main' }), deps)).toEqual({
      kind: 'focus', desktopId: 'main', desktopName: 'Main'
    });
  });

  it('says a detached desktop is detached instead of pretending it can switch to it', () => {
    expect(resolveNotificationTarget(frontend({ processId: 'p-away' }), deps)).toEqual({
      kind: 'detached', desktopId: 'away', desktopName: 'Away'
    });
    expect(resolveNotificationTarget(frontend({ desktopId: 'away' }), deps).kind).toBe('detached');
  });

  it('says a source that was real and is now gone is gone', () => {
    // The desktop was shut down: neither it nor its process exists anywhere.
    expect(resolveNotificationTarget(frontend({ processId: 'p-closed', desktopId: 'shut' }), deps)).toEqual({ kind: 'gone' });
    expect(resolveNotificationTarget(frontend({ desktopId: 'shut' }), deps)).toEqual({ kind: 'gone' });
  });

  it('offers nothing for an app-wide notice', () => {
    expect(resolveNotificationTarget(frontend(), deps)).toEqual({ kind: 'none' });
    expect(resolveNotificationTarget(frontend({}), deps)).toEqual({ kind: 'none' });
  });
});

describe('resolveNotificationTarget — backend sourceIds', () => {
  it('resolves a PTY session id to its tile', () => {
    expect(resolveNotificationTarget(backend('pty-7'), deps)).toEqual({
      kind: 'focus', desktopId: 'main', desktopName: 'Main', processId: 'p-tile'
    });
  });

  it('resolves a daemon process id', () => {
    expect(resolveNotificationTarget(backend('dp-block'), deps)).toMatchObject({ kind: 'focus', processId: 'p-build' });
  });

  it('reports a backend source on a detached desktop as detached', () => {
    expect(resolveNotificationTarget(backend('p-away'), deps).kind).toBe('detached');
  });

  it('never claims an unplaceable backend source is gone — a job id never had a desktop', () => {
    expect(resolveNotificationTarget(backend('job-1234'), deps)).toEqual({ kind: 'none' });
  });

  it('prefers the origin over the sourceId', () => {
    expect(resolveNotificationTarget({ sourceId: 'pty-7', origin: { desktopId: 'build' } }, deps)).toMatchObject({
      desktopId: 'build'
    });
  });
});

describe('describeNotificationTarget', () => {
  it('labels a reachable source as an action, naming the desktop', () => {
    const d = describeNotificationTarget({ kind: 'focus', desktopId: 'main', desktopName: 'Main', processId: 'p' });
    expect(d.action).toBe('Go to source');
    expect(d.label).toContain('“Main”');
    expect(d.note).toBeUndefined();
  });

  it('gives a detached or gone source a note and no action', () => {
    const detached = describeNotificationTarget({ kind: 'detached', desktopId: 'away', desktopName: 'Away' });
    expect(detached.action).toBeUndefined();
    expect(detached.note).toContain('detached desktop “Away”');

    const gone = describeNotificationTarget({ kind: 'gone' });
    expect(gone.action).toBeUndefined();
    expect(gone.note).toBeTruthy();
  });

  it('gives an unplaceable source nothing at all', () => {
    expect(describeNotificationTarget({ kind: 'none' })).toEqual({});
  });
});
