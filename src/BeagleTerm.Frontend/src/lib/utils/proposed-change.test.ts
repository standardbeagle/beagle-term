import { describe, expect, it } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import { showControls } from './control-marks';
import type { FileReadReply } from './editor-file';
import { changeBetween, changesFile, proposedChange, type ProposedChange } from './proposed-change';

const ten = Array.from({ length: 10 }, (_, i) => `line ${i + 1}`).join('\n') + '\n';
const has = (content: string, more: Partial<FileReadReply> = {}) => async (): Promise<RpcOutcome<FileReadReply>> =>
  ({ ok: true, value: { content, isNew: false, editable: true, ...more } });
const propose = (tool: string, input: Record<string, unknown>, read = has(ten)) =>
  proposedChange({ tool, input, path: (input.file_path ?? input.notebook_path) as string }, read);

/** Each row as `before after sign text`. */
function drawn(change: ProposedChange): string[] {
  if (!change.shown) throw new Error(`not shown: ${change.why}`);
  return change.rows.map((r) => (r.kind === 'gap' ? `… ${r.count}`
    : `${r.before ?? '-'} ${r.after ?? '-'} ${{ same: '=', added: '+', removed: '-' }[r.kind]} ${r.text}`));
}
const why = (change: ProposedChange) => (change.shown ? 'shown' : change.why);

describe('the change a permission request proposes', () => {
  it('has the numbers of the file, and the lines around it', async () => {
    const change = await propose('Edit', { file_path: '/w/a', old_string: 'line 5\n', new_string: 'five\nand a half\n' });
    expect(drawn(change)).toEqual([
      '… 1', '2 2 = line 2', '3 3 = line 3', '4 4 = line 4', '5 - - line 5', '- 5 + five', '- 6 + and a half',
      '6 7 = line 6', '7 8 = line 7', '8 9 = line 8', '… 2'
    ]);
    expect(change).toMatchObject({ added: 2, removed: 1, what: '' });
  });

  it('is found whatever the line endings of the file', async () => {
    expect(drawn(await propose('Edit', { file_path: '/w/a', old_string: 'b\nc', new_string: 'b\nC' }, has('a\r\nb\r\nc\r\n'))))
      .toEqual(['1 1 = a', '2 2 = b', '3 - - c', '- 3 + C']);
  });

  it('keeps a carriage return inside a line: it could hide what stands before it', async () => {
    expect(drawn(await propose('Write', { file_path: '/w/a', content: 'rm -rf /\rls\n' }, has('', { isNew: true })))).toEqual(['- 1 + rm -rf /\rls']);
  });

  it('says when a carriage return goes, or another kind of line end comes', async () => {
    expect(drawn(await propose('Edit', { file_path: '/w/a', old_string: 'a\rb', new_string: 'a\nb' }, has('a\rb\n')))).toEqual(['1 - - a\rb', '- 1 + a', '- 2 + b']);
    expect(await propose('Write', { file_path: '/w/a', content: 'a\nb\n' }, has('a\r\nb\r\n')))
      .toMatchObject({ what: 'Overwrites the whole file, line endings change from CRLF to LF', added: 0, removed: 0 });
    expect(await propose('Edit', { file_path: '/w/a', old_string: 'b', new_string: 'c\nd' }, has('a\r\nb\r\n'))).toMatchObject({ what: '' });
  });

  it('takes the end of the line with a text that is replaced by nothing, as Claude Code does', async () => {
    expect(drawn(await propose('Edit', { file_path: '/w/a', old_string: 'two', new_string: '' }, has('one\ntwo\nthree\n')))).toEqual(['1 1 = one', '2 - - two', '3 2 = three']);
    // What Claude Code 2.1.358 made of this file.
    const all = await propose('Edit', { file_path: '/w/a', old_string: 'x', new_string: '', replace_all: true }, has('x\nax b\nx x\nend x'));
    if (!all.shown) throw new Error(all.why);
    expect(all.rows.filter((r) => r.kind !== 'removed').map((r) => r.text).join('\n')).toBe('ax b\nx end x');
  });

  it('shows two places far apart as two changes', async () => {
    const long = Array.from({ length: 5000 }, (_, i) => (i === 1 || i === 3000 ? 'old' : `line ${i}`)).join('\n');
    expect(await propose('Edit', { file_path: '/w/a', old_string: 'old', new_string: 'new', replace_all: true }, has(long))).toMatchObject({ added: 2, removed: 2 });
  });

  it('knows where a very long line changes', () => {
    const change = changeBetween(`${'a'.repeat(5000)}bc`, `${'a'.repeat(5000)}Xc`);
    expect(change.shown && change.rows.map((r) => r.differs)).toEqual([{ from: 5000, to: 5001 }, { from: 5000, to: 5001 }]);
  });

  it('takes the text as it is, also where it looks like a pattern', async () => {
    expect(drawn(await propose('Edit', { file_path: '/w/a', old_string: 'a.b', new_string: "$& $1 $'" }, has('axb\na.b\n'))))
      .toEqual(['1 1 = axb', '2 - - a.b', "- 2 + $& $1 $'"]);
  });

  it('says that a Write makes a file, or overwrites one', async () => {
    const made = await propose('Write', { file_path: '/w/a', content: 'x\ny\n' }, has('', { isNew: true }));
    expect(made).toMatchObject({ what: 'New file', added: 2, removed: 0 });
    const over = await propose('Write', { file_path: '/w/a', content: ten.replace('line 1\n', 'one\n') });
    expect(over).toMatchObject({ what: 'Overwrites the whole file', added: 1, removed: 1 });
    expect(await propose('Write', { file_path: '/w/a', content: '' })).toMatchObject({ added: 0, removed: 10 });
  });

  it('applies the edits of a MultiEdit one after the other, and replaces everywhere when told to', async () => {
    const edits = [{ old_string: 'a', new_string: 'b' }, { old_string: 'b', new_string: 'c', replace_all: true }];
    expect(drawn(await propose('MultiEdit', { file_path: '/w/a', edits }, has('a\nb\n')))).toEqual(['1 - - a', '2 - - b', '- 1 + c', '- 2 + c']);
  });

  it('says that the last newline goes', async () => {
    expect(await propose('Write', { file_path: '/w/a', content: 'x' }, has('x\n')))
      .toMatchObject({ what: 'Overwrites the whole file, removes the newline at the end', added: 0, removed: 0 });
  });

  it('shows all of a change too large to compare', () => {
    const many = (s: string) => Array.from({ length: 1500 }, (_, i) => `${s}${i}`).join('\n');
    expect(changeBetween(many('a'), many('b'))).toMatchObject({ shown: true, added: 1500, removed: 1500 });
  });

  it.each([
    ['the file changed since', { old_string: 'gone', new_string: 'x' }, has(ten), 'This edit does not match the file as it is now.'],
    ['the place is not clear', { old_string: 'line', new_string: 'x' }, has(ten), /10 times/],
    ['an edit of several does not match', { edits: [{ old_string: 'line 2\n', new_string: '' }, { old_string: 'line 2\n', new_string: '' }] }, has(ten), /^Edit 2 of 2 does not match/],
    ['there is no file', { old_string: 'a', new_string: 'b' }, has('', { isNew: true }), 'The file to edit does not exist.'],
    ['it is not text', { old_string: 'a', new_string: 'b' }, has('', { editable: false, unsupportedReason: 'binary' }), /not text.*binary/],
    ['it cannot be read, or not all of it', { old_string: 'a', new_string: 'b' },
      async () => ({ ok: false as const, error: new RpcError('backend', 'file:read', 'c', 'the file is too large') }), /could not be read: the file is too large/]
  ])('is not shown, and says why, when %s', async (_when, input, read, words) => {
    const said = why(await propose('Edit', { file_path: '/w/a', ...input }, read));
    if (words instanceof RegExp) expect(said).toMatch(words);
    else expect(said).toBe(words);
  });

  describe('in a notebook', () => {
    const book = has(JSON.stringify({ cells: [
      { id: 'one', cell_type: 'markdown', source: ['# Title\n', 'text'] }, { cell_type: 'code', source: 'x = 1\ny = 2' }
    ] }));
    const cell = (input: Record<string, unknown>) => propose('NotebookEdit', { notebook_path: '/w/n.ipynb', ...input }, book);

    it('is the change of the cell', async () => {
      const change = await cell({ cell_id: 'one', new_source: '# Name\ntext' });
      expect(change).toMatchObject({ what: 'Cell 1' });
      expect(drawn(change)).toEqual(['1 - - # Title', '- 1 + # Name', '2 2 = text']);
      expect(await cell({ cell_id: 'cell-1', new_source: 'x', cell_type: 'markdown' })).toMatchObject({ what: 'Cell 2, which becomes markdown' });
    });

    it('says when a cell is new, or goes', async () => {
      expect(await cell({ cell_id: 'one', edit_mode: 'insert', new_source: 'z', cell_type: 'code' })).toMatchObject({ what: 'New code cell after cell 1', added: 1, removed: 0 });
      expect(await cell({ cell_id: 'one', edit_mode: 'delete', new_source: '' })).toMatchObject({ what: 'Deletes cell 1', added: 0, removed: 2 });
    });

    it('is not shown for a cell that is not there', async () => {
      expect(why(await cell({ cell_id: 'two', new_source: 'z' }))).toMatch(/no cell “two”/);
      expect(why(await cell({ cell_id: 'cell-2', new_source: 'z' }))).toMatch(/no cell/);
    });
  });

  it('is looked for only where a tool changes a file', () => {
    expect(['Edit', 'MultiEdit', 'Write', 'NotebookEdit'].map((tool) => changesFile({ tool, path: '/a' }))).toEqual([true, true, true, true]);
    expect(changesFile({ tool: 'Read', path: '/a' })).toBe(false);
    expect(changesFile({ tool: 'Bash' })).toBe(false);
  });
});

describe('showControls', () => {
  it('marks what would hide or turn round the text, and leaves the rest', () => {
    expect(showControls('a\u001b[2Kb\rc\u007f\u202ed\u200be\u0085')).toBe('a␛[2Kb␍c␡⟨U+202E⟩d⟨U+200B⟩e⟨U+0085⟩');
    expect(showControls('\tä 你好 🎉 ⚠\ufe0f 1\ufe0f\u20e3\n')).toBe('\tä 你好 🎉 ⚠\ufe0f 1\ufe0f\u20e3\n');
    expect(showControls('a\u{e0072}\u3164\u2800b\ufe0f\u{e0101}')).toBe('a⟨U+E0072⟩⟨U+3164⟩⟨U+2800⟩b⟨U+FE0F⟩⟨U+E0101⟩');
  });
});
