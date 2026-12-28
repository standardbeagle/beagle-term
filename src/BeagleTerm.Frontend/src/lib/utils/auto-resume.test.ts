import { describe, expect, it } from 'vitest';
import { continuedPrompt, shouldAutoResume, contextRestored, freshConversationNotice } from './auto-resume';

describe('auto-resume', () => {
  it('resumes a chat by itself only when the daemon said restart and continue, and it really resumes', () => {
    expect(shouldAutoResume({ restart: true, continue: true, why: 'agent-was-working', back: 'conversation' }, true)).toBe(true);
    expect(shouldAutoResume({ restart: true, continue: false, why: 'agent-was-idle', back: 'conversation' }, true)).toBe(false);
    expect(shouldAutoResume({ restart: false, continue: true, why: 'auto-restart-off', back: 'conversation' }, true)).toBe(false);
    // No conversation to resume: starting over is the user's choice.
    expect(shouldAutoResume({ restart: true, continue: true, back: 'conversation' }, false)).toBe(false);
    expect(shouldAutoResume(null, true)).toBe(false);
  });

  it('an idle chat an upgrade cut comes back ready when its conversation resumes, and never starts over by itself', () => {
    expect(shouldAutoResume({ restart: true, continue: false, ready: true, why: 'agent-was-idle', back: 'conversation' }, true)).toBe(true);
    // The window has no resume record for it after all: the user decides.
    expect(shouldAutoResume({ restart: true, continue: false, ready: true, back: 'conversation' }, false)).toBe(false);
    // Auto-restart off: nothing comes back by itself.
    expect(shouldAutoResume({ restart: false, continue: false, ready: true, back: 'conversation' }, true)).toBe(false);
  });

  it.each([undefined, 'none', 'shell', 'asked', 'somehow'])('a chat only comes back as its conversation, not when the server says %s', (back) => {
    expect(shouldAutoResume({ restart: true, continue: true, ready: true, ...(back ? { back } : {}) }, true)).toBe(false);
  });

  it('reads the continuation a resumed chat was created with', () => {
    expect(continuedPrompt({ sessionId: 's', continued: 'Continue what you were doing.' })).toBe('Continue what you were doing.');
    expect(continuedPrompt({ sessionId: 's' })).toBeNull();
    expect(continuedPrompt({ continued: '  ' })).toBeNull();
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
