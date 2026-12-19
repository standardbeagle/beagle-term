import { describe, it, expect } from 'vitest';
import { needsYouCountText, needsYouLine } from './needs-you';

describe('the needs-you count', () => {
  it('speaks the one phrase', () => {
    expect(needsYouCountText(1)).toBe('1 needs you');
    expect(needsYouCountText(2)).toBe('2 need you');
  });
  it('lists a question as where › who: its first 60 characters · its age', () => {
    const title = 'x'.repeat(80);
    expect(needsYouLine({ title, where: 'D1', asker: 'deploy', since: 0 }, 12 * 60_000))
      .toBe(`D1 › deploy: ${'x'.repeat(59)}… · 12m`);
  });
});
