import { describe, expect, it } from 'vitest';
import { clipName, MAX_PROCESS_NAME } from './clip-name';

describe('clipName', () => {
  it('keeps a name that fits and cuts one that does not, never through a character', () => {
    const fits = 'a'.repeat(MAX_PROCESS_NAME);
    expect(clipName(fits)).toBe(fits);
    expect(clipName(fits + 'b')).toBe('a'.repeat(MAX_PROCESS_NAME - 1) + '…');
    expect(clipName('ab😀cd', 4)).toBe('ab…');
  });
});
