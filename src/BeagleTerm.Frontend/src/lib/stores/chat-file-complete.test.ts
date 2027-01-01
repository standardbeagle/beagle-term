import { describe, expect, it, vi } from 'vitest';

vi.mock('./rpc', () => ({ tryRequest: vi.fn() }));
import { fileMention, nameFile } from './chat-file-complete';

/** `|` is the caret. */
const at = (marked: string) => [marked.replace('|', ''), marked.indexOf('|')] as const;

describe('a file named with @', () => {
  it.each([
    ['@|', { at: 0, query: '' }],
    ['look at @src/ap|', { at: 8, query: 'src/ap' }],
    ['/fix @ap|', { at: 5, query: 'ap' }],
    ['(@ap|', { at: 1, query: 'ap' }],
    ['a\n@ap| and more', { at: 2, query: 'ap' }],
    ['@"my fi|', { at: 0, query: 'my fi' }],
    ['me@example.com|', null],
    ['@ap |', null],
    ['no mention|', null],
    ['@"my file.txt" |', null],
    ['@src/a|.ts', null],
    ['@"my f|ile.txt"', null],
    ['(@ap|)', { at: 1, query: 'ap' }]
  ])('%s', (marked, want) => {
    expect(fileMention(...at(marked))).toEqual(want);
  });

  it.each([
    ['look at @ap|', 'src/app.ts', 'look at @src/app.ts |'],
    ['look at @ap| now', 'src/app.ts', 'look at @src/app.ts | now'.replace('| ', '|')],
    ['@"my fi|', 'docs/my file.txt', '@"docs/my file.txt" |'],
    ['@my|', 'docs/my file.txt', '@"docs/my file.txt" |'],
    ['(see @ap|)', 'src/app.ts', '(see @src/app.ts|)']
  ])('%s takes %s', (marked, file, want) => {
    const [text, caret] = at(marked);
    const named = nameFile(text, caret, fileMention(text, caret)!, file);
    expect(named.text.slice(0, named.caret) + '|' + named.text.slice(named.caret)).toBe(want);
  });
});
