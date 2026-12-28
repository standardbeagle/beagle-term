import { describe, it, expect } from 'vitest';
import { asksWords, badgeCount, dockFigures, dockRingAlert, dockStatusBadges, markHoverRows, dockStatusMark, formatMem, previewScale, MIN_PREVIEW_SCALE, type DockStatusFacts } from './dock-tile';
import { dockOrb, orbSaysStatus } from './dock-tile';

const facts = (f: Partial<DockStatusFacts>): DockStatusFacts => ({ state: 'ready', exited: false, suspended: false, hasError: false, ...f });

describe('a compact icon\'s status mark', () => {
  it('has none for ready or working: the ring already says them', () => {
    expect(dockStatusMark(facts({}))).toBeNull();
    expect(dockStatusMark(facts({ state: 'working' }))).toBeNull();
  });

  it('shows the one most urgent thing', () => {
    expect(dockStatusMark(facts({ exited: true, exitCode: 2, state: 'needs-input' }))).toMatchObject({ key: 'exited', label: 'exit 2' });
    // Only what the daemon calls the machinery's fault is a failure.
    expect(dockStatusMark(facts({ exited: true, exitCode: 127, exitOutcome: { outcome: 'infra-failed', cause: 'tool-missing', alerts: true } }))).toMatchObject({ label: 'failed · exit 127' });
    expect(dockStatusMark(facts({ interrupted: 'daemon restarted', state: 'needs-input' }))?.key).toBe('interrupted');
    expect(dockStatusMark(facts({ state: 'needs-input', hasError: true }))).toMatchObject({ key: 'needs-input', tone: 'attention' });
    expect(dockStatusMark(facts({ state: 'disconnected', hasError: true }))?.key).toBe('disconnected');
    expect(dockStatusMark(facts({ hasError: true, suspended: true }))?.key).toBe('error');
    expect(dockStatusMark(facts({ suspended: true, state: 'stalled' }))?.key).toBe('suspended');
    expect(dockStatusMark(facts({ state: 'stalled' }))).toMatchObject({ key: 'stalled', label: 'quiet' });
  });
});

describe('a compact icon\'s badges', () => {
  it('keeps the program’s own words and the resource figures apart', () => {
    const f = {
      cpuPercent: 42.4, rssBytes: 300 * 1024 * 1024,
      status: [{ key: 'tests', value: '12/40' }, { key: 'phase', value: 'build' }, { key: 'extra', value: 'x' }]
    };
    expect(dockStatusBadges(f).map((x) => x.text)).toEqual(['tests 12/40', 'phase build']);
    expect(dockFigures(f).map((x) => [x.kind, x.text])).toEqual([['cpu', '42%'], ['memory', '300M']]);
  });

  it('says every mark in words on the details card', () => {
    const rows = markHoverRows({ asks: 1, unread: 2, figures: dockFigures({ cpuPercent: 5 }) });
    expect(rows.map((r) => `${r.label}: ${r.value}`)).toEqual([
      `Questions: ${asksWords(1)}`, 'Messages: 2 unread messages — its agent has not read them', 'CPU: 5.0% of a core'
    ]);
    expect(markHoverRows({ asks: 0, unread: 0, figures: [] })).toEqual([]);
  });

  it('leaves out what was not measured, rather than showing 0', () => {
    expect(dockFigures({ cpuPercent: null, rssBytes: undefined })).toEqual([]);
    expect(dockFigures({ cpuPercent: 0 }).map((b) => b.text)).toEqual(['0%']);
  });

  it('keeps counts and sizes short', () => {
    expect(badgeCount(7)).toBe('7');
    expect(badgeCount(150)).toBe('99+');
    expect(formatMem(1)).toBe('1M');
    expect(formatMem(1536 * 1024 * 1024)).toBe('1.5G');
    expect(formatMem(20 * 1024 * 1024 * 1024)).toBe('20G');
  });
});

describe('a preview\'s scale', () => {
  it('fits the screen to the column, never enlarges it, and never shrinks it to a smear', () => {
    expect(previewScale(300, 600)).toBe(0.5);
    expect(previewScale(800, 600)).toBe(1);
    expect(previewScale(100, 2000)).toBe(MIN_PREVIEW_SCALE);
    expect(previewScale(0, 600)).toBe(1);
  });
});

describe('when a compact icon throbs (a needs-input ring always does)', () => {
  it('never for business as usual', () => {
    for (const status of [undefined, 'stalled', 'suspended', 'disconnected', 'exited'] as const) {
      expect(dockRingAlert({ asks: 0, fresh: false, status })).toBeUndefined();
    }
  });

  it('holds while a question is open, and says a failure or a loss a few times', () => {
    expect(dockRingAlert({ asks: 1, fresh: true })).toBe('hold');
    expect(dockRingAlert({ asks: 1, fresh: true, status: 'error' })).toBe('hold');
    expect(dockRingAlert({ asks: 0, fresh: false, status: 'error' })).toBe('brief');
    expect(dockRingAlert({ asks: 0, fresh: false, status: 'interrupted' })).toBe('brief');
  });

  it('stays lit and still for a question that was opened and not answered', () => {
    expect(dockRingAlert({ asks: 1, fresh: false })).toBe('seen');
    expect(dockRingAlert({ asks: 2, fresh: false, status: 'error' })).toBe('seen');
    expect(dockRingAlert({ asks: 1, fresh: false, status: 'exited' })).toBeUndefined();
  });

  it('not for a program that has exited, whatever it last asked', () => {
    expect(dockRingAlert({ asks: 1, fresh: true, status: 'exited' })).toBeUndefined();
  });
});

describe('dockOrb (Decision 8: the dock speaks the same shapes)', () => {
  it('draws the header\'s orb for each state', () => {
    expect(dockOrb({ state: 'needs-input', exited: false, agent: true })).toBe('needs');
    expect(dockOrb({ state: 'working', exited: false, agent: true })).toBe('working');
    expect(dockOrb({ state: 'ready', exited: false, agent: true })).toBe('idle');
    expect(dockOrb({ state: 'ready', exited: false, agent: false })).toBe('shell');
    expect(dockOrb({ state: 'stalled', exited: false, agent: false })).toBe('stalled');
    expect(dockOrb({ state: 'disconnected', exited: false, agent: false })).toBe('off');
    expect(dockOrb({ state: 'ready', exited: true, exitCode: 0, agent: false })).toBe('done');
    expect(dockOrb({ state: 'ready', exited: true, exitCode: 2, agent: false })).toBe('fail');
    expect(dockOrb({ state: 'ready', exited: true, agent: false })).toBe('exit');
  });

  it('leaves the corner glyph only for what the orb cannot say', () => {
    expect(orbSaysStatus('needs-input')).toBe(true);
    expect(orbSaysStatus('exited')).toBe(true);
    expect(orbSaysStatus('interrupted')).toBe(false);
    expect(orbSaysStatus('error')).toBe(false);
    expect(orbSaysStatus('suspended')).toBe(false);
  });
});

describe('dockOrb — background work behind a finished turn', () => {
  it('is the background orb, as on the rail, and never the live-turn spinner', () => {
    expect(dockOrb({ state: 'working', exited: false, agent: true, background: true })).toBe('background');
    expect(dockOrb({ state: 'working', exited: false, agent: true })).toBe('working');
    expect(dockOrb({ state: 'needs-input', exited: false, agent: true, background: true })).toBe('needs');
  });
});
