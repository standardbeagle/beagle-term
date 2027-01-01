/**
 * What all edits of a file come to: read from the record of a chat, as its host gives it, and worked out against the file now.
 */
import { describe, expect, it } from 'vitest';
import { parseTurnFold, type ChatTurnFold } from '$lib/stores/chat-turn-fold';
import { changesInAcpRecord, changesInClaudeRecord, changesOfResults, combinedChange, withMissing, type ChangedFile, type CombinedChange } from './chat-changes';

const base64 = (s: string) => btoa(String.fromCharCode(...new TextEncoder().encode(s)));
const page = (...lines: object[]) => [base64(lines.map((l) => JSON.stringify(l) + '\n').join(''))];

let calls = 0;
function claudeCall(name: string, input: object, detail?: object | null, text = 'ok', more: object = {}) {
  const id = `t${++calls}`;
  return [
    { type: 'assistant', message: { id: `m${calls}`, role: 'assistant', content: [{ type: 'text', text: 'Now.' }, { type: 'tool_use', id, name, input }] } },
    { type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, content: text, ...more }] }, ...(detail ? { tool_use_result: detail } : {}) }
  ];
}
/** An edit as the CLI reports it. `original` null: the file was too long for it to send. */
const edit = (path: string, from: string, to: string, original: string | null, patch: object[] = [], all = false) =>
  claudeCall('Edit', { file_path: path, old_string: from, new_string: to, replace_all: all },
    { filePath: path, oldString: from, newString: to, originalFile: original, structuredPatch: patch });
const create = (path: string, content: string) =>
  claudeCall('Write', { file_path: path, content }, { type: 'create', filePath: path, content, structuredPatch: [], originalFile: null });

const rowsOf = (c: CombinedChange) => (c.together && c.change.shown ? c.change.rows.filter((r) => r.kind === 'added' || r.kind === 'removed').map((r) => (r.kind === 'added' ? '+' : '-') + r.text) : c);
const whatOf = (c: CombinedChange) => (c.together && c.change.shown ? c.change.what : undefined);
const noteOf = (c: CombinedChange) => (c.together ? c.note : undefined);
const only = async (...lines: object[]): Promise<ChangedFile> => {
  const { files } = await changesInClaudeRecord([page(...lines)]);
  expect(files).toHaveLength(1);
  return files[0];
};

describe('the record of a /claude chat', () => {
  it('gives every file once, with all its edits, and counts the commands', async () => {
    const changes = await changesInClaudeRecord([
      page(...edit('/w/a', 'one', 'ONE', 'one\ntwo\n'), ...create('/w/b', 'x\n')),
      page(...claudeCall('Bash', { command: 'sed -i s/a/b/ c' }), ...edit('/w/a', 'two', 'TWO', 'ONE\ntwo\n'))
    ]);
    expect(changes.files.map((f) => [f.path, f.edits.length])).toEqual([['/w/a', 2], ['/w/b', 1]]);
    expect(changes).toMatchObject({ commands: 1, untold: [], gaps: [] });
    expect(rowsOf(combinedChange(changes.files[0], 'ONE\nTWO\n'))).toEqual(['-one', '-two', '+ONE', '+TWO']);
  });

  it('leaves out what failed, was refused, or has no result', async () => {
    const [asked] = edit('/w/c', 'a', 'b', 'a');
    const changes = await changesInClaudeRecord([page(...claudeCall('Edit', { file_path: '/w/a', old_string: 'a', new_string: 'b' }, null, 'no match', { is_error: true }), asked)]);
    expect(changes.files).toEqual([]);
  });

  it('finds the result of a call on the next page, and a line cut by the end of one', async () => {
    const [asked, answered] = edit('/w/a', 'one', 'two', 'one\n');
    const line = JSON.stringify(answered) + '\n';
    const { files } = await changesInClaudeRecord([[...page(asked), base64(line.slice(0, 40))], [base64(line.slice(40))]]);
    expect(files.map((f) => f.path)).toEqual(['/w/a']);
  });

  it('says where it has holes', async () => {
    const { gaps } = await changesInClaudeRecord([[base64('\n[beagleterm: 40 bytes could not be written here]\n')]]);
    expect(gaps).toEqual([expect.stringContaining('40 bytes')]);
    expect(withMissing({ files: [], commands: 0, untold: [], gaps }, 'The link is down.').gaps[0]).toContain('The link is down.');
  });
});

describe('all edits of a file as one change', () => {
  it('is what is there now, and says when something else had a part in it', async () => {
    const file = await only(...edit('/w/a', 'one', 'ONE', 'one\ntwo\n'));
    expect(noteOf(combinedChange(file, 'ONE\ntwo\n'))).toBe('');
    expect(noteOf(combinedChange(file, 'ONE\r\ntwo\r\n')), 'the CLI gives every file with LF').toBe('');
    const later = combinedChange(file, 'ONE\ntwo\nthree\n');
    expect(rowsOf(later)).toEqual(['-one', '+ONE', '+three']);
    expect(noteOf(later)).toContain('something else changed the file too');
  });

  it('shows nothing of an edit that was taken back', async () => {
    const file = await only(...edit('/w/a', 'one', 'ONE', 'one\n'), ...edit('/w/a', 'ONE', 'one', 'ONE\n'));
    expect(rowsOf(combinedChange(file, 'one\n'))).toEqual([]);
  });

  it('is a new file, and one that is gone', async () => {
    const made = await only(...create('/w/a', 'x\n'), ...edit('/w/a', 'x', 'y', 'x\n'));
    expect([whatOf(combinedChange(made, 'y\n')), rowsOf(combinedChange(made, 'y\n'))]).toEqual(['New file', ['+y']]);
    expect([whatOf(combinedChange(made, null)), rowsOf(combinedChange(made, null))]).toEqual(['Created in this chat, and deleted since', []]);
    const old = await only(...edit('/w/a', 'one', 'ONE', 'one\n'));
    expect([whatOf(combinedChange(old, null)), rowsOf(combinedChange(old, null))]).toEqual(['Deleted since', ['-one']]);
  });

  it('believes the CLI about the text it wrote', async () => {
    const file = await only(...claudeCall('Edit', { file_path: '/w/a', old_string: 'one', new_string: 'two  ' },
      { filePath: '/w/a', oldString: 'one', newString: 'two', originalFile: 'one\n', structuredPatch: [] }));
    expect(noteOf(combinedChange(file, 'two\n'))).toBe('');
  });
});

describe('a file the CLI did not send', () => {
  const at = (n: number, ...lines: string[]) => [{ oldStart: n, newStart: n, lines }];

  it('is worked back from the edits, newest first', async () => {
    const file = await only(...edit('/w/a', 'one', 'two', null), ...edit('/w/a', 'two', 'three', null));
    const all = combinedChange(file, 'head\nthree\ntail\n');
    expect(rowsOf(all)).toEqual(['-one', '+three']);
    expect(noteOf(all)).toContain('What else changed in this file is not shown');
  });

  it('is found by the lines around an edit, where its own text is there twice or gone', async () => {
    const twice = await only(...edit('/w/a', 'b', '}', null, at(3, ' c', '-b', '+}')));
    expect(rowsOf(combinedChange(twice, '}\na\nc\n}\n'))).toEqual(['-b', '+}']);
    const removed = await only(...edit('/w/a', 'b\n', '', null, at(2, ' a', '-b', ' c')));
    expect(rowsOf(combinedChange(removed, 'a\nc\n'))).toEqual(['-b']);
  });

  it('is worked back from the first edit that came with the file', async () => {
    const file = await only(...edit('/w/a', 'one', 'two', null), ...edit('/w/a', 'two', 'three', 'two\nend\n'));
    expect(rowsOf(combinedChange(file, 'other\n'))).toEqual(['-one', '-end', '+other']);
  });

  it.each([
    ['gone', null, 'The file is deleted now'],
    ['changed where the edit was', 'four\n', 'cannot be found in the file any more'],
    ['ambiguous', 'two\ntwo\n', 'not for certain']
  ])('is not guessed: %s', async (_what, now, why) => {
    const file = await only(...edit('/w/a', 'one', 'two', null));
    expect(combinedChange(file, now)).toMatchObject({ together: false, why: expect.stringContaining(why) });
  });

  it('is not guessed when it was overwritten, or is a notebook', async () => {
    const over = await only(...claudeCall('Write', { file_path: '/w/a', content: 'new' }, { type: 'update', filePath: '/w/a', originalFile: null, structuredPatch: [] }));
    const book = await only(...claudeCall('NotebookEdit', { notebook_path: '/w/a', new_source: 'new' }, { new_source: 'new' }));
    for (const file of [over, book]) expect(combinedChange(file, 'new')).toMatchObject({ together: false });
  });
});

describe('the record of an /acp chat', () => {
  const line = (method: string, params: object) => JSON.stringify({ jsonrpc: '2.0', method, params: { sessionId: 'x', ...params } });
  const row = (id: string, status = 'completed', more: object = {}) => ({ id, kind: 'edit', title: `Edit ${id}`, status, afterSeg: 0, folded: true, ms: 1, ...more });
  const fold = (ordinal: number, rows: object[], more: object = {}) =>
    line('acp.turnFold', { fold: { ordinal, state: 'completed', rows, counts: { commands: 1 }, segments: [], hasFold: true, ...more } });
  const brought = (id: string, ...changes: object[]) => line('acp.callResult', { id, changes });

  it('shows several edits of a file as one, a diff on another page than its call included', async () => {
    const { files, commands, untold } = await changesInAcpRecord([
      [brought('a', { path: 'src/a', before: 'one\n', after: 'two\n' }), brought('n', { path: '/w/n', before: null, after: 'x\n' })],
      [fold(1, [row('a'), row('n')]), brought('b', { path: '/w/src/a', before: 'two\n', after: 'three\n' }), fold(2, [row('b')])]
    ], '/w');
    expect([files.map((f) => [f.path, f.edits.length]), commands, untold]).toEqual([[['/w/src/a', 2], ['/w/n', 1]], 2, []]);
    expect(rowsOf(combinedChange(files[0], 'top\nthree\n'))).toEqual(['-one', '+three']);
    expect([whatOf(combinedChange(files[1], 'x\n')), noteOf(combinedChange(files[1], 'x\n'))]).toEqual(['New file', '']);
  });

  it('names the edits that came without a diff, and leaves out those that were not made', async () => {
    const { files, untold } = await changesInAcpRecord([[
      brought('no', { path: '/w/no', before: 'a', after: 'b' }),
      fold(1, [row('a', 'completed', { path: '/w/a' }), row('d', 'completed', { kind: 'delete', title: 'Delete d' }), row('no', 'denied'), row('f', 'failed'), row('r', 'completed', { kind: 'read' })])
    ]]);
    expect([files, untold]).toEqual([[], ['/w/a', 'Delete d']]);
  });

  it('does not show an edit of the running turn that still waits for an answer', async () => {
    const running = parseTurnFold(JSON.parse(fold(1, [row('a', 'pending'), row('b')], { state: 'running' })).params.fold)!;
    const { files, gaps, untold } = await changesInAcpRecord([[brought('a', { path: '/w/a', before: 'a', after: 'b' })]], null, () => [running]);
    expect([files, gaps, untold]).toEqual([[], [], ['Edit b']]);
  });

  it('does not work back through a diff that was cut, and says what its host left out', async () => {
    const { files, gaps } = await changesInAcpRecord([[brought('a', { path: '/w/a', before: 'one\n', after: 'two\n', cut: true }),
      line('acp.gap', { lost: 1 }), fold(1, [row('a')], { rowsOmitted: 5 })]]);
    expect(combinedChange(files[0], 'two\n')).toMatchObject({ together: false, why: expect.stringContaining('Only part') });
    expect(gaps).toEqual(['Part of the chat is missing.', expect.stringContaining('more calls than are listed')]);
  });

  it('shows a diff whose call is not listed, and says what is not known of it', () => {
    const { files, gaps } = changesOfResults([['z', { omitted: 0, changes: [{ path: '/w/z', before: 'a', after: 'b', cut: false }] }]], [] as ChatTurnFold[]);
    expect(files.map((f) => f.path)).toEqual(['/w/z']);
    expect(gaps).toEqual([expect.stringContaining('not on record whether')]);
  });
});
