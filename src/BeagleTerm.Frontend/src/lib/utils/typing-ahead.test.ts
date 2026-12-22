import { describe, it, expect } from 'vitest';
import { typingAheadVerdict, type TypingAhead } from './typing-ahead';
import { SPAWN_SETTLE_MS } from '$lib/stores/center-focus.svelte';

const ahead: TypingAhead = { processId: 'shell', desktopId: 'd1', at: 1_000, asked: 7 };
const now = (over: Partial<Parameters<typeof typingAheadVerdict>[1]> = {}) =>
  ({ front: 'program', frontType: 'pty', frontInput: '', desktopId: 'd1', now: 2_000, asked: 7, ...over });

describe('typingAheadVerdict', () => {
  it('a key typed while the submitted program comes to the front is kept for the submitter', () => {
    expect(typingAheadVerdict(ahead, now())).toBe('submitter');
  });

  it('with no submit, or the submitter still in front, the key is the foreground\'s', () => {
    expect(typingAheadVerdict(null, now())).toBe('own');
    expect(typingAheadVerdict(ahead, now({ front: 'shell' }))).toBe('own');
  });

  it('a foreground that already holds text keeps its own keys', () => {
    expect(typingAheadVerdict(ahead, now({ frontInput: 'ls' }))).toBe('own');
  });

  it('the submit stops taking keys once it has settled, or on another desktop', () => {
    expect(typingAheadVerdict(ahead, now({ now: ahead.at + SPAWN_SETTLE_MS + 1 }))).toBe('spent');
    expect(typingAheadVerdict(ahead, now({ desktopId: 'd2' }))).toBe('spent');
  });

  // split-panes.spec ("a split shows both terminals…") on main: `echo LEFT_MARK`, then New session… → local
  // within 10 s; `echo RIGHT_MARK` typed into the new shell went to the first shell's buffer, the field was
  // emptied, and Enter submitted nothing.
  it('the user went somewhere since the submit (a new session, another pane): the key is where they went', () => {
    expect(typingAheadVerdict(ahead, now({ asked: 8 }))).toBe('spent');
  });

  // earlier-output-reachable.spec ("in split panes…") on main: a command in one shell, another shell put in front
  // by nothing the user asked for, and the next command typed there went into the first shell's buffer.
  it('another shell coming to the front is no program of the submit: its keys are its own', () => {
    expect(typingAheadVerdict(ahead, now({ front: 'second-shell', frontType: 'powershell' }))).toBe('own');
    expect(typingAheadVerdict(ahead, now({ frontType: undefined }))).toBe('own');
  });
});
