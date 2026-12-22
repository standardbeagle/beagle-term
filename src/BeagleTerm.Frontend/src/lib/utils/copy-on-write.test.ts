import { describe, it, expect } from 'vitest';
import { produce, recordOf } from './copy-on-write';

interface Exec { id: string; endTime?: Date; outputs: { type: string; message?: string; attachSessionId?: string }[] }
interface Tab { executions: Exec[]; activeExecutionIds: string[]; pendingCommandQueue: string[]; inputBuffer: string }

function tab(): Tab {
  return {
    executions: [
      { id: 'a', outputs: [{ type: 'text', message: 'one' }] },
      { id: 'b', outputs: [{ type: 'pty' }] },
      { id: 'c', outputs: [] }
    ],
    activeExecutionIds: ['b'],
    pendingCommandQueue: ['p-1', 'p-2'],
    inputBuffer: ''
  };
}

describe('produce', () => {
  it('returns the base itself when nothing was written', () => {
    const base = tab();
    expect(produce(base, (d) => { void d.executions.find((e) => e.id === 'b')?.outputs.length; })).toBe(base);
  });

  it('copies only the path to a write, and leaves the base untouched', () => {
    const base = tab();
    const next = produce(base, (d) => {
      const e = d.executions.find((x) => x.id === 'b')!;
      e.endTime = new Date(0);
    });
    expect(next).not.toBe(base);
    expect(next.executions).not.toBe(base.executions);
    expect(next.executions[1]).not.toBe(base.executions[1]);
    expect(next.executions[1].endTime).toEqual(new Date(0));
    // Siblings and untouched subtrees keep their identity.
    expect(next.executions[0]).toBe(base.executions[0]);
    expect(next.executions[2]).toBe(base.executions[2]);
    expect(next.executions[1].outputs).toBe(base.executions[1].outputs);
    expect(next.activeExecutionIds).toBe(base.activeExecutionIds);
    expect(base.executions[1].endTime).toBeUndefined();
  });

  it('a nested write through find() copies the nested object, not the base', () => {
    const base = tab();
    const next = produce(base, (d) => {
      const pty = d.executions.find((x) => x.id === 'b')!.outputs.find((o) => o.type === 'pty')!;
      pty.attachSessionId = 'process:1';
    });
    expect(next.executions[1].outputs[0].attachSessionId).toBe('process:1');
    expect(base.executions[1].outputs[0].attachSessionId).toBeUndefined();
  });

  it('push, filter, splice and shift behave as on plain arrays', () => {
    const base = tab();
    const next = produce(base, (d) => {
      d.executions.push({ id: 'd', outputs: [] });
      d.executions = d.executions.filter((e) => e.id !== 'a');
      d.pendingCommandQueue.splice(0, 1);
      d.activeExecutionIds.shift();
    });
    expect(next.executions.map((e) => e.id)).toEqual(['b', 'c', 'd']);
    expect(next.executions[0]).toBe(base.executions[1]);
    expect(next.pendingCommandQueue).toEqual(['p-2']);
    expect(next.activeExecutionIds).toEqual([]);
    expect(base.executions.map((e) => e.id)).toEqual(['a', 'b', 'c']);
    expect(base.pendingCommandQueue).toEqual(['p-1', 'p-2']);
  });

  it('a base element moved by an earlier write is still copied, never written through', () => {
    const base = tab();
    const next = produce(base, (d) => {
      d.executions.shift();
      d.executions[0].endTime = new Date(1);
    });
    expect(next.executions[0].id).toBe('b');
    expect(next.executions[0].endTime).toEqual(new Date(1));
    expect(base.executions[1].endTime).toBeUndefined();
  });

  it('identity comparisons between reads inside the recipe hold', () => {
    const base = tab();
    produce(base, (d) => {
      const b = d.executions.find((e) => e.id === 'b');
      expect(d.executions.find((e) => e === b)).toBe(b);
      expect(Array.isArray(d.executions)).toBe(true);
    });
  });

  it('spreads drafts into new arrays and resolves them', () => {
    const base = tab();
    const fresh: Exec = { id: 'z', outputs: [] };
    const next = produce(base, (d) => { d.executions = [fresh, ...d.executions]; });
    expect(next.executions[0]).toBe(fresh);
    expect(next.executions[1]).toBe(base.executions[0]);
  });

  it('dates are leaves, not drafts', () => {
    const base = { e: { endTime: new Date(5) } };
    const next = produce(base, (d) => { expect(d.e.endTime).toBeInstanceOf(Date); d.e.endTime = new Date(6); });
    expect(next.e.endTime).toEqual(new Date(6));
    expect(base.e.endTime).toEqual(new Date(5));
  });

  it('every version of a record is the same record; a new object is a new one', () => {
    const base = tab();
    const once = produce(base, (d) => { d.executions[1].endTime = new Date(1); });
    const twice = produce(once, (d) => { d.executions[1].endTime = new Date(2); });

    expect(twice.executions[1]).not.toBe(base.executions[1]);
    expect(recordOf(twice.executions[1])).toBe(recordOf(base.executions[1]));
    expect(recordOf(twice.executions[1])).not.toBe(recordOf(twice.executions[0]));
    expect(recordOf({ ...twice.executions[1] })).not.toBe(recordOf(twice.executions[1]));
  });
});
