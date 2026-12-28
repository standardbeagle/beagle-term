import { describe, expect, it } from 'vitest';
import { EARLIER_FOLD_AFTER, failureTail, lastOutputLine, orderBySeq, planList } from './console-list';
import type { Execution } from '../types/terminal';

let clock = 0;
function exec(id: string, opts: { seq?: number; done?: boolean; exit?: number; text?: string; host?: string; notice?: true } = {}): { execution: Execution } {
  const t = new Date(++clock * 1000);
  return {
    execution: {
      id, command: id, sessionId: 's', startTime: t,
      ...(opts.done !== false ? { endTime: t, exitCode: opts.exit ?? 0 } : {}),
      ...(opts.seq ? { consoleSeq: opts.seq } : {}),
      ...(opts.host ? { hostKey: opts.host } : {}),
      ...(opts.notice ? { notice: opts.notice } : {}),
      outputs: opts.text ? [{ type: 'text', block: { content: opts.text, stream: 'stdout', timestamp: '' } }] : []
    } as Execution
  };
}

describe('orderBySeq', () => {
  it('sorts by the daemon order, never by a clock', () => {
    const rows = [exec('b', { seq: 2 }), exec('a', { seq: 1 }), exec('c', { seq: 3 })];
    expect(orderBySeq(rows).map((r) => r.execution.id)).toEqual(['a', 'b', 'c']);
  });
  it('keeps a row without a seq after the one before it', () => {
    const rows = [exec('old'), exec('x', { seq: 5 }), exec('sys'), exec('y', { seq: 4 })];
    expect(orderBySeq(rows).map((r) => r.execution.id)).toEqual(['old', 'y', 'x', 'sys']);
  });
});

describe('planList', () => {
  it('collapses a finished row once a newer command started; the newest stays open; a user-opened one stays open', () => {
    const rows = [exec('a', { seq: 1 }), exec('b', { seq: 2 }), exec('c', { seq: 3 })];
    const plan = planList(rows, { userOpened: new Set(['a']) });
    expect([...plan.collapsed]).toEqual(['b']);
  });

  it('does not collapse the output above a message from the app; a later command still does', () => {
    const rows = [exec('ls', { seq: 1 }), exec('uploading', { notice: true }), exec('failed', { notice: true })];
    expect([...planList(rows).collapsed]).toEqual([]);
    rows.push(exec('pwd', { seq: 2 }));
    expect([...planList(rows).collapsed]).toEqual(['ls', 'uploading', 'failed']);
  });

  it('counts commands, not app messages, towards the Earlier fold', () => {
    const rows = [exec('ls', { seq: 1 }), ...Array.from({ length: EARLIER_FOLD_AFTER }, (_, i) => exec(`n${i}`, { notice: true }))];
    expect(planList(rows).earlier).toEqual([]);

    // Past the limit the old messages go under the fold with their commands, and only commands are counted.
    rows.push(...Array.from({ length: EARLIER_FOLD_AFTER }, (_, i) => exec(`c${i}`, { seq: i + 2 })));
    const plan = planList(rows);
    expect(plan.earlier).toHaveLength(EARLIER_FOLD_AFTER + 1);
    expect(plan.earlierCommands).toBe(1);
    expect(plan.rows[0]?.execution.id).toBe('c0');
  });

  it('never collapses or folds a live row', () => {
    const rows = [exec('live', { seq: 1, done: false }), exec('b', { seq: 2 })];
    expect(planList(rows).collapsed.has('live')).toBe(false);
  });

  it('folds the oldest finished rows past the limit, only on the far side of the oldest live one', () => {
    const rows = Array.from({ length: EARLIER_FOLD_AFTER + 3 }, (_, i) => exec(`f${i}`, { seq: i + 1 }));
    rows.push(exec('live', { seq: 100, done: false }));
    const plan = planList(rows);
    expect(plan.earlier.map((r) => r.execution.id)).toEqual(['f0', 'f1', 'f2']);
    expect(plan.rows.at(-1)?.execution.id).toBe('live');
    expect(planList(rows, { earlierOpen: true }).earlier).toEqual([]);
  });

  it('mirrors for the entry at the top: newest first', () => {
    const rows = [exec('a', { seq: 1 }), exec('b', { seq: 2 })];
    expect(planList(rows, { entryAtTop: true }).rows.map((r) => r.execution.id)).toEqual(['b', 'a']);
  });

  it('shows the machine column only with two or more machines', () => {
    expect(planList([exec('a', { seq: 1 }), exec('b', { seq: 2 })]).machineColumn).toBe(false);
    expect(planList([exec('a', { seq: 1 }), exec('b', { seq: 2, host: 'buildhost3' })]).machineColumn).toBe(true);
  });
});

describe('row text', () => {
  it('keeps the last three lines of a failure and the last line of any row', () => {
    const failed = exec('f', { exit: 1, text: 'one\ntwo\nthree\nfour\n' }).execution;
    expect(failureTail(failed)).toEqual(['two', 'three', 'four']);
    expect(lastOutputLine(failed)).toBe('four');
    expect(failureTail(exec('ok', { text: 'x' }).execution)).toEqual([]);
  });
});
