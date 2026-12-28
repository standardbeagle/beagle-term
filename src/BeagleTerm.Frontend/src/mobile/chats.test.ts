import { describe, it, expect } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { createMobileChats } from './chats.svelte';

/** Chats whose start and resume answer when the test says so. */
function slowHost() {
  let answer!: (outcome: RpcOutcome<unknown>) => void;
  const chats = createMobileChats({
    request: (async (method: string) =>
      method === 'chat:list'
        ? { ok: true, value: { chats: [] } }
        : new Promise((r) => (answer = r))) as never
  }, () => [null]);
  return { chats, started: () => answer({ ok: true, value: { chatId: 'new' } }) };
}
const other = { chatId: 'other', via: null, agent: 'codex' };
const old = { chatId: 'old', via: null, agent: 'codex' };

describe('a chat started on a slow host', () => {
  it('opens when it has started', async () => {
    const { chats, started } = slowHost();
    const asked = chats.start({ key: 'repo:demo', via: null }, 'codex', 'go');
    started();
    expect(await asked).toBeNull();
    expect(chats.opened?.chatId).toBe('new');
  });

  it('leaves the chat the user opened meanwhile in front', async () => {
    const { chats, started } = slowHost();
    const asked = chats.start({ key: 'repo:demo', via: null }, 'codex', 'go');
    chats.open(other);
    started();
    expect(await asked).toBeNull();
    expect(chats.opened?.chatId).toBe('other');
  });

  it('a resumed one replaces the ended chat, and nothing else', async () => {
    const first = slowHost();
    first.chats.open(old);
    const resumed = first.chats.resume(old);
    first.started();
    await resumed;
    expect(first.chats.opened?.chatId).toBe('new');

    const second = slowHost();
    second.chats.open(old);
    const late = second.chats.resume(old);
    second.chats.open(other);
    second.started();
    await late;
    expect(second.chats.opened?.chatId).toBe('other');
  });
});
