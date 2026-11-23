import { describe, expect, it } from 'vitest';
import {
  buildDesktopMenu,
  remoteSessionManagerIdsOf,
  type DesktopMenuActs,
  type DesktopMenuDesktop,
  type DesktopMenuFacts,
  type DesktopMenuItem
} from './desktop-menu';

function desk(id: string, processCount = 0): DesktopMenuDesktop {
  return { id, name: `desk-${id}`, processCount };
}

function facts(over: Partial<DesktopMenuFacts> = {}): DesktopMenuFacts {
  return {
    desktops: [desk('a'), desk('b'), desk('c')],
    desktopId: 'b',
    hasConnectedRemotes: false,
    remoteSessionManagerIds: [],
    ...over
  };
}

/** Acts that record every call, and answer `confirm` with `answer`. */
function recorder(answer = true) {
  const calls: unknown[][] = [];
  const confirms: string[] = [];
  const acts: DesktopMenuActs = {
    confirm: (m) => { confirms.push(m); return answer; },
    rename: (...a) => { calls.push(['rename', ...a]); },
    create: (...a) => { calls.push(['create', ...a]); },
    close: (...a) => { calls.push(['close', ...a]); },
    reorder: (...a) => { calls.push(['reorder', ...a]); },
    attachSession: (...a) => { calls.push(['attachSession', ...a]); },
    disconnect: (...a) => { calls.push(['disconnect', ...a]); }
  };
  return { acts, calls, confirms };
}

function item(items: DesktopMenuItem[] | null, label: string): DesktopMenuItem {
  const found = items?.find((i) => i.label === label);
  if (!found) throw new Error(`no "${label}" in ${items?.map((i) => i.label).join(', ')}`);
  return found;
}

const SIX = ['Rename', 'Duplicate', 'Close', 'Close All Others', 'Move to Top', 'Move to Bottom'];

describe('buildDesktopMenu', () => {
  it('opens no menu for a desktop that is not open here', () => {
    expect(buildDesktopMenu(facts({ desktopId: 'gone' }), recorder().acts)).toBeNull();
  });

  it('offers the six always-present items, in order, for a local desktop', () => {
    const items = buildDesktopMenu(facts(), recorder().acts);
    expect(items?.map((i) => i.label)).toEqual(SIX);
  });

  it('appends Attach Session while a session manager is connected, then Detach for a remote desktop', () => {
    const items = buildDesktopMenu(
      facts({ hasConnectedRemotes: true, remoteSessionManagerIds: ['sm1'], worstState: 'connected' }),
      recorder().acts
    );
    expect(items?.map((i) => i.label)).toEqual([...SIX, 'Attach Session', 'Detach']);
  });

  it('offers Detach without Attach Session when nothing is connected', () => {
    const items = buildDesktopMenu(facts({ remoteSessionManagerIds: ['sm1'], worstState: 'reconnecting' }), recorder().acts);
    expect(items?.map((i) => i.label)).toEqual([...SIX, 'Detach']);
    expect(item(items, 'Detach').disabled).toBe(false);
  });

  it.each(['disconnected', 'failed'] as const)('disables Detach once the host is already %s', (worstState) => {
    const items = buildDesktopMenu(facts({ remoteSessionManagerIds: ['sm1'], worstState }), recorder().acts);
    expect(item(items, 'Detach').disabled).toBe(true);
  });

  it('disables both Closes on the last desktop, and the Moves at the ends', () => {
    const only = buildDesktopMenu(facts({ desktops: [desk('a')], desktopId: 'a' }), recorder().acts);
    expect(item(only, 'Close').disabled).toBe(true);
    expect(item(only, 'Close All Others').disabled).toBe(true);
    expect(item(only, 'Move to Top').disabled).toBe(true);
    expect(item(only, 'Move to Bottom').disabled).toBe(true);

    const first = buildDesktopMenu(facts({ desktopId: 'a' }), recorder().acts);
    expect(item(first, 'Move to Top').disabled).toBe(true);
    expect(item(first, 'Move to Bottom').disabled).toBe(false);
    expect(item(first, 'Close').disabled).toBe(false);

    const last = buildDesktopMenu(facts({ desktopId: 'c' }), recorder().acts);
    expect(item(last, 'Move to Top').disabled).toBe(false);
    expect(item(last, 'Move to Bottom').disabled).toBe(true);
  });

  it('Rename asks for this desktop, Duplicate creates "<name> (copy)"', () => {
    const r = recorder();
    const items = buildDesktopMenu(facts(), r.acts);
    item(items, 'Rename').action();
    item(items, 'Duplicate').action();
    expect(r.calls).toEqual([['rename', 'b'], ['create', 'desk-b (copy)']]);
  });

  it('moves to the top and to the bottom by index', () => {
    const r = recorder();
    const items = buildDesktopMenu(facts(), r.acts);
    item(items, 'Move to Top').action();
    item(items, 'Move to Bottom').action();
    expect(r.calls).toEqual([['reorder', 1, 0], ['reorder', 1, 2]]);
  });

  it('closes a desktop with no processes without asking', () => {
    const r = recorder(false);
    item(buildDesktopMenu(facts(), r.acts), 'Close').action();
    expect(r.confirms).toEqual([]);
    expect(r.calls).toEqual([['close', 'b']]);
  });

  it('asks before closing a desktop with processes, and keeps it when the answer is no', () => {
    const declined = recorder(false);
    const f = facts({ desktops: [desk('a'), desk('b', 2)] });
    item(buildDesktopMenu(f, declined.acts), 'Close').action();
    expect(declined.confirms).toEqual(['"desk-b" has 2 running process(es). Close anyway?']);
    expect(declined.calls).toEqual([]);

    const accepted = recorder(true);
    item(buildDesktopMenu(f, accepted.acts), 'Close').action();
    expect(accepted.calls).toEqual([['close', 'b']]);
  });

  it('Close All Others asks only when another desktop has processes, and closes every other one', () => {
    const quiet = recorder(false);
    item(buildDesktopMenu(facts({ desktops: [desk('a'), desk('b', 3), desk('c')] }), quiet.acts), 'Close All Others').action();
    expect(quiet.confirms).toEqual([]);
    expect(quiet.calls).toEqual([['close', 'a'], ['close', 'c']]);

    const busy = facts({ desktops: [desk('a', 1), desk('b'), desk('c', 4)] });
    const declined = recorder(false);
    item(buildDesktopMenu(busy, declined.acts), 'Close All Others').action();
    expect(declined.confirms).toEqual(['2 other desktop(s) have running processes. Close all others anyway?']);
    expect(declined.calls).toEqual([]);

    const accepted = recorder(true);
    item(buildDesktopMenu(busy, accepted.acts), 'Close All Others').action();
    expect(accepted.calls).toEqual([['close', 'a'], ['close', 'c']]);
  });

  it('Attach Session targets this desktop; Detach disconnects each remote manager once', () => {
    const r = recorder();
    const items = buildDesktopMenu(
      facts({ hasConnectedRemotes: true, remoteSessionManagerIds: ['sm1', 'sm2'], worstState: 'connected' }),
      r.acts
    );
    item(items, 'Attach Session').action();
    item(items, 'Detach').action();
    expect(r.calls).toEqual([['attachSession', 'b'], ['disconnect', 'sm1'], ['disconnect', 'sm2']]);
  });
});

describe('remoteSessionManagerIdsOf', () => {
  const procs = [
    { id: 'p1', sessionManagerId: 'local' },
    { id: 'p2', sessionManagerId: 'ssh1' },
    { id: 'p3' },
    { id: 'p4', sessionManagerId: 'wsl1' },
    { id: 'p5', sessionManagerId: 'ssh1' }
  ];
  const remote = new Set(['ssh1', 'wsl1']);

  it('lists each remote manager once, in first-seen order, skipping local and unbound processes', () => {
    expect(remoteSessionManagerIdsOf(procs, (p) => remote.has(p.sessionManagerId ?? ''))).toEqual(['ssh1', 'wsl1']);
  });

  it('never asks about a process with no manager', () => {
    const asked: string[] = [];
    remoteSessionManagerIdsOf(procs, (p) => { asked.push(p.id); return false; });
    expect(asked).not.toContain('p3');
  });

  it('is empty for a local-only desktop', () => {
    expect(remoteSessionManagerIdsOf(procs, () => false)).toEqual([]);
  });
});
