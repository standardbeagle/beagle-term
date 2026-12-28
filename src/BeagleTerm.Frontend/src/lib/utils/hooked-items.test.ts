import { describe, expect, it } from 'vitest';
import { groupOf, kindBesideHeading, lineOf, nextStep, restartWords, parseHooked, sortHooked, stateWords, toneOf, whenWords, wordsOf, type HookedItem } from './hooked-items';

const item = (over: Partial<HookedItem>): HookedItem => ({
  id: 'program:x', kind: 'program', name: 'x', shows: [], on: true, state: 'running', trouble: false,
  can: { switch: true, restart: true, remove: true, edit: true, keep: false }, ...over,
});

describe('hooked items', () => {
  it('puts what needs the user first, then each kind in its place, keeping the order it was given', () => {
    const list = [
      item({ id: 'agent:claude', kind: 'agent' }), item({ id: 'status:b', kind: 'status' }), item({ id: 'status:a', kind: 'status' }),
      item({ id: 'program:ok' }), item({ id: 'status:bad', kind: 'status', state: 'failing', trouble: true }),
    ];
    expect(sortHooked(list).map((i) => i.id)).toEqual(['status:bad', 'program:ok', 'status:b', 'status:a', 'agent:claude']);
    expect(groupOf(list[4])).toBe('Needs attention');
  });

  it('keeps the PowerShell command, under its own heading and with only its switch', () => {
    const [tbl] = parseHooked([{ id: 'prompt:tbl', kind: 'prompt', name: 'tbl', on: true, state: 'set-up', can: { switch: true } }]);
    expect(groupOf(tbl)).toBe('PowerShell terminals');
    expect(tbl.can).toMatchObject({ switch: true, restart: false, remove: false, edit: false });
  });

  it('says how one is doing in words, and its dot never says "working" for one that is not', () => {
    expect(stateWords({ state: 'crash-loop' })).toBe('Stopped: keeps crashing');
    expect(stateWords({ state: 'unsure' })).toBe('May be running');
    expect(stateWords({ state: 'something-new' })).toBe('something new');
    expect(toneOf({ state: 'unsure', trouble: true })).toBe('bad');
    expect(toneOf({ state: 'missing', trouble: true })).toBe('bad');
    expect(toneOf({ state: 'backoff', trouble: true })).toBe('warn');
    expect(toneOf({ state: 'disabled', trouble: false })).toBe('none');
    expect(toneOf({ state: 'running', trouble: false })).toBe('ok');
  });

  it('says what one is only where its heading does not, and starts it again in its own words', () => {
    expect(kindBesideHeading(item({}))).toBeNull();
    expect(kindBesideHeading(item({ trouble: true }))).toBe('program');
    expect(restartWords(item({ state: 'missing' }))).toBe('Check again');
    expect(restartWords(item({ kind: 'status' }))).toBe('Run again');
  });

  it('never tells the phone to press what it does not have', () => {
    expect(nextStep(item({ state: 'missing' }), true)).toBe('Install it, or edit the command. Turn it off to stop trying and clear the mark.');
    expect(nextStep(item({ state: 'crash-loop' }), false)).toContain('on your computer');
    expect(nextStep(item({ state: 'unsure' }), true)).toContain('Check that it is not running already');
    expect(nextStep(item({}), true)).toBeNull();
  });

  it('drops what is not an item and keeps the rest', () => {
    const read = parseHooked([null, 3, { id: 'a' }, { id: 'b', name: 'b', state: 'running', kind: 'unheard-of' }, { id: 'c', name: 'c', state: 'running', kind: 'program' }]);
    expect(read.map((i) => i.id)).toEqual(['c']);
    expect(read[0].can.restart).toBe(false);
    expect(read[0].on).toBeNull();
    expect(parseHooked('x')).toEqual([]);
  });

  it('reads a command line into words and writes it back the same', () => {
    expect(wordsOf('ai-usage --status  "two words" \'it"s\' ""')).toEqual(['ai-usage', '--status', 'two words', 'it"s', '']);
    expect(wordsOf('C:\\tools\\feed.exe --x')).toEqual(['C:\\tools\\feed.exe', '--x']);
    expect(wordsOf('open "quote')).toBeNull();
    for (const words of [['a', 'b c', ''], ['q"uote', "it's", 'C:\\a b\\'], ['plain']]) expect(wordsOf(lineOf(words))).toEqual(words);
  });

  it('says when, in the past or to come', () => {
    const now = Date.parse('2026-12-20T12:00:00Z');
    expect(whenWords('2026-12-20T11:58:00Z', now)).toBe('2 min ago');
    expect(whenWords('2026-12-20T12:00:20Z', now)).toBe('in 20 s');
    expect(whenWords('nonsense', now)).toBeNull();
  });
});
