import { describe, it, expect } from 'vitest';
import { formatMediaTime, mediaNote } from './media-note';

describe('the time a video note names', () => {
  it('is m:ss under an hour and h:mm:ss from one, in whole seconds', () => {
    expect(formatMediaTime(0)).toBe('0:00');
    expect(formatMediaTime(83.9)).toBe('1:23');
    expect(formatMediaTime(600)).toBe('10:00');
    expect(formatMediaTime(3600 + 62)).toBe('1:01:02');
  });

  it('reads anything that is not a time as the start', () => {
    expect(formatMediaTime(Number.NaN)).toBe('0:00');
    expect(formatMediaTime(-4)).toBe('0:00');
    expect(formatMediaTime(Number.POSITIVE_INFINITY)).toBe('0:00');
  });

  it('names the file and the moment', () => {
    expect(mediaNote('take1.mp4', 83.2)).toBe('take1.mp4 @ 1:23');
  });
});
