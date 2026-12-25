import { describe, expect, it } from 'vitest';
import { continuedPrompt, shouldAutoResume, contextRestored, freshConversationNotice } from './auto-resume';
import { rerunsOf } from './transcript-restore';

describe('auto-resume', () => {
  it('resumes a chat by itself only when the daemon said restart and continue, and it really resumes', () => {
    expect(shouldAutoResume({ restart: true, continue: true, why: 'agent-was-working' }, true)).toBe(true);
    expect(shouldAutoResume({ restart: true, continue: false, why: 'agent-was-idle' }, true)).toBe(false);
    expect(shouldAutoResume({ restart: false, continue: true, why: 'auto-restart-off' }, true)).toBe(false);
    // No conversation to resume: starting over is the user's choice.
    expect(shouldAutoResume({ restart: true, continue: true }, false)).toBe(false);
    expect(shouldAutoResume(null, true)).toBe(false);
  });

  it('an idle chat an upgrade cut comes back ready when its conversation resumes, and never starts over by itself', () => {
    expect(shouldAutoResume({ restart: true, continue: false, ready: true, why: 'agent-was-idle' }, true)).toBe(true);
    // The window has no resume record for it after all: the user decides.
    expect(shouldAutoResume({ restart: true, continue: false, ready: true }, false)).toBe(false);
    // Auto-restart off: nothing comes back by itself.
    expect(shouldAutoResume({ restart: false, continue: false, ready: true }, true)).toBe(false);
  });

  it('reads the continuation a resumed chat was created with', () => {
    expect(continuedPrompt({ sessionId: 's', continued: 'Continue what you were doing.' })).toBe('Continue what you were doing.');
    expect(continuedPrompt({ sessionId: 's' })).toBeNull();
    expect(continuedPrompt({ continued: '  ' })).toBeNull();
  });
});

describe('rerunsOf', () => {
  it('keeps only what the daemon said to run again, in order', () => {
    expect(rerunsOf({
      previousDaemonInstanceId: 'd-1', throughSeq: 4,
      rerun: [
        { executionId: 'x-1', command: 'tman gate', rerun: true },
        { executionId: 'x-2', command: 'vim notes', rerun: false, why: 'interactive' },
        { executionId: 'x-3', command: 'dotnet test', rerun: true }
      ]
    } as never)).toEqual([
      { executionId: 'x-1', command: 'tman gate' },
      { executionId: 'x-3', command: 'dotnet test' }
    ]);
    expect(rerunsOf(null)).toEqual([]);
    expect(rerunsOf({ throughSeq: 1 } as never)).toEqual([]);
  });
});

describe('honest resume', () => {
  it("reads the daemon's verdict on a resume: restored, fresh, or nothing asked", () => {
    expect(contextRestored({ contextRestored: true })).toBe(true);
    expect(contextRestored({ contextRestored: false })).toBe(false);
    expect(contextRestored({ continued: 'x' })).toBeNull();
    expect(contextRestored(null)).toBeNull();
  });

  it('says plainly that the agent does not remember the messages above', () => {
    expect(freshConversationNotice('Claude')).toBe(
      'Claude could not resume the previous conversation, so this is a new one and Claude does not remember the old one. The old one is kept: it opens again, as a chat of its own, when this window reloads.');
    expect(freshConversationNotice('the agent')).toMatch(/^The agent could not resume .* the agent does not remember the old one\./);
  });
});
