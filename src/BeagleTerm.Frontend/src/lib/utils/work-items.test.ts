import { describe, it, expect } from 'vitest';
import type { RichTerminalOutput } from '$lib/types';
import {
  describeEnd, findingWords, itemAbout, itemLines, itemOrb, itemState, jobTail, orderItems, outputEnd, outputTail, parseWorkDescription, shortCommand, tailLines, type WorkItem
} from './work-items';

const item = (over: Partial<WorkItem> = {}): WorkItem => ({
  id: 'command:a', source: 'command', ref: 'a', kind: 'server', view: 'icon', commandKey: 'pnpm dev', commandLine: 'pnpm dev --host',
  name: null, project: 'shop', host: null, running: true, needsUser: false, failed: false, seen: false, alarm: false, state: 'working',
  ended: null, startedAt: 0, endedAt: null, agent: null, ...over
});
const text = (content: string): RichTerminalOutput => ({ type: 'text', block: { content, stream: 'stdout', timestamp: 0 } }) as unknown as RichTerminalOutput;

describe('a description off the wire', () => {
  it('is taken as the daemon said it', () => {
    expect(parseWorkDescription({ kind: 'lint', view: 'mini', commandKey: 'pnpm eslint' })).toEqual({ kind: 'lint', view: 'mini', commandKey: 'pnpm eslint' });
  });
  it('is a plain command, as an icon, when nobody said or the kind is not known here', () => {
    const plain = { kind: 'command', view: 'icon', commandKey: null };
    expect(parseWorkDescription(undefined)).toEqual(plain);
    expect(parseWorkDescription({ kind: 'telescope', view: 'wall' })).toEqual(plain);
  });
});

describe('how a command ended', () => {
  it('a clean exit is nothing to keep', () => expect(describeEnd({ exitCode: 0 })).toEqual({ words: 'done', failed: false, alarm: false }));
  it('failing tests are a finding: kept, never an alarm', () => {
    const end = describeEnd({ exitCode: 1, outcome: { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false } });
    expect(end).toEqual({ words: 'tests failed', failed: true, alarm: false });
  });
  it("the machinery's own fault is an alarm", () => {
    expect(describeEnd({ exitCode: 127, outcome: { outcome: 'infra-failed', cause: 'tool-missing', alerts: true } })).toMatchObject({ failed: true, alarm: true });
  });
  it('one the user stopped is not a failure', () => expect(describeEnd({ exitCode: 130, cancelled: true })).toEqual({ words: 'stopped', failed: false, alarm: false }));
  it('one that was cut off with the session server is not a failure', () => {
    expect(describeEnd({ outcome: { outcome: 'unknown', cause: 'cut-off-not-run-again', alerts: false } }))
      .toEqual({ words: 'cut off, not run again', failed: false, alarm: false });
  });
  it('one that ended without a code is kept: nobody knows it went well', () => expect(describeEnd({}).failed).toBe(true));
});

describe('what a failed run found', () => {
  it('is the count the daemon gave, tests before errors', () => {
    expect(findingWords({ failed: 2, errors: 1 })).toBe('2 failed');
    expect(findingWords({ failed: 0, errors: 1 })).toBe('1 error');
    expect(findingWords({ errors: 3 })).toBe('3 errors');
  });
  it('is nothing when nothing was counted', () => {
    for (const raw of [undefined, {}, { failed: 0, errors: 0 }, { failed: 'two' }, { failed: -1 }]) expect(findingWords(raw)).toBeNull();
  });
  it('is counted from the end of the output, and says when the front is missing', () => {
    expect(outputEnd([text('ab'), text('cd\n')], 100)).toEqual({ text: 'abcd\n', cut: false });
    expect(outputEnd([text('ab'), text('cd')], 3)).toEqual({ text: 'bcd', cut: true });
    expect(outputEnd([text('first'), text('ab'), text('cd')], 3)).toEqual({ text: 'bcd', cut: true });
  });
});

describe('what an item says', () => {
  it('drops the folder and the runner in front of a program', () => {
    expect(shortCommand('./scripts/import-orders.sh --all')).toBe('import-orders.sh --all');
    expect(shortCommand('npx eslint src --watch')).toBe('eslint src --watch');
    expect(shortCommand('C:\\tools\\serve.exe -p 80')).toBe('serve.exe -p 80');
  });
  it('leads with the project, then the command: the short of it on an icon', () => {
    expect(itemLines(item(), 'icon')).toEqual({ lead: 'shop', about: 'pnpm dev' });
    expect(itemLines(item(), 'mini')).toEqual({ lead: 'shop', about: 'pnpm dev --host' });
  });
  it('leads with the command when no project is known, once', () => expect(itemLines(item({ project: null }), 'icon')).toEqual({ lead: 'pnpm dev', about: null }));
  it('uses a name of its own first', () => expect(itemAbout(item({ name: 'NightlyBackup' }), 'icon')).toBe('NightlyBackup'));
  it('says how long it has run, or how it ended', () => {
    expect(itemState(item(), 24 * 60_000)).toBe('running 24m');
    expect(itemState(item({ needsUser: true }), 0)).toBe('needs you');
    expect(itemState(item({ running: false, ended: 'tests failed' }), 0)).toBe('tests failed');
  });
  it('is red only for an alarm', () => {
    expect(itemOrb(item({ ended: 'exit 1', failed: true }))).toBe('exit');
    expect(itemOrb(item({ ended: 'failed', failed: true, alarm: true }))).toBe('fail');
    expect(itemOrb(item())).toBe('running');
  });
});

it('puts what needs the user first, then a failed run, then the oldest', () => {
  const ids = orderItems([
    item({ id: 'new', startedAt: 9 }), item({ id: 'old', startedAt: 1 }), item({ id: 'asks', startedAt: 8, needsUser: true }),
    item({ id: 'failed', startedAt: 7, failed: true })
  ]).map((i) => i.id);
  expect(ids).toEqual(['asks', 'failed', 'old', 'new']);
});

describe('the end of an output', () => {
  it('is its last lines, without colours or trailing blanks', () => {
    expect(tailLines('one\n\x1b[31mtwo\x1b[0m\r\nthree\n\n', 2)).toEqual(['two', 'three']);
  });
  it('shows a line rewritten in place as it ended', () => expect(tailLines('10%\r50%\r100%\ndone', 5)).toEqual(['100%', 'done']));
  it('joins chunks as they came, and reads no further back than it needs', () => {
    expect(outputTail([text('a\nb'), text('c\nd\n')], 2)).toEqual(['bc', 'd']);
  });
  it('gives an entry that is not text a line of its own', () => {
    expect(outputTail([{ type: 'error', message: 'no such file' }, text('next')], 3)).toEqual(['no such file', 'next']);
  });
});

describe("the end of a job's output", () => {
  it('is its last lines, an object as text, errors last', () => {
    expect(jobTail({ output: ['one', 'two', { Name: 'x' }], errors: ['no space left'] }, 3)).toEqual(['two', '{"Name":"x"}', 'no space left']);
  });
  it('is nothing before it wrote anything', () => expect(jobTail({ output: [], errors: [] }, 6)).toEqual([]));
});
