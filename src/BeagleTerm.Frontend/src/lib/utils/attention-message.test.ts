import { describe, it, expect } from 'vitest';
import { attentionReason, attentionTitle } from './attention-message';

describe('attention wording', () => {
  it('says the same thing for a chat and a terminal running the same agent', () => {
    expect(attentionReason('finished', 'claude')).toBe('claude finished');
    expect(attentionReason('needs-input', 'claude')).toBe('claude is waiting for you');
  });

  it('prefers what the program actually asked or said', () => {
    expect(attentionReason('needs-input', 'claude', 'Do you want to proceed?')).toBe('Do you want to proceed?');
    expect(attentionReason('needs-input', 'claude', '  ')).toBe('claude is waiting for you');
    expect(attentionReason('notice', 'build', 'Done: 0 errors')).toBe('Done: 0 errors');
    expect(attentionReason('notice', 'build')).toBe('build');
  });

  it('titles by what happened and where', () => {
    expect(attentionTitle('needs-input', 'Desktop 2')).toBe('Desktop 2 needs input');
    expect(attentionTitle('finished', 'Desktop 2')).toBe('Finished on Desktop 2');
    expect(attentionTitle('notice')).toBe('Notification');
  });
});
