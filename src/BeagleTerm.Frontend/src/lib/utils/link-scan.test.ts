import { describe, it, expect } from 'vitest';
import { urlsIn, linksOnScreen } from './link-scan';

describe('urlsIn', () => {
  it('finds addresses and drops the punctuation around them', () => {
    expect(urlsIn('See https://example.com/docs. Or (http://localhost:5173/), "https://a.b/c"!')).toEqual([
      'https://example.com/docs',
      'http://localhost:5173/',
      'https://a.b/c'
    ]);
  });

  it("keeps a parenthesis that belongs to the address", () => {
    expect(urlsIn('https://en.wikipedia.org/wiki/Foo_(bar)')).toEqual(['https://en.wikipedia.org/wiki/Foo_(bar)']);
  });

  it('ignores a bare scheme and anything that is not http(s)', () => {
    expect(urlsIn('https:// file:///etc/passwd ftp://x.y')).toEqual([]);
  });
});

describe('linksOnScreen', () => {
  it('lists the newest first, once each', () => {
    const rows = ['old https://a.example', 'mid https://b.example https://c.example', 'new https://a.example'];
    expect(linksOnScreen(rows)).toEqual(['https://a.example', 'https://c.example', 'https://b.example']);
  });

  it('stops at the cap', () => {
    const rows = Array.from({ length: 20 }, (_, i) => `https://h${i}.example`);
    expect(linksOnScreen(rows, 3)).toEqual(['https://h19.example', 'https://h18.example', 'https://h17.example']);
  });
});
