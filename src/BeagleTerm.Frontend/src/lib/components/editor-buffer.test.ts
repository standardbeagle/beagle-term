import { describe, expect, it } from 'vitest';
import { EditorBuffer } from './editor-buffer.svelte';

describe('editor draft recovery', () => {
  it('keeps edits B dirty when the pending save of A succeeds', async () => {
    const buffer = new EditorBuffer();
    buffer.read('disk');
    buffer.content = 'A';
    const submitted = buffer.content;
    let reply!: () => void;
    const pending = new Promise<void>((resolve) => { reply = resolve; })
      .then(() => buffer.saved(submitted));
    buffer.content = 'B';
    reply();
    await pending;

    expect(buffer.content).toBe('B');
    expect(buffer.savedContent).toBe('A');
    expect(buffer.dirty).toBe(true);
    buffer.saved('B');
    expect(buffer.dirty).toBe(false);
  });

  it('compares the current buffer to the saved snapshot, not the previous disk content', () => {
    const buffer = new EditorBuffer();
    buffer.read('disk');
    buffer.content = 'A';
    buffer.content = 'disk';
    buffer.saved('A');
    expect(buffer.dirty).toBe(true);
    buffer.content = 'A';
    expect(buffer.dirty).toBe(false);
  });

  it.each(['draft', ''])('keeps the restored draft %j dirty without a successful disk read', (draft) => {
    const buffer = new EditorBuffer(draft, true);
    // A failed read supplies no baseline. It must not turn an empty draft into a clean file.
    expect(buffer.content).toBe(draft);
    expect(buffer.savedContent).toBeNull();
    expect(buffer.dirty).toBe(true);
    buffer.content = '';
    expect(buffer.dirty).toBe(true);
    const reloaded = new EditorBuffer(buffer.content, buffer.dirty);
    expect(reloaded.content).toBe('');
    expect(reloaded.dirty).toBe(true);
  });

  it('seeds both content and savedContent from a clean remount, so a desktop switch back does not refetch', () => {
    // FileEditor.svelte's constructor receives (overlay.editorContent, overlay.editorDirty) on
    // every mount. A desktop switch away and back destroys and recreates the component while the
    // overlay (and its already-loaded clean content) survives in memory — this is that remount.
    const buffer = new EditorBuffer('disk content', false);
    expect(buffer.content).toBe('disk content');
    expect(buffer.savedContent).toBe('disk content');
    expect(buffer.dirty).toBe(false);
  });

  it('a fresh open (no prior content) seeds nothing, so the disk read still happens', () => {
    const buffer = new EditorBuffer(null, false);
    expect(buffer.content).toBeNull();
    expect(buffer.savedContent).toBeNull();
  });

  it('keeps newer draft edits when a read retry succeeds', () => {
    const buffer = new EditorBuffer('draft', true);
    buffer.content = 'newer draft';
    buffer.read('disk');
    expect(buffer.content).toBe('newer draft');
    expect(buffer.dirty).toBe(true);
    buffer.read('newer draft');
    expect(buffer.dirty).toBe(false);
  });

});
