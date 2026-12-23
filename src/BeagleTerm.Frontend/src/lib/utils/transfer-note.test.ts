import { describe, expect, it } from 'vitest';
import { grewNote } from './transfer-note';

describe('grewNote', () => {
  it('says from when the copy is, and nothing for a file that did not grow', () => {
    const asOf = '2026-12-23T10:00:05+00:00';
    const time = new Date(asOf).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
    const day = new Date(asOf).toLocaleDateString();
    expect(grewNote(asOf, new Date(asOf))).toBe(`The file grew while downloading; you have it as of ${time}.`);
    expect(grewNote(asOf, new Date('2026-12-27T10:00:05+00:00'))).toBe(`The file grew while downloading; you have it as of ${day} ${time}.`);
    expect(grewNote(null)).toBe('');
    expect(grewNote(undefined)).toBe('');
    expect(grewNote('not a time')).toBe('');
  });
});
