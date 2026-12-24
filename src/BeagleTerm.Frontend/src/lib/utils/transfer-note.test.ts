import { describe, expect, it } from 'vitest';
import { resolveFormats, useFormats } from './formats.svelte';
import { grewNote } from './transfer-note';

describe('grewNote', () => {
  it('says from when the copy is, and nothing for a file that did not grow', () => {
    const asOf = '2026-12-23T10:00:05+00:00';
    useFormats(resolveFormats({ locale: 'en-GB', timeZone: 'Asia/Kolkata' }));
    expect(grewNote(asOf, new Date(asOf))).toBe(`The file grew while downloading; you have it as of 15:30.`);
    expect(grewNote(asOf, new Date('2026-12-27T10:00:05+00:00'))).toBe(`The file grew while downloading; you have it as of 23 Dec, 15:30.`);
    expect(grewNote(null)).toBe('');
    expect(grewNote(undefined)).toBe('');
    expect(grewNote('not a time')).toBe('');
  });
});
