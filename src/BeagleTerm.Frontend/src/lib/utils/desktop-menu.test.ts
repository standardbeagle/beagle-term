import { describe, expect, it } from 'vitest';
import {
  buildDesktopMenu,
  closeDesktopQuestion,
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
    hosts: [],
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
    disconnectHost: (...a) => { calls.push(['disconnectHost', ...a]); }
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
  it('offers the layout files of the desktop it was opened on', () => {
    const { acts, calls } = recorder();
    acts.layout = (...a) => { calls.push(['layout', ...a]); };
    const f = facts();
    const items = buildDesktopMenu(f, acts);
    item(items, 'Save Layout…').action();
    item(items, 'Open Layout…').action();
    expect(calls).toEqual([['layout', 'save', f.desktopId], ['layout', 'open', f.desktopId]]);
  });

  it('opens no menu for a desktop that is not open here', () => {
    expect(buildDesktopMenu(facts({ desktopId: 'gone' }), recorder().acts)).toBeNull();
  });

  it('offers the six always-present items, in order, for a local desktop', () => {
    const items = buildDesktopMenu(facts(), recorder().acts);
    expect(items?.map((i) => i.label)).toEqual(SIX);
  });

  it('leads with New Process… when it can start one, and starts it on this desktop', () => {
    const r = recorder();
    const calls: unknown[][] = [];
    const items = buildDesktopMenu(facts(), { ...r.acts, newProcess: (id) => { calls.push(['newProcess', id]); } });
    expect(items?.map((i) => i.label)).toEqual(['New Process…', ...SIX]);
    item(items, 'New Process…').action();
    expect(calls).toEqual([['newProcess', 'b']]);
  });

  it('appends Disconnect for each remote host (§4.2)', () => {
    const items = buildDesktopMenu(
      facts({
        hosts: [{ key: 'u@devbox:22', label: 'devbox', state: 'connected' }, { key: 'Ubuntu', label: 'Ubuntu' }]
      }),
      recorder().acts
    );
    expect(items?.map((i) => i.label)).toEqual([...SIX, 'Disconnect devbox…', 'Disconnect Ubuntu…']);
  });

  it('offers Disconnect for a host that is reconnecting, and never Detach', () => {
    const items = buildDesktopMenu(facts({ hosts: [{ key: 'h', label: 'h', state: 'reconnecting' }] }), recorder().acts);
    expect(items?.map((i) => i.label)).toEqual([...SIX, 'Disconnect h…']);
    expect(item(items, 'Disconnect h…').disabled).toBe(false);
  });

  it.each(['disconnected', 'failed'] as const)('disables Disconnect once the host is already %s', (state) => {
    const items = buildDesktopMenu(facts({ hosts: [{ key: 'h', label: 'h', state }] }), recorder().acts);
    expect(item(items, 'Disconnect h…').disabled).toBe(true);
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
    expect(declined.confirms).toEqual([closeDesktopQuestion('desk-b', 2)]);
    // A close is a detach, and the question says so — never read as the act that ends the work.
    expect(declined.confirms[0]).toContain('keep running');
    expect(declined.confirms[0]).toContain('Shut Down');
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
    expect(declined.confirms).toEqual(['2 other desktop(s) have running processes. Closing detaches them: they keep running, listed in the sidebar. Close all others anyway?']);
    expect(declined.calls).toEqual([]);

    const accepted = recorder(true);
    item(buildDesktopMenu(busy, accepted.acts), 'Close All Others').action();
    expect(accepted.calls).toEqual([['close', 'a'], ['close', 'c']]);
  });

  it('Disconnect names its host by key', () => {
    const r = recorder();
    const items = buildDesktopMenu(
      facts({ hosts: [{ key: 'u@devbox:22', label: 'devbox', state: 'connected' }] }),
      r.acts
    );
    item(items, 'Disconnect devbox…').action();
    expect(r.calls).toEqual([['disconnectHost', 'u@devbox:22', 'devbox']]);
  });

  it('offers Shut Down beside Close when given the act, for any tab including the last', () => {
    const { acts, calls } = recorder();
    const shut: string[] = [];
    const items = buildDesktopMenu(facts({ desktops: [desk('b')] }), { ...acts, shutdown: (id) => shut.push(id) });
    const labels = items!.map((i) => i.label);
    expect(labels.indexOf('Shut Down…')).toBe(labels.indexOf('Close') + 1);
    const shutdown = item(items, 'Shut Down…');
    expect(shutdown.disabled).toBeFalsy();
    shutdown.action();
    expect(shut).toEqual(['b']);
    expect(calls).toEqual([]);
  });

  it('has no Shut Down without the act', () => {
    const { acts } = recorder();
    expect(buildDesktopMenu(facts(), acts)!.some((i) => i.label === 'Shut Down…')).toBe(false);
  });
});

