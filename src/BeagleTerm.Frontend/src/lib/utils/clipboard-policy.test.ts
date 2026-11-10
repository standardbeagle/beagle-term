import { describe, expect, it, vi } from 'vitest';
import { applyOsc52, type ClipboardDeps } from './clipboard-policy';
import type { ClipboardPolicy } from './osc52';

function deps(write: ClipboardPolicy, read: ClipboardPolicy, over: Partial<ClipboardDeps> = {}) {
  const d = {
    writePolicy: () => write,
    readPolicy: () => read,
    readClipboard: vi.fn(async () => 'secret'),
    writeClipboard: vi.fn(async () => {}),
    confirm: vi.fn(async () => true),
    reply: vi.fn(),
    ...over
  };
  return d satisfies ClipboardDeps;
}
const W = { kind: 'write', selection: 'c', text: 'hi' } as const;
const R = { kind: 'read', selection: 'c' } as const;
const EMPTY = '\x1b]52;c;\x1b\\';
const SECRET = `\x1b]52;c;${btoa('secret')}\x1b\\`;

describe('OSC 52 write', () => {
  it('allow copies without asking', async () => {
    const d = deps('allow', 'deny');
    await applyOsc52(W, d);
    expect(d.writeClipboard).toHaveBeenCalledWith('hi');
    expect(d.confirm).not.toHaveBeenCalled();
  });
  it('deny drops it without asking', async () => {
    const d = deps('deny', 'allow');
    await applyOsc52(W, d);
    expect(d.writeClipboard).not.toHaveBeenCalled();
    expect(d.confirm).not.toHaveBeenCalled();
  });
  it('ask shows the text and copies only on yes', async () => {
    const yes = deps('ask', 'deny');
    await applyOsc52(W, yes);
    expect(yes.confirm).toHaveBeenCalledWith({ kind: 'write', text: 'hi' });
    expect(yes.writeClipboard).toHaveBeenCalledWith('hi');
    const no = deps('ask', 'deny', { confirm: vi.fn(async () => false) });
    await applyOsc52(W, no);
    expect(no.writeClipboard).not.toHaveBeenCalled();
  });
  it('a clipboard that refuses does not throw', async () => {
    const d = deps('allow', 'deny', { writeClipboard: vi.fn(async () => { throw new Error('no focus'); }) });
    await expect(applyOsc52(W, d)).resolves.toBeUndefined();
    expect(d.reply).not.toHaveBeenCalled();
  });
});

describe('OSC 52 read', () => {
  it('allow answers with the clipboard', async () => {
    const d = deps('deny', 'allow');
    await applyOsc52(R, d);
    expect(d.reply).toHaveBeenCalledWith(SECRET);
    expect(d.confirm).not.toHaveBeenCalled();
  });
  it('deny answers empty and never touches the clipboard', async () => {
    const d = deps('allow', 'deny');
    await applyOsc52(R, d);
    expect(d.reply).toHaveBeenCalledWith(EMPTY);
    expect(d.readClipboard).not.toHaveBeenCalled();
  });
  it('ask answers with the clipboard only on yes, and reads it only then', async () => {
    const yes = deps('deny', 'ask');
    await applyOsc52(R, yes);
    expect(yes.confirm).toHaveBeenCalledWith({ kind: 'read' });
    expect(yes.reply).toHaveBeenCalledWith(SECRET);
    const no = deps('deny', 'ask', { confirm: vi.fn(async () => false) });
    await applyOsc52(R, no);
    expect(no.reply).toHaveBeenCalledWith(EMPTY);
    expect(no.readClipboard).not.toHaveBeenCalled();
  });
  it('a clipboard that refuses still gets the asker an empty answer', async () => {
    const d = deps('deny', 'allow', { readClipboard: vi.fn(async () => { throw new Error('denied'); }) });
    await applyOsc52(R, d);
    expect(d.reply).toHaveBeenCalledTimes(1);
    expect(d.reply).toHaveBeenCalledWith(EMPTY);
  });
  it('a failing prompt counts as a refusal', async () => {
    const d = deps('deny', 'ask', { confirm: vi.fn(async () => { throw new Error('closed'); }) });
    await applyOsc52(R, d);
    expect(d.reply).toHaveBeenCalledWith(EMPTY);
    expect(d.readClipboard).not.toHaveBeenCalled();
  });
});
