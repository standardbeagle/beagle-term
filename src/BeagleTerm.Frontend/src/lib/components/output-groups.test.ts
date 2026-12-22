import { describe, it, expect } from 'vitest';
import type { TerminalOutput } from '$lib/types';
import { groupOutputs } from './output-groups';
import { appendCappedOutputs } from '$lib/stores/execution-output-cap';
import { produce } from '$lib/utils/copy-on-write';

const text = (n: number) => ({ type: 'text', block: { content: `line ${n}` } }) as unknown as TerminalOutput;
const row = (n: number, kind = 'file') =>
  ({ type: 'object', data: { kind, columns: [{ name: 'Name' }], properties: { Name: `f${n}` } } }) as unknown as TerminalOutput;

describe('groupOutputs keys', () => {
  it('a group keeps its key when the cap drops records from the head', () => {
    let outputs = appendCappedOutputs([], Array.from({ length: 10 }, (_, i) => text(i)), { maxOutputs: 10 });
    const before = new Map(groupOutputs(outputs).map((g) => [g.type === 'text' ? g.block.block.content : '', g.key]));

    outputs = appendCappedOutputs(outputs, [text(10), text(11)], { maxOutputs: 10 });
    const after = groupOutputs(outputs);

    expect(after).toHaveLength(10);
    // Every surviving line is the same group it was: nothing to re-render, only two to add and two to drop.
    for (const g of after.slice(0, 8)) {
      const content = g.type === 'text' ? g.block.block.content : '';
      expect(g.key).toBe(before.get(content));
    }
    expect(new Set(after.map((g) => g.key)).size).toBe(10);
  });

  it('an object table keeps its key when its first rows are dropped', () => {
    let outputs = appendCappedOutputs([], [text(0), row(1), row(2), row(3)], { maxOutputs: 4 });
    const table = groupOutputs(outputs).find((g) => g.type === 'objects')!;

    outputs = appendCappedOutputs(outputs, [row(4), row(5)], { maxOutputs: 4 });
    const groups = groupOutputs(outputs);

    expect(groups).toHaveLength(1);
    expect(groups[0].key).toBe(table.key);
    expect(groups[0].type === 'objects' && groups[0].objects).toHaveLength(4);
  });

  it('an appended group does not rename the ones before it', () => {
    const first = appendCappedOutputs([], [row(1), text(2)]);
    const keys = groupOutputs(first).map((g) => g.key);
    const next = appendCappedOutputs(first, [row(3, 'process'), text(4)]);
    expect(groupOutputs(next).map((g) => g.key).slice(0, 2)).toEqual(keys);
    expect(new Set(groupOutputs(next).map((g) => g.key)).size).toBe(4);
  });

  it('separate runs of one kind are separate groups with separate keys', () => {
    const outputs = [row(1), text(2), row(3)];
    const groups = groupOutputs(outputs);
    expect(groups.map((g) => g.type)).toEqual(['objects', 'text', 'objects']);
    expect(groups[0].key).not.toBe(groups[2].key);
  });

  it('objects without columns of one kind are ONE table, not one each', () => {
    const plain = (n: number, kind = 'generic') =>
      ({ type: 'object', data: { kind, displayName: `item${n}`, properties: { Id: n } } }) as unknown as TerminalOutput;
    const groups = groupOutputs([plain(1), plain(2), plain(3), row(4), plain(5, 'hashtable'), plain(6)]);
    expect(groups.map((g) => (g.type === 'objects' ? g.objects.length : 0))).toEqual([3, 1, 1, 1]);
  });

  // The store writes copy-on-write, so a write to a record makes a new object. The key follows the
  // record, not the object: a new key here destroys the mounted terminal and builds another.
  it('a terminal keeps its key when the spawn answer stamps its process and directory on it', () => {
    const block = { outputs: [{ type: 'pty', command: 'pwsh', args: [], sessionManagerId: 'sm' } as TerminalOutput] };
    const [before] = groupOutputs(block.outputs);

    const stamped = produce(block, (b) => {
      const pty = b.outputs[0];
      if (pty.type === 'pty') { pty.attachSessionId = 'proc-1'; pty.cwd = '/work'; }
    });
    const [after] = groupOutputs(stamped.outputs);

    expect(stamped.outputs[0]).not.toBe(block.outputs[0]);
    expect(after).toMatchObject({ type: 'pty', attachSessionId: 'proc-1', cwd: '/work' });
    expect(after.key).toBe(before.key);

    const again = produce(stamped, (b) => { if (b.outputs[0].type === 'pty') b.outputs[0].sessionManagerId = 'sm-2'; });
    expect(groupOutputs(again.outputs)[0].key).toBe(before.key);
  });

  it('two terminals stamped in one write keep their own keys', () => {
    const pty = (command: string) => ({ type: 'pty', command, args: [] }) as TerminalOutput;
    const block = { outputs: [pty('a'), pty('b')] };
    const keys = groupOutputs(block.outputs).map((g) => g.key);
    const stamped = produce(block, (b) => { for (const o of b.outputs) if (o.type === 'pty') o.cwd = '/work'; });
    expect(groupOutputs(stamped.outputs).map((g) => g.key)).toEqual(keys);
    expect(new Set(keys).size).toBe(2);
  });
});
