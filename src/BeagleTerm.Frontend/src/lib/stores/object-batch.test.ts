import { describe, expect, it } from 'vitest';
import { expandObjectsBatch, type SmObjectsPayload } from './object-batch';
import type { ObjectData } from '$lib/types';

const row = (n: number, extra: Partial<ObjectData> = {}): ObjectData =>
  ({ id: `${n}`, typeName: 't', displayName: `r${n}`, kind: 'fileEntry', properties: {}, ...extra }) as ObjectData;

describe('expandObjectsBatch', () => {
  it("puts each ref'd set back and leaves a row with its own lists alone", () => {
    const cols = [{ name: 'A', label: 'A' }];
    const own = [{ name: 'B', label: 'B' }];
    const p: SmObjectsPayload = {
      sessionId: 's', executionId: 'e', data: [row(1), row(2, { columns: own, actions: [] })],
      columnSets: [cols], actionSets: [[]], columnsRef: [0, -1], actionsRef: [0, -1]
    };
    const out = expandObjectsBatch(p);
    expect(out[0].columns).toBe(cols);
    expect(out[0].actions).toEqual([]);
    expect(out[1].columns).toBe(own);
  });

  it("is idempotent and passes an older daemon's batch through", () => {
    const p: SmObjectsPayload = { sessionId: 's', executionId: 'e', data: [row(1)] };
    expect(expandObjectsBatch(p)).toBe(p.data);
    const q: SmObjectsPayload = { ...p, data: [row(1)], columnSets: [[{ name: 'A', label: 'A' }]], columnsRef: [0] };
    expandObjectsBatch(q);
    expandObjectsBatch(q);
    expect(q.data[0].columns).toHaveLength(1);
  });

  it('ignores a ref past the sets', () => {
    const p: SmObjectsPayload = { sessionId: 's', executionId: 'e', data: [row(1)], columnSets: [], columnsRef: [3] };
    expect(expandObjectsBatch(p)[0].columns).toBeUndefined();
  });
});
