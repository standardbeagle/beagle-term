import { describe, it, expect } from 'vitest';
import { ONE_SHOTS, expandOneShot, oneShotCommands } from './chat-one-shots';

describe('chat-one-shots', () => {
  it('has the six commands the Copilot SDK terminal offered', () => {
    expect(ONE_SHOTS.map((t) => t.name)).toEqual(['summarize', 'explain', 'fix', 'translate', 'rewrite', 'extract']);
  });

  it('expands a command and its text into one prompt', () => {
    const r = expandOneShot('/translate to Python: puts 1', []);
    expect(r?.kind).toBe('prompt');
    expect(r?.kind === 'prompt' && r.prompt).toMatch(/Please translate the following:\n\nto Python: puts 1$/);
    expect(expandOneShot('/FIX\nline one\nline two', [])?.kind).toBe('prompt');
  });

  it('leaves everything else alone', () => {
    expect(expandOneShot('summarize this', [])).toBeNull();
    expect(expandOneShot('/compact', [])).toBeNull();
    expect(expandOneShot('/explain x', [{ name: '/explain' }])).toBeNull();
  });

  it('says what is missing when there is no text', () => {
    expect(expandOneShot('/extract  ', [])).toEqual({ kind: 'empty', message: 'Type what to extract structured data from after /extract.' });
  });

  it("drops a template from completion when the agent has its own", () => {
    expect(oneShotCommands([{ name: 'review' }, { name: 'explain' }]).map((c) => c.name))
      .toEqual(['summarize', 'fix', 'translate', 'rewrite', 'extract']);
  });
});
