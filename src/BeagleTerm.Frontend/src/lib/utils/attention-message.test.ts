import { describe, it, expect } from 'vitest';
import { attentionReason, attentionTitle } from './attention-message';

describe('attention wording', () => {
  it('says the same thing for a chat and a terminal running the same agent', () => {
    expect(attentionReason('finished', 'claude')).toBe('claude finished');
    expect(attentionReason('needs-input', 'claude')).toBe('claude is waiting for you');
  });

  it('says what the program actually asked or said, and who said it', () => {
    expect(attentionReason('needs-input', 'claude', 'Do you want to proceed?')).toBe('claude: Do you want to proceed?');
    expect(attentionReason('needs-input', 'claude', '  ')).toBe('claude is waiting for you');
    expect(attentionReason('finished', 'claude', 'All 14 tests pass.')).toBe('claude finished: All 14 tests pass.');
    expect(attentionReason('notice', 'build', 'Done: 0 errors')).toBe('build: Done: 0 errors');
    expect(attentionReason('notice', 'build')).toBe('build');
  });

  it('names what the program is working on, so five claudes are told apart', () => {
    expect(attentionReason('finished', 'claude', null, 'Fix the login flow')).toBe('claude (Fix the login flow) finished');
    expect(attentionReason('finished', 'claude', 'Done.', 'Fix the login flow'))
      .toBe('claude (Fix the login flow) finished: Done.');
    expect(attentionReason('needs-input', 'claude', 'Do you want to proceed?', 'Fix the login flow'))
      .toBe('claude (Fix the login flow): Do you want to proceed?');
    expect(attentionReason('needs-input', 'claude', null, '  ')).toBe('claude is waiting for you');
  });

  it('titles by what happened and where', () => {
    expect(attentionTitle('needs-input', 'Desktop 2')).toBe('Desktop 2 needs input');
    expect(attentionTitle('finished', 'Desktop 2')).toBe('Finished on Desktop 2');
    expect(attentionTitle('notice')).toBe('Notification');
  });
});
