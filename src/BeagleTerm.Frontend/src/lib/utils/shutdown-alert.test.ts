import { describe, it, expect } from 'vitest';
import {
  alertPhase,
  alertSummary,
  busyPhrase,
  formatCountdown,
  labelsFor,
  parseShutdownPlan,
  remainingSeconds,
  shownReason,
  terminalGroups,
  terminalLine,
  unsavedSummary
} from './shutdown-alert';

const wire = {
  id: 'sd-1-abc',
  action: 'replace',
  reason: 'replaced by a newer build',
  requestedBy: 'window',
  state: 'pending',
  whenIdle: false,
  remainingMs: 24_000,
  working: 1,
  terminals: [
    { processId: 'p1', paneId: '%1', name: 'claude', state: 'working' },
    { processId: 'p2', paneId: null, name: 'bash', state: 'idle' },
    { processId: 'p3', name: 'codex', state: 'needs-input' },
    { processId: 'p4', name: 'odd', state: 'weird' }
  ]
};

describe('parseShutdownPlan', () => {
  it('reads the daemon wire and anchors the deadline on this clock', () => {
    const plan = parseShutdownPlan(wire, 1_000_000)!;
    expect(plan.id).toBe('sd-1-abc');
    expect(plan.action).toBe('replace');
    expect(plan.deadlineAt).toBe(1_024_000);
    expect(plan.working).toBe(1);
    expect(plan.terminals.map((t) => t.state)).toEqual(['working', 'idle', 'needs-input', 'unknown']);
    expect(plan.terminals[2].paneId).toBeNull();
  });

  it('refuses what has no id', () => {
    expect(parseShutdownPlan({ action: 'stop' }, 0)).toBeNull();
    expect(parseShutdownPlan(null, 0)).toBeNull();
  });

  it('counts the working terminals itself when the daemon sent no count', () => {
    const { working: _w, ...rest } = wire;
    expect(parseShutdownPlan(rest, 0)!.working).toBe(1);
  });
});

describe('the question about unsaved text', () => {
  const asking = parseShutdownPlan({ ...wire, untilIdle: true, working: 0, unsaved: [{ processId: 'p2', name: 'bash', state: 'idle' }] }, 0)!;

  it('is a phase of its own, also when nothing is left to wait for, and ends with the wait', () => {
    expect(alertPhase(asking)).toBe('ask');
    expect(alertPhase({ ...asking, state: 'proceeding' })).toBe('going');
    expect(alertPhase({ ...asking, unsaved: [], needsInput: 0 })).toBe('going');
    expect(parseShutdownPlan(wire, 0)!.unsaved).toEqual([]);
  });

  it('says what is lost, or that it goes on trying', () => {
    expect(unsavedSummary(asking, 'devbox', false)).toBe(
      'Could not save earlier output from 1 terminal on devbox. The server will be replaced once saving succeeds. Replace now?');
    expect(unsavedSummary({ ...asking, live: true, unsaved: [...asking.unsaved, ...asking.unsaved] }, 'devbox', true)).toBe(
      'Still trying to save earlier output from 2 terminals on devbox. Upgrades the server once it is saved.');
    expect(unsavedSummary({ ...asking, cutsWork: true, working: 2 }, 'devbox', false)).toContain(
      'on devbox. Replacing the server stops 2 running programs. The server will be replaced');
    expect(unsavedSummary({ ...asking, live: true, cutsWork: true, working: 1 }, 'devbox', false)).toBe(
      'Could not save earlier output from 1 terminal on devbox. Upgrading the server stops 1 running program. The server will be upgraded once saving succeeds. Upgrade now?');
  });
});

describe('countdown', () => {
  it('rounds up and never goes negative', () => {
    expect(remainingSeconds({ deadlineAt: 10_500 }, 10_000)).toBe(1);
    expect(remainingSeconds({ deadlineAt: 9_000 }, 10_000)).toBe(0);
  });

  it('formats m:ss', () => {
    expect(formatCountdown(24)).toBe('0:24');
    expect(formatCountdown(125)).toBe('2:05');
    expect(formatCountdown(-3)).toBe('0:00');
  });
});

describe('terminalGroups', () => {
  it('lists the working terminals first and leaves empty states out', () => {
    const groups = terminalGroups(parseShutdownPlan(wire, 0)!.terminals);
    expect(groups.map((g) => g.state)).toEqual(['working', 'needs-input', 'idle', 'unknown']);
    expect(terminalGroups([])).toEqual([]);
  });
});

describe('words', () => {
  it('names the three choices for a replace and for a stop', () => {
    expect(labelsFor('replace')).toMatchObject({ now: 'Replace now', whenIdle: 'Drain, then replace', cancel: 'Keep older server' });
    expect(labelsFor('stop')).toMatchObject({ now: 'Stop now', whenIdle: 'Stop when idle', cancel: 'Cancel' });
  });

  it('says how many terminals Replace now stops', () => {
    expect(labelsFor('replace', 4).now).toBe('Replace now — stops 4 terminals');
    expect(labelsFor('replace', 1).now).toBe('Replace now — stops 1 terminal');
  });

  it('names a terminal by what it runs, where, and what it is doing', () => {
    expect(terminalLine({ name: 'claude', cwd: '~/work/core/agnt', state: 'working' })).toBe('claude in ~/work/core/agnt — working');
    expect(terminalLine({ name: 'codex', cwd: null, state: 'needs-input' })).toBe('codex — waiting for you');
    expect(busyPhrase(2, 1)).toBe('2 working, 1 waiting for you');
    expect(busyPhrase(0, 0)).toBeNull();
  });

  it('words an until-idle plan with no countdown', () => {
    const plan = { ...parseShutdownPlan({ ...wire, untilIdle: true, needsInput: 1 }, 0)! };
    expect(plan.untilIdle).toBe(true);
    expect(plan.terminals[0].cwd).toBeNull();
    expect(alertSummary(plan, 'hub', 0)).toBe('Drain: the session server on hub will be replaced when its terminals are idle - waiting on 1 working, 1 waiting for you. New terminals wait; running ones continue');
    expect(alertSummary({ ...plan, working: 0, needsInput: 0 }, 'hub', 0)).toBe('Replacing the session server on hub now - every terminal is idle');
  });

  it('says who is still working and how long is left', () => {
    const plan = parseShutdownPlan(wire, 0)!;
    expect(alertSummary(plan, 'devbox', 0)).toBe('The session server on devbox will be replaced in 0:24 - 1 still working');
    expect(alertSummary({ ...plan, whenIdle: true, working: 0 }, 'devbox', 0)).toContain('when every terminal is idle, or in 0:24 - nothing is working');
    expect(alertSummary({ ...plan, state: 'proceeding' }, 'devbox', 0)).toBe('Replacing the session server on devbox now');
  });
});

describe('the phase decides the words and the buttons together', () => {
  const base = { state: 'pending' as const, untilIdle: false, working: 1, needsInput: 0 };

  it('offers the choices while the daemon waits', () => {
    expect(alertPhase(base)).toBe('choose');
    expect(alertPhase({ ...base, untilIdle: true })).toBe('choose');
    expect(alertPhase({ ...base, untilIdle: true, working: 0, needsInput: 1 })).toBe('choose');
  });

  it('shows progress, with nothing to choose, once the wait is over', () => {
    expect(alertPhase({ ...base, state: 'proceeding' })).toBe('going');
    // Until-idle with nothing busy proceeds on the daemon's next tick: "will be replaced now" beside Replace now and
    // Keep older server offered a choice already made.
    expect(alertPhase({ ...base, untilIdle: true, working: 0, needsInput: 0 })).toBe('going');
  });

  it('does not repeat the default replace reason the summary already says', () => {
    expect(shownReason({ action: 'replace', reason: 'replaced by a newer build' })).toBeNull();
    expect(shownReason({ action: 'replace', reason: '' })).toBeNull();
    expect(shownReason({ action: 'replace', reason: 'moving to the new disk' })).toBe('moving to the new disk');
    expect(shownReason({ action: 'stop', reason: 'replaced by a newer build' })).toBe('replaced by a newer build');
  });

  it('carries the instance that holds the plan', () => {
    expect(parseShutdownPlan({ id: 'sd-1', instanceId: 'd1' }, 0)!.instanceId).toBe('d1');
    expect(parseShutdownPlan({ id: 'sd-1' }, 0)!.instanceId).toBeNull();
  });
});

describe('a live-upgrade plan (the daemon hands its terminals over)', () => {
  const live = {
    id: 'sd-9', action: 'replace', reason: 'replaced by a newer build', state: 'pending', untilIdle: true,
    liveUpgrade: true, moving: 5, working: 1, needsInput: 0,
    terminals: [{ processId: 'p1', name: 'claude', state: 'working' }]
  };

  it('reads the daemon\'s live answer', () => {
    const plan = parseShutdownPlan(live, 0)!;
    expect(plan.live).toBe(true);
    expect(plan.moving).toBe(5);
    expect(parseShutdownPlan({ id: 'x' }, 0)!.live).toBe(false);
  });

  it('is worded as an upgrade that keeps the terminals running', () => {
    const plan = parseShutdownPlan(live, 0)!;
    expect(alertSummary(plan, 'hub', 0)).toBe('The session server on hub will be upgraded when what cannot move is idle - waiting on 1 working - 5 terminals keep running');
    expect(alertSummary({ ...plan, working: 0 }, 'hub', 0)).toBe('Upgrading the session server on hub now - 5 terminals keep running');
    expect(labelsFor('replace', 1, true)).toMatchObject({ now: 'Upgrade now — stops 1 terminal that cannot move', whenIdle: 'Upgrade when idle' });
    expect(labelsFor('replace', 0, true).now).toBe('Upgrade now — terminals keep running');
    // Never for a stop, and never without the daemon's word.
    expect(labelsFor('stop', 1, true).now).toBe('Stop now — stops 1 terminal');
    expect(labelsFor('replace', 1).now).toBe('Replace now — stops 1 terminal');
  });
});
