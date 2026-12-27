import { describe, expect, it } from 'vitest';
import { isOfKind, kindWords } from './file-kinds';

describe('the kinds of file a question asks for', () => {
  // The same cases as FileKindsTests.cs: the session server decides, and the window must not differ.
  it.each([
    [[], 'a.txt', 'text/plain', true],
    [['.pdf'], 'Plan.PDF', '', true],
    [['.pdf'], 'notapdf', 'application/pdf', false],
    [['.pdf'], 'a.pdf.exe', '', false],
    [['image/*'], 'a.png', 'image/png', true],
    [['image/*'], 'a.txt', 'text/plain', false],
    [['image/*'], 'a.txt', 'text/plain; charset=utf-8', false],
    [['image/*'], 'a.heic', '', true],
    [['text/csv'], 'a.csv', 'text/csv; charset=utf-8', true],
    [['text/csv'], 'a.txt', 'text/plain', false],
    [['image/*', '.pdf'], 'a.pdf', 'application/pdf', true],
    [['.env'], '.env', '', true],
    [['.env'], 'prod.env', '', true]
  ])('%j takes %s (%s): %s', (kinds, name, type, takes) => {
    expect(isOfKind(kinds, { name, type })).toBe(takes);
  });

  it('are said in words', () => expect(kindWords(['image/*', '.pdf'])).toBe('pictures, .pdf'));
});
