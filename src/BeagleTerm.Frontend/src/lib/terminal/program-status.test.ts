import { describe, it, expect } from 'vitest';
import {
  readProgramStatus, rootRecord, sameProgramStatus, showsProgress, stateLabel, taskLines, MAX_TASK_LINES,
  type ProgramStatusRecord
} from './program-status';

const rec = (over: Partial<ProgramStatusRecord> & { state: ProgramStatusRecord['state'] }): ProgramStatusRecord =>
  ({ id: null, at: 1, ...over });

describe('readProgramStatus — a page re-checks what the daemon sent', () => {
  it('keeps well-formed records, root first as sent', () => {
    const out = readProgramStatus([
      { id: null, state: 'working', progress: 40, app: 'deploy', title: 'Deploy', msg: 'Pushing', at: 10, source: 'osc7501' },
      { id: 'us-east/push', state: 'blocked', kind: 'permission', at: 11 }
    ]);
    expect(out).toEqual([
      { id: null, state: 'working', progress: 40, app: 'deploy', title: 'Deploy', msg: 'Pushing', at: 10, source: 'osc7501' },
      { id: 'us-east/push', state: 'blocked', kind: 'permission', at: 11 }
    ]);
  });

  it('drops records with an unknown state or a malformed id, and duplicates of an id', () => {
    const out = readProgramStatus([
      { id: 'a', state: 'paused', at: 1 },
      { id: 'a//b', state: 'idle', at: 1 },
      { id: 'x y', state: 'idle', at: 1 },
      { id: 'ok', state: 'idle', at: 1 },
      { id: 'ok', state: 'done', at: 2 },
      null,
      'nope'
    ]);
    expect(out).toEqual([{ id: 'ok', state: 'idle', at: 1 }]);
    expect(readProgramStatus([])).toBeUndefined();
    expect(readProgramStatus({})).toBeUndefined();
  });

  it('ignores kind and progress where the protocol does, and an app outside its set', () => {
    const [w, d] = readProgramStatus([
      { id: null, state: 'working', kind: 'question', progress: 101, app: 'a b', at: 1 },
      { id: 'x', state: 'done', progress: 50, kind: 'permission', at: 1 }
    ])!;
    expect(w).toEqual({ id: null, state: 'working', at: 1 });
    expect(d).toEqual({ id: 'x', state: 'done', at: 1 });
  });

  it('strips control, bidi and invisible formatting characters from the text, and bounds it', () => {
    const [r] = readProgramStatus([{ id: null, state: 'done', msg: 'a\u0007\u202eb\u200bc\u2028d', title: 't'.repeat(500), at: 1 }])!;
    expect(r.msg).toBe('abc d');
    expect(r.title).toHaveLength(192);
  });
});

describe('what a card shows of the records', () => {
  it('the root record, and a progress bar only for working or blocked', () => {
    const records = [rec({ id: 'a', state: 'working' }), rec({ state: 'done' })];
    expect(rootRecord(records)?.state).toBe('done');
    expect(showsProgress(rec({ state: 'working' }))).toBe(true);
    expect(showsProgress(rec({ state: 'blocked' }))).toBe(true);
    expect(showsProgress(rec({ state: 'done' }))).toBe(false);
    expect(showsProgress(undefined)).toBe(false);
  });

  it('a state label for each state, naming a blocked kind and a percentage', () => {
    expect(stateLabel(rec({ state: 'blocked', kind: 'auth' }))).toBe('needs sign-in');
    expect(stateLabel(rec({ state: 'blocked' }))).toBe('needs input');
    expect(stateLabel(rec({ state: 'working', progress: 30 }))).toBe('30%');
    expect(stateLabel(rec({ state: 'working' }))).toBe('working');
    expect(stateLabel(rec({ state: 'error' }))).toBe('failed');
    expect(stateLabel(rec({ state: 'done' }))).toBe('done');
    expect(stateLabel(rec({ state: 'idle' }))).toBe('idle');
  });

  it('child records as task lines: blocked first, labelled by title or last id segment, indented by depth, bounded', () => {
    const records = [
      rec({ state: 'working' }),
      rec({ id: 'build', state: 'working', title: 'Build' }),
      rec({ id: 'build/test', state: 'error', msg: '2 failed' }),
      rec({ id: 'deploy', state: 'blocked', kind: 'permission', msg: 'Approve?' }),
      rec({ id: 'x1', state: 'idle' }),
      rec({ id: 'x2', state: 'idle' })
    ];
    const { lines, more } = taskLines(records);
    expect(lines.map((l) => l.key)).toEqual(['deploy', 'build', 'build/test', 'x1']);
    expect(lines.map((l) => l.label)).toEqual(['deploy', 'Build', 'test', 'x1']);
    expect(lines[2]).toMatchObject({ depth: 2, detail: '2 failed' });
    expect(lines).toHaveLength(MAX_TASK_LINES);
    expect(more).toBe(1);
    expect(taskLines(undefined)).toEqual({ lines: [], more: 0 });
  });

  it('two lists are the same only when every record says the same thing', () => {
    const a = [rec({ state: 'working', msg: 'x' })];
    expect(sameProgramStatus(a, [rec({ state: 'working', msg: 'x' })])).toBe(true);
    expect(sameProgramStatus(a, [rec({ state: 'working', msg: 'y' })])).toBe(false);
    expect(sameProgramStatus(a, undefined)).toBe(false);
    expect(sameProgramStatus(undefined, undefined)).toBe(true);
  });
});
