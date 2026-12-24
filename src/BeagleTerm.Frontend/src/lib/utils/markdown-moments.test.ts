// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest';
import { renderDocument, renderMarkdown, renderNoticeMarkdown, renderSurfaceMarkdown } from './markdown';
import { resolveFormats, useFormats } from './formats.svelte';

const BODY = 'Resets [Wed 1:55 PM CST](time:2025-12-24T19:55:00Z).';
const el = (html: string) => {
  const root = document.createElement('div');
  root.innerHTML = html;
  return root;
};
const inIndia = () => useFormats(resolveFormats({ locale: 'en-GB', timeZone: 'Asia/Kolkata', hourCycle: 'h23' }));

describe('a moment in a body', () => {
  afterEach(() => useFormats(resolveFormats()));

  it.each([
    ['notice', renderNoticeMarkdown],
    ['surface', renderSurfaceMarkdown],
  ])('a %s says it in the reader’s zone, with the zone on hover', (_, render) => {
    inIndia();
    const time = el(render(BODY)).querySelector('time');
    expect(time?.getAttribute('datetime')).toBe('2025-12-24T19:55:00.000Z');
    expect(time?.textContent).toMatch(/Thu.*25 Dec.*01:25/);
    expect(time?.textContent).not.toContain('CST');
    expect(time?.getAttribute('title')).toMatch(/2025.*01:25.*(GMT\+5:30|IST)/);
  });

  it('follows the reader to another zone', () => {
    inIndia();
    const before = el(renderNoticeMarkdown(BODY)).textContent;
    useFormats(resolveFormats({ locale: 'en-GB', timeZone: 'America/Chicago', hourCycle: 'h23' }));
    const after = el(renderNoticeMarkdown(BODY)).textContent;
    expect(after).toContain('13:55');
    expect(after).not.toBe(before);
  });

  // The renderers without the rule stand for a window that predates it: same marked, same sanitizer.
  it.each([
    ['chat', renderMarkdown],
    ['document', (body: string) => renderDocument(body).html],
  ])('a renderer without the rule (%s) keeps the sender’s words and no usable link', (_, render) => {
    const root = el(render(BODY));
    expect(root.textContent?.trim()).toBe('Resets Wed 1:55 PM CST.');
    expect(root.querySelector('a')?.hasAttribute('href') ?? false).toBe(false);
  });

  it.each(['time:2025-12-24T19:55:00', 'time:2025-13-45T19:55:00Z', 'time:tomorrow'])('%s is no moment: the words stay', (href) => {
    const root = el(renderNoticeMarkdown(`[at five](${href})`));
    expect(root.querySelector('time')).toBeNull();
    expect(root.textContent?.trim()).toBe('at five');
  });

  it('leaves other links alone', () => {
    const a = el(renderNoticeMarkdown('[site](https://example.com/)')).querySelector('a');
    expect(a?.getAttribute('href')).toBe('https://example.com/');
  });
});
