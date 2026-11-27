import { describe, expect, it, vi } from 'vitest';
import { copyText, isSelectionCopyKey } from './terminal-copy';

const key = (over: Partial<KeyboardEvent>) =>
  ({ type: 'keydown', key: 'c', ctrlKey: true, shiftKey: false, altKey: false, metaKey: false, ...over }) as KeyboardEvent;

describe('isSelectionCopyKey', () => {
  it('is plain Ctrl+C on key down', () => {
    expect(isSelectionCopyKey(key({}))).toBe(true);
    expect(isSelectionCopyKey(key({ key: 'C' }))).toBe(true);
  });

  it('is not Ctrl+Shift+C (the explicit copy chord), Alt/Meta, other keys or key up', () => {
    expect(isSelectionCopyKey(key({ shiftKey: true }))).toBe(false);
    expect(isSelectionCopyKey(key({ altKey: true }))).toBe(false);
    expect(isSelectionCopyKey(key({ metaKey: true }))).toBe(false);
    expect(isSelectionCopyKey(key({ key: 'v' }))).toBe(false);
    expect(isSelectionCopyKey(key({ ctrlKey: false }))).toBe(false);
    expect(isSelectionCopyKey(key({ type: 'keyup' }))).toBe(false);
  });
});

describe('copyText', () => {
  it('uses the async clipboard when it accepts', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    const execCopy = vi.fn().mockReturnValue(true);
    expect(await copyText('ABCD-1234', { writeText, execCopy })).toBe(true);
    expect(writeText).toHaveBeenCalledWith('ABCD-1234');
    expect(execCopy).not.toHaveBeenCalled();
  });

  it('falls back to the legacy copy when the async clipboard refuses', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    const writeText = vi.fn().mockRejectedValue(new DOMException('Document is not focused.', 'NotAllowedError'));
    const execCopy = vi.fn().mockReturnValue(true);
    expect(await copyText('ABCD-1234', { writeText, execCopy })).toBe(true);
    expect(execCopy).toHaveBeenCalledWith('ABCD-1234');
    warn.mockRestore();
  });

  it('falls back when there is no async clipboard, and reports a copy that failed both ways', async () => {
    expect(await copyText('x', { execCopy: () => true })).toBe(true);
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    expect(await copyText('x', { writeText: () => Promise.reject(new Error('no')), execCopy: () => false })).toBe(false);
    warn.mockRestore();
  });
});
