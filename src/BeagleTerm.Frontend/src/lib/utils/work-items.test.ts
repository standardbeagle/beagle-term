import { describe, it, expect } from 'vitest';
import {
  itemAbout, itemLines, itemOrb, itemState, jobTail, orderItems, parseWorkDescription, shortCommand, tailLines, type WorkItem
} from './work-items';

const item = (over: Partial<WorkItem> = {}): WorkItem => ({
  id: 'job:a', source: 'job', ref: 'a', kind: 'server', view: 'icon', commandKey: 'pnpm dev', commandLine: 'pnpm dev --host',
  name: null, project: 'shop', host: null, running: true, needsUser: false, failed: false, seen: false, state: 'working',
  ended: null, startedAt: 0, endedAt: null, agent: null, ...over
});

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
    expect(itemState(item({ running: false, ended: 'failed' }), 0)).toBe('failed');
  });
  it('is marked by how it ended, or that it runs', () => {
    expect(itemOrb(item({ ended: 'failed', failed: true }))).toBe('exit');
    expect(itemOrb(item({ ended: 'done' }))).toBe('done');
    expect(itemOrb(item())).toBe('running');
  });
});

it('is in the order it started, whatever became of it', () => {
  const ids = orderItems([
    item({ id: 'new', startedAt: 9 }), item({ id: 'old', startedAt: 1 }), item({ id: 'asks', startedAt: 8, needsUser: true }),
    item({ id: 'failed', startedAt: 7, failed: true })
  ]).map((i) => i.id);
  expect(ids).toEqual(['old', 'failed', 'asks', 'new']);
});

describe('the end of an output', () => {
  it('is its last lines, without colours or trailing blanks', () => {
    expect(tailLines('one\n\x1b[31mtwo\x1b[0m\r\nthree\n\n', 2)).toEqual(['two', 'three']);
  });
  it('shows a line rewritten in place as it ended', () => expect(tailLines('10%\r50%\r100%\ndone', 5)).toEqual(['100%', 'done']));
});

describe("the end of a job's output", () => {
  it('is its last lines, an object as text, errors last', () => {
    expect(jobTail({ output: ['one', 'two', { Name: 'x' }], errors: ['no space left'] }, 3)).toEqual(['two', '{"Name":"x"}', 'no space left']);
  });
  it('is nothing before it wrote anything', () => expect(jobTail({ output: [], errors: [] }, 6)).toEqual([]));
});
