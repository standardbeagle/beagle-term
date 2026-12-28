import { describe, it, expect } from 'vitest';
import { fixtureReply } from '$lib/components/project/project-fixtures';
import { summaryOf, SUMMARY_WORDS, timeSegments } from './project-summary-model';

describe('the phone’s project summary', () => {
  it('reads one host’s project, merged by the window’s rules', () => {
    const s = summaryOf(fixtureReply(), 'local', 'origin:github.com/acme/web');
    expect(s.error).toBeNull();
    expect(s.view?.name).toBe('web');
    // Only the asked host: the WSL host's part of the same origin is not this phone project's.
    expect(s.view?.parts.map((p) => p.hostKey)).toEqual(['local']);
    expect(s.view?.terminals.map((t) => t.processId)).toEqual(['claude-1', 'sh-1']);
    expect(s.view?.turns.map((t) => t.id)).toEqual(['turn-2', 'turn-1']);
    expect(s.view?.promptsHeldBy).toEqual([]);
  });

  it('keeps the turns and says when the host withheld prompt text', () => {
    const s = summaryOf(fixtureReply({ prompts: false }), 'local', 'origin:github.com/acme/web');
    expect(s.view?.promptsHeldBy.map((h) => h.hostKey)).toEqual(['local']);
    expect(s.view?.turns.every((t) => t.prompt === null)).toBe(true);
  });

  it('says why there is no answer: not connected, too old, or the host’s own error', () => {
    expect(summaryOf(fixtureReply(), 'ssh:nowhere', 'k')).toEqual({ view: null, error: SUMMARY_WORDS.notConnected });
    expect(summaryOf(fixtureReply(), 'ssh:old', 'k')).toEqual({ view: null, error: SUMMARY_WORDS.unsupported });
    const failed = { hosts: [{ hostKey: 'local', label: 'This computer', kind: 'local', error: 'The host did not answer in time', summary: null }] };
    expect(summaryOf(failed, 'local', 'k')).toEqual({ view: null, error: 'The host did not answer in time' });
  });

  it('answers with no view when the host has nothing for the project', () => {
    expect(summaryOf(fixtureReply(), 'local', 'repo:/w/missing')).toEqual({ view: null, error: null });
    expect(summaryOf('garbage', 'local', 'k').error).toBe(SUMMARY_WORDS.notConnected);
  });

  it('draws the agents’ time split as strip segments that fill 100 units, leaving empty states out', () => {
    expect(timeSegments({ workingMs: 600_000, needsInputMs: 0, idleMs: 120_000 })).toEqual([
      { state: 'working', x: 0, width: 83 },
      { state: 'idle', x: 83, width: 17 }
    ]);
    expect(timeSegments({ workingMs: 0, needsInputMs: 0, idleMs: 0 })).toEqual([]);
  });
});
