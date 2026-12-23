import { afterEach, describe, expect, it } from 'vitest';
import vectors from '../../../../../tests/fixtures/formats-vectors.json';
import { resolveFormats, useFormats } from './formats.svelte';
import { linkedInstant, withLocalTimes } from './time-link';
import { noticeHeadline, type Notice } from '$lib/stores/post-model';

describe('a time: link', () => {
  afterEach(() => useFormats(resolveFormats()));

  it.each(vectors.links)('shared vector: $href', ({ href, at }) => {
    const got = linkedInstant(href);
    expect(got === null ? null : new Date(got).toISOString()).toBe(at);
  });

  it('is the reader\'s time in a headline, and its own words when it names no real instant', () => {
    useFormats(resolveFormats({ locale: 'en-GB', timeZone: 'Asia/Kolkata', hourCycle: 'h23' }));
    expect(withLocalTimes('Resets [19:55 UTC](time:2025-12-24T19:55:00Z)')).toMatch(/^Resets Thu.*25 Dec.*01:25$/);
    expect(withLocalTimes('[at five](time:2025-02-30T17:00:00Z), see [docs](https://x.y)')).toBe('at five, see [docs](https://x.y)');
    const untitled = { title: null, summary: null, body: 'Resets\n[19:55 UTC](time:2025-12-24T19:55:00Z)', hasHtml: false };
    expect(noticeHeadline(untitled as unknown as Notice)).toMatch(/^Resets Thu.*01:25$/);
  });
});
