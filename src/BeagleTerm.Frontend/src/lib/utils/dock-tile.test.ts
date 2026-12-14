import { describe, it, expect } from 'vitest';
import { badgeCount, dockBadges, dockRingAlert, dockStatusMark, formatMem, previewScale, MIN_PREVIEW_SCALE, type DockStatusFacts } from './dock-tile';

const facts = (f: Partial<DockStatusFacts>): DockStatusFacts => ({ state: 'ready', exited: false, suspended: false, hasError: false, ...f });

describe('a compact icon\'s status mark', () => {
  it('has none for ready or working: the ring already says them', () => {
    expect(dockStatusMark(facts({}))).toBeNull();
    expect(dockStatusMark(facts({ state: 'working' }))).toBeNull();
  });

  it('shows the one most urgent thing', () => {
    expect(dockStatusMark(facts({ exited: true, exitCode: 2, state: 'needs-input' }))).toMatchObject({ key: 'exited', label: 'exited (2)' });
    expect(dockStatusMark(facts({ interrupted: 'daemon restarted', state: 'needs-input' }))?.key).toBe('interrupted');
    expect(dockStatusMark(facts({ state: 'needs-input', hasError: true }))).toMatchObject({ key: 'needs-input', tone: 'attention' });
    expect(dockStatusMark(facts({ state: 'disconnected', hasError: true }))?.key).toBe('disconnected');
    expect(dockStatusMark(facts({ hasError: true, suspended: true }))?.key).toBe('error');
    expect(dockStatusMark(facts({ suspended: true, state: 'stalled' }))?.key).toBe('suspended');
    expect(dockStatusMark(facts({ state: 'stalled' }))).toMatchObject({ key: 'stalled', label: 'gone quiet' });
  });
});

describe('a compact icon\'s badges', () => {
  it('orders asks, messages, program badges, CPU, memory', () => {
    const b = dockBadges({
      asks: 1, messages: 3, cpuPercent: 42.4, rssBytes: 300 * 1024 * 1024,
      status: [{ key: 'tests', value: '12/40' }, { key: 'phase', value: 'build' }, { key: 'extra', value: 'x' }]
    });
    expect(b.map((x) => x.kind)).toEqual(['asks', 'messages', 'status', 'status', 'cpu', 'mem']);
    expect(b.map((x) => x.text)).toEqual(['1', '✉3', 'tests 12/40', 'phase build', '42%', '300M']);
    expect(b[0].title).toBe('1 question for you');
  });

  it('leaves out what was not measured, rather than showing 0', () => {
    expect(dockBadges({ asks: 0, messages: 0, cpuPercent: null, rssBytes: undefined })).toEqual([]);
    expect(dockBadges({ asks: 0, messages: 0, cpuPercent: 0 }).map((b) => b.text)).toEqual(['0%']);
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
      expect(dockRingAlert({ asks: 0, status })).toBeUndefined();
    }
  });

  it('holds while a question is open, and says a failure or a loss a few times', () => {
    expect(dockRingAlert({ asks: 1 })).toBe('hold');
    expect(dockRingAlert({ asks: 1, status: 'error' })).toBe('hold');
    expect(dockRingAlert({ asks: 0, status: 'error' })).toBe('brief');
    expect(dockRingAlert({ asks: 0, status: 'interrupted' })).toBe('brief');
  });

  it('not for a program that has exited, whatever it last asked', () => {
    expect(dockRingAlert({ asks: 1, status: 'exited' })).toBeUndefined();
  });
});
