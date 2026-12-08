import { describe, expect, it } from 'vitest';
import { processActivityState, type ProcessStateFacts } from './process-activity-state';
import { demandsAttention } from './activity-state';

const base: ProcessStateFacts = { isAgent: false, exited: false, suspended: false, executing: false };
const state = (f: Partial<ProcessStateFacts>) => processActivityState({ ...base, ...f });

/** One rule for a process's dock card and its pane. */
describe('processActivityState', () => {
  it('an agent is its chat, or disconnected with none attached', () => {
    expect(state({ isAgent: true, chat: 'needs-input' })).toBe('needs-input');
    expect(state({ isAgent: true, chat: null })).toBe('disconnected');
  });

  it('idle is ready; a command in flight or a working screen is working', () => {
    expect(state({})).toBe('ready');
    expect(state({ executing: true })).toBe('working');
    expect(state({ daemon: 'working' })).toBe('working');
  });

  it('a turn that ended with background work running is working, and asks nothing of the user', () => {
    // The daemon decides it (ActivityClassifier.HoldForBackground / OverUserWait): `working`, phase background.
    const s = state({ daemon: 'working' });
    expect(s).toBe('working');
    expect(demandsAttention(s, { idleAwaitsUser: true })).toBe(false);
  });

  it('a screen waiting on the user, or a terminal held elsewhere, needs input', () => {
    expect(state({ daemon: 'needs-input', executing: true })).toBe('needs-input');
    expect(state({ interruption: 'held-elsewhere' })).toBe('needs-input');
  });

  it('exited or lost to a daemon restart is disconnected', () => {
    expect(state({ exited: true })).toBe('disconnected');
    expect(state({ interruption: 'daemon-restarted', executing: true })).toBe('disconnected');
  });

  it('a suspended process is not working', () => {
    expect(state({ suspended: true, executing: true })).toBe('ready');
  });
});
