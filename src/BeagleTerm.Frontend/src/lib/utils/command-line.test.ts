import { describe, it, expect } from 'vitest';
import { parseCommandLine, stripShellPrefix } from './command-line';
import roundTrip from './command-line-roundtrip.json';

describe('stripShellPrefix removes the /x word and nothing else', () => {
  it.each([
    ['/x htop', 'htop'],
    ['  /x   claude -c ', 'claude -c'],
    ['/x', ''],
    ['/x\tvim', 'vim'],
    ['/xclip -o', '/xclip -o'],
    ['htop', 'htop']
  ])('%j → %j', (line, expected) => {
    expect(stripShellPrefix(line)).toBe(expected);
  });
});

interface RoundTripCase { env?: [string, string][]; argv: string[]; line: string }

describe('parseCommandLine reads quoting as bash does', () => {
  // Mirrors BashWordExpansionTests' quoting cases: the host reads the same line with ps-bash's
  // parser, and this is the fallback when the host could not answer. Expansion (~, $VAR, globs)
  // is the host's alone, so those words stay as typed here.
  it.each([
    ['vim a\\ b', ['vim', 'a b']],
    ["claude --append-system-prompt 'be terse'", ['claude', '--append-system-prompt', 'be terse']],
    ["vim '~/a b'", ['vim', '~/a b']],
    ['vim "~/a"', ['vim', '~/a']],
    ["less '$LOG'", ['less', '$LOG']],
    ['less "$LOG"', ['less', '$LOG']],
    ['htop ""', ['htop', '']],
    ["printf $'a\\tb'", ['printf', 'a\tb']],
  ])('%s', (line, expected) => {
    expect(parseCommandLine(line)).toEqual(expected);
  });

  it('outside quotes, a backslash escapes any character', () => {
    expect(parseCommandLine('a\\b \\$X \\\\ \\"q\\"')).toEqual(['ab', '$X', '\\', '"q"']);
    expect(parseCommandLine('notepad C:\\Users\\me')).toEqual(['notepad', 'C:Usersme']);
    expect(parseCommandLine('notepad C:\\\\Users')).toEqual(['notepad', 'C:\\Users']);
  });

  it('inside single quotes, nothing is special', () => {
    expect(parseCommandLine("x 'a\\b' 'a\"b' 'it'\\''s'")).toEqual(['x', 'a\\b', 'a"b', "it's"]);
  });

  it('inside double quotes, a backslash escapes only $ ` " \\ and newline', () => {
    expect(parseCommandLine('x "a\\"b" "a\\$b" "a\\`b" "a\\\\b" "a\\nb" "a\\\nb"'))
      .toEqual(['x', 'a"b', 'a$b', 'a`b', 'a\\b', 'a\\nb', 'ab']);
  });

  it('quotes join with their neighbours, and an empty quote is an argument', () => {
    expect(parseCommandLine(`a"b c"'d e'f`)).toEqual(['ab cd ef']);
    expect(parseCommandLine(`x '' ""`)).toEqual(['x', '', '']);
    expect(parseCommandLine('a""')).toEqual(['a']);
  });

  it('a backslash-newline continues the line', () => {
    expect(parseCommandLine('vim \\\nnotes.md')).toEqual(['vim', 'notes.md']);
    expect(parseCommandLine('ab\\\ncd')).toEqual(['abcd']);
  });

  it('splits on spaces, tabs and newlines', () => {
    expect(parseCommandLine('  a\tb\nc  ')).toEqual(['a', 'b', 'c']);
  });

  it('an unterminated quote runs to the end of the line', () => {
    expect(parseCommandLine("x 'a b")).toEqual(['x', 'a b']);
    expect(parseCommandLine('x "a b')).toEqual(['x', 'a b']);
  });
});

describe('parseCommandLine reads back what the host quotes', () => {
  // The same fixture BashAliasQuotingRoundTripTests runs through BashAliasExpansion.ToCommandLine
  // and BashWordExpansion.ExpandLine: one table, both sides.
  it.each((roundTrip.cases as RoundTripCase[]).map((c) => [c.line, c] as const))('%s', (_line, c) => {
    const words = [...(c.env && c.env.length > 0 ? ['env', ...c.env.map(([k, v]) => `${k}=${v}`)] : []), ...c.argv];
    expect(parseCommandLine(c.line)).toEqual(words);
  });
});
