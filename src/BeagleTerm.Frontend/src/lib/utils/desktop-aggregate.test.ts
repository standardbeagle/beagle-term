import { describe, expect, it } from 'vitest';
import { desktopActivityState, desktopBadge, desktopConnectionIndicator, desktopStateIndicator } from './desktop-aggregate';

describe('desktopActivityState', () => {
  it('rests at ready', () => {
    expect(desktopActivityState({ needsInput: false, executing: false })).toBe('ready');
    expect(desktopActivityState({ needsInput: false, connection: 'connected', executing: false })).toBe('ready');
  });

  it('shows work in flight', () => {
    expect(desktopActivityState({ needsInput: false, executing: true })).toBe('working');
    expect(desktopActivityState({ needsInput: false, connection: 'reconnecting', executing: true })).toBe('working');
  });

  it.each(['disconnected', 'failed'] as const)('a %s host outranks work in flight', (connection) => {
    expect(desktopActivityState({ needsInput: false, connection, executing: true })).toBe('disconnected');
  });

  it('a reconnecting host is not reported as disconnected', () => {
    expect(desktopActivityState({ needsInput: false, connection: 'reconnecting', executing: false })).toBe('ready');
  });

  it('a question outranks everything, a dropped host included', () => {
    expect(desktopActivityState({ needsInput: true, connection: 'failed', executing: true })).toBe('needs-input');
    expect(desktopActivityState({ needsInput: true, executing: false })).toBe('needs-input');
  });
});

describe('desktopConnectionIndicator', () => {
  it('shows nothing for a desktop with no remote process, whatever the managers say', () => {
    expect(desktopConnectionIndicator(false, undefined)).toBeUndefined();
    expect(desktopConnectionIndicator(false, 'failed')).toBeUndefined();
  });

  it('shows the worst state of a remote desktop, and connected while none is known', () => {
    expect(desktopConnectionIndicator(true, 'reconnecting')).toBe('reconnecting');
    expect(desktopConnectionIndicator(true, undefined)).toBe('connected');
  });
});

describe('desktopStateIndicator', () => {
  it('is none for a desktop without processes', () => {
    expect(desktopStateIndicator(0, false, false)).toEqual({ idle: false, executing: false, error: false, none: true });
  });

  it('is idle for a desktop with processes doing nothing', () => {
    expect(desktopStateIndicator(2, false, false)).toEqual({ idle: true, executing: false, error: false, none: false });
  });

  it('executing hides an error', () => {
    expect(desktopStateIndicator(1, true, true)).toEqual({ idle: false, executing: true, error: false, none: false });
  });

  it('shows an error once nothing is executing', () => {
    expect(desktopStateIndicator(1, false, true)).toEqual({ idle: false, executing: false, error: true, none: false });
  });

  it('keeps the classes non-exclusive, as the card always set them', () => {
    expect(desktopStateIndicator(0, true, false)).toEqual({ idle: false, executing: true, error: false, none: true });
  });
});

describe('desktopBadge (the parent aggregate, spec §2.4)', () => {
  const quiet = { needsInput: false, executing: false, failed: false, unseen: false };

  it('a quiet desktop carries no badge', () => {
    expect(desktopBadge(quiet)).toBeNull();
    expect(desktopBadge({ ...quiet, connection: 'connected' })).toBeNull();
    expect(desktopBadge({ ...quiet, connection: 'reconnecting' })).toBeNull();
  });

  it('ranks needs-you > failed > disconnected > unseen > working', () => {
    const all = { needsInput: true, executing: false, failed: true, unseen: true, connection: 'failed' as const };
    expect(desktopBadge(all)).toBe('needs');
    expect(desktopBadge({ ...all, needsInput: false })).toBe('fail');
    expect(desktopBadge({ ...all, needsInput: false, failed: false })).toBe('off');
    expect(desktopBadge({ ...all, needsInput: false, failed: false, connection: 'connected' })).toBe('unseen');
    expect(desktopBadge({ ...quiet, executing: true })).toBe('working');
  });

  it('unseen outranks work in flight', () => {
    expect(desktopBadge({ ...quiet, executing: true, unseen: true })).toBe('unseen');
  });

  it('a failure that is being re-run is shown as the work, not the old failure', () => {
    // Mirrors `.state-indicator`: error is `hasError && !executing`.
    expect(desktopBadge({ ...quiet, executing: true, failed: true })).toBe('working');
  });

  it('agrees with the desktop ring wherever the ring has a word', () => {
    for (const needsInput of [false, true]) {
      for (const executing of [false, true]) {
        for (const connection of [undefined, 'connected', 'reconnecting', 'disconnected', 'failed'] as const) {
          const ring = desktopActivityState({ needsInput, executing, connection });
          const badge = desktopBadge({ needsInput, executing, connection, failed: false, unseen: false });
          const expected = { 'needs-input': 'needs', disconnected: 'off', working: 'working', ready: null }[ring as string];
          expect(badge).toBe(expected);
        }
      }
    }
  });
});
