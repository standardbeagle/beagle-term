import { describe, expect, it } from 'vitest';
import { processLine, stateLine, stateText, tellApart, lineDetail } from './process-line';

const NOW = 1_000_000_000;
const ago = (min: number) => NOW - min * 60_000;

describe('processLine', () => {
  it('leads with the project, what it is about under it', () => {
    expect(processLine({ title: 'Fix the login test', project: 'storefront', branch: 'fix/login' }))
      .toEqual({ lead: 'storefront', leadIsProject: true, about: 'Fix the login test', branch: 'fix/login' });
  });

  it('without a project leads with what it is about', () => {
    expect(processLine({ title: 'npm run dev' })).toEqual({ lead: 'npm run dev', leadIsProject: false, about: null, branch: null });
    expect(processLine({ title: 'ledger', project: 'ledger' }).about).toBeNull();
  });
});

describe('tellApart', () => {
  const line = (key: string, project: string, title: string, branch?: string) => ({ key, line: processLine({ title, project, branch }) });

  it('says nothing where the project or the title already differs', () => {
    expect(tellApart([line('a', 'shop', 'Claude Code'), line('b', 'ledger', 'Claude Code'), line('c', 'shop', 'Fix login')]).size).toBe(0);
  });

  it('tells twins apart by branch', () => {
    expect([...tellApart([line('a', 'shop', 'Claude Code', 'main'), line('b', 'shop', 'Claude Code', 'feat/x')])]).toEqual([['a', 'main'], ['b', 'feat/x']]);
  });

  it('numbers twins on one branch, or on none', () => {
    expect([...tellApart([line('a', 'shop', 'Claude Code', 'main'), line('b', 'shop', 'Claude Code', 'main'), line('c', 'shop', 'Claude Code')])])
      .toEqual([['b', '#2'], ['c', '#3']]);
  });
});

describe('stateLine', () => {
  const why = (level: string, min?: number, more = {}) => ({ level, rank: 0, headline: '', ...(min === undefined ? { ageStyle: 'active' } : { ageFrom: ago(min) }), ...more }) as never;

  it('says what it is doing, and for how long', () => {
    expect(stateText(stateLine({ state: 'needs-input', now: NOW, why: why('needs-you', 4) }))).toBe('needs you 4m');
    expect(stateText(stateLine({ state: 'ready', now: NOW, why: why('idle', 26) }))).toBe('idle 26m');
    expect(stateText(stateLine({ state: 'ready', now: NOW, since: ago(62) }))).toBe('idle 1h');
    expect(stateText(stateLine({ state: 'disconnected', now: NOW }))).toBe('disconnected');
  });

  it('counts a working one from its turn, not from its last output', () => {
    expect(stateText(stateLine({ state: 'working', now: NOW, why: why('working'), turnStartedAt: ago(12) }))).toBe('working 12m');
  });

  it('a state that has only begun is said without a time', () => {
    expect(stateText(stateLine({ state: 'working', now: NOW, why: why('working') }))).toBe('working');
    expect(stateText(stateLine({ state: 'ready', now: NOW, since: NOW - 2000 }))).toBe('idle');
  });

  it('says quiet when the daemon says the silence may mean it is stuck', () => {
    expect(stateLine({ state: 'working', now: NOW, why: why('stuck', 14, { quietAfterMs: 0 }), turnStartedAt: ago(30) }))
      .toEqual({ word: 'quiet', age: '14m', tone: 'warn' });
  });

  it('gives the estimate where there is one, and drops a spent one', () => {
    const at = (t: number) => stateLine({ state: 'working', now: NOW, why: why('waiting', 6, { estimate: { kind: 'starts', at: t } }) }).estimate;
    expect(at(NOW + 9 * 60_000)).toBe('starts in ~9m');
    expect(at(ago(1))).toBeUndefined();
  });

  it("a loss is said in its own words, and a program that reports nothing just runs", () => {
    expect(stateText(stateLine({ state: 'disconnected', now: NOW, interrupted: 'session lost' }))).toBe('session lost');
    expect(stateText(stateLine({ state: 'ready', now: NOW, silent: true, since: ago(3) }))).toBe('running');
  });
});

describe('what is said after the project', () => {
  const line = (title: string, branch: string | null, untitled = false) => ({ ...processLine({ title, project: 'ledger', branch }), untitled });
  it('is the title, and what tells it from a twin', () => {
    expect(lineDetail(line('Fix the login test', 'fix/login'))).toEqual({ text: 'Fix the login test', beside: null, isBranch: false });
    expect(lineDetail(line('Fix the login test', 'fix/login'), 'fix/login')).toEqual({ text: 'Fix the login test', beside: 'fix/login', isBranch: false });
  });
  it('is the branch for a session without a title, never the agent and the branch both', () => {
    expect(lineDetail(line('Claude Code', 'fix/login', true))).toEqual({ text: 'fix/login', beside: null, isBranch: true });
    expect(lineDetail(line('Claude Code', 'main', true), 'main')).toEqual({ text: 'main', beside: null, isBranch: true });
  });
  it('is the agent when the branch says nothing', () => {
    expect(lineDetail(line('Claude Code', 'main', true))).toEqual({ text: 'Claude Code', beside: null, isBranch: false });
    expect(lineDetail(line('Claude Code', null, true), '#2')).toEqual({ text: 'Claude Code', beside: '#2', isBranch: false });
  });
});
