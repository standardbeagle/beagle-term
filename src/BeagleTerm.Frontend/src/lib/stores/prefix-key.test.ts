import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { createPrefixKey, isPrefixChord, prefixKeyPreference, PREFIX_TIMEOUT_MS, type PrefixChord } from './prefix-key.svelte';

function kev(key: string, mods: { ctrl?: boolean; shift?: boolean; alt?: boolean; meta?: boolean } = {}, code = ''): KeyboardEvent {
  return {
    key, code,
    ctrlKey: !!mods.ctrl, shiftKey: !!mods.shift, altKey: !!mods.alt, metaKey: !!mods.meta,
    isComposing: false
  } as unknown as KeyboardEvent;
}

const ctrlB = () => kev('b', { ctrl: true });

describe('the prefix key', () => {
  let chord: PrefixChord;
  let prefix: ReturnType<typeof createPrefixKey>;

  beforeEach(() => {
    vi.useFakeTimers();
    chord = 'ctrl+b';
    prefix = createPrefixKey(() => chord);
  });
  afterEach(() => {
    prefix.reset();
    vi.useRealTimers();
  });

  it('defaults to Ctrl+B, the tmux prefix', () => {
    expect(prefixKeyPreference.value).toBe('ctrl+b');
    expect(prefix.label).toBe('Ctrl+B');
  });

  it('arms on the prefix and lets every other key pass while not armed', () => {
    expect(prefix.handle(kev('d'))).toEqual({ kind: 'pass' });
    expect(prefix.handle(kev('d', { ctrl: true }))).toEqual({ kind: 'pass' });
    expect(prefix.armed).toBe(false);
    expect(prefix.handle(ctrlB())).toEqual({ kind: 'armed' });
    expect(prefix.armed).toBe(true);
  });

  it('dispatches the next key to its command and disarms', () => {
    prefix.handle(ctrlB());
    const out = prefix.handle(kev('d'));
    expect(out).toMatchObject({ kind: 'command', binding: { action: 'dock:send' } });
    expect(prefix.armed).toBe(false);
    // Disarmed: the same key is plain input again.
    expect(prefix.handle(kev('d'))).toEqual({ kind: 'pass' });
  });

  it.each([
    ['e', 'dock:focus'],
    ['Tab', 'dock:focus'],
    ['ArrowLeft', 'pane:focus-left'],
    ['ArrowDown', 'pane:focus-down'],
    ['n', 'desktop:next'],
    ['p', 'desktop:prev'],
    ['c', 'process:new'],
    ['x', 'process:kill'],
    ['z', 'pane:zoom'],
    ['s', 'pane:split'],
    ['b', 'sidebar:toggle-collapse'],
  ])('maps %s after the prefix to %s', (key, action) => {
    prefix.handle(ctrlB());
    expect(prefix.handle(kev(key))).toMatchObject({ kind: 'command', binding: { action } });
  });

  it('x asks first; ? (Shift+/) opens the prefix help', () => {
    prefix.handle(ctrlB());
    expect(prefix.handle(kev('x'))).toMatchObject({ binding: { confirm: true } });
    prefix.handle(ctrlB());
    // Shift on its way to `?` neither disarms nor counts as the command key.
    expect(prefix.handle(kev('Shift', { shift: true }))).toEqual({ kind: 'pass' });
    expect(prefix.armed).toBe(true);
    expect(prefix.handle(kev('?', { shift: true }))).toMatchObject({ kind: 'command', binding: { action: 'prefix:help' } });
  });

  it('the prefix twice is the literal prefix for the program (a tmux inside, readline)', () => {
    prefix.handle(ctrlB());
    expect(prefix.handle(ctrlB())).toEqual({ kind: 'literal' });
    expect(prefix.armed).toBe(false);
  });

  it('an unbound key does nothing but say so, and disarms', () => {
    prefix.handle(ctrlB());
    expect(prefix.handle(kev('q'))).toEqual({ kind: 'unknown', key: 'q' });
    expect(prefix.armed).toBe(false);
  });

  it('Esc cancels', () => {
    prefix.handle(ctrlB());
    expect(prefix.handle(kev('Escape'))).toEqual({ kind: 'cancelled' });
    expect(prefix.armed).toBe(false);
  });

  it('disarms by itself after the timeout', () => {
    prefix.handle(ctrlB());
    vi.advanceTimersByTime(PREFIX_TIMEOUT_MS - 1);
    expect(prefix.armed).toBe(true);
    vi.advanceTimersByTime(1);
    expect(prefix.armed).toBe(false);
    expect(prefix.handle(kev('d'))).toEqual({ kind: 'pass' });
  });

  it('follows the setting: another prefix, or none', () => {
    chord = 'ctrl+a';
    expect(prefix.handle(ctrlB())).toEqual({ kind: 'pass' });
    expect(prefix.handle(kev('a', { ctrl: true }))).toEqual({ kind: 'armed' });
    expect(prefix.handle(kev('a', { ctrl: true }))).toEqual({ kind: 'literal' });
    chord = 'off';
    expect(prefix.handle(ctrlB())).toEqual({ kind: 'pass' });
    expect(prefix.handle(kev('a', { ctrl: true }))).toEqual({ kind: 'pass' });
  });
});

describe('isPrefixChord', () => {
  it('is exactly Ctrl and the key, whatever CapsLock says', () => {
    expect(isPrefixChord(kev('b', { ctrl: true }), 'ctrl+b')).toBe(true);
    expect(isPrefixChord(kev('B', { ctrl: true }), 'ctrl+b')).toBe(true);
    expect(isPrefixChord(kev('B', { ctrl: true, shift: true }), 'ctrl+b')).toBe(false);
    expect(isPrefixChord(kev('b', { ctrl: true, alt: true }), 'ctrl+b')).toBe(false);
    expect(isPrefixChord(kev('b'), 'ctrl+b')).toBe(false);
    expect(isPrefixChord(kev(' ', { ctrl: true }, 'Space'), 'ctrl+space')).toBe(true);
    expect(isPrefixChord(kev(']', { ctrl: true }), 'ctrl+]')).toBe(true);
  });
});
