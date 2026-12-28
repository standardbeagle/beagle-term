import { describe, it, expect } from 'vitest';
import { RpcError, type RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import { acceptHeld, keysRequest, messageRequest, sendTyping, type TypingOutcome } from './typing';

/**
 * Walks `tests/Statewalk/models/checked/phone-held-accept.kdl` against the real sender: the terminal as its session server
 * keeps it (open in window A, in window B, in none, ended) moves between a refusal and each accept, in every order up to
 * three accepts, and what was typed, asked and kept is compared with what the model allows.
 */
type World = 'A' | 'B' | 'free' | 'gone';
const WORLDS: World[] = ['A', 'B', 'free', 'gone'];

function daemon(how: 'error' | 'reply') {
  const host = { world: 'A' as World, typed: [] as Array<Record<string, unknown>>, asked: [] as Array<{ method: string; payload: Record<string, unknown> }> };
  const no = (method: string, code: string, holder?: string): RpcOutcome<unknown> =>
    how === 'reply'
      ? { ok: true, value: { status: 'refused', reason: code, holderClientId: holder ?? null } }
      : { ok: false, error: new RpcError('backend', method, 'c', 'refused', { code, ...(holder ? { holderClientId: holder } : {}) }) };
  const transport = {
    linkStatus: () => 'connected',
    request: async (method: string, payload: Record<string, unknown>) => {
      host.asked.push({ method, payload });
      if (host.world === 'gone') return no(method, 'process-exited');
      if (host.world !== 'free' && payload.force !== host.world) return no(method, 'held', host.world);
      host.typed.push(payload);
      return { ok: true, value: { status: 'delivered' } };
    }
  } as unknown as MobileTransport;
  return { host, transport };
}

const walks = (steps: number): World[][] => (steps === 0 ? [[]] : walks(steps - 1).flatMap((w) => WORLDS.map((x) => [...w, x])));

describe('typing into a terminal a window has open', () => {
  for (const how of ['error', 'reply'] as const) {
    it(`goes in once, past no window the user did not accept, or stays to be sent (refused in an ${how})`, async () => {
      for (const walk of walks(4)) {
        const { host, transport } = daemon(how);
        let inBox = true;
        const request = { ...messageRequest({ processId: 'p', sessionManagerId: 'host:x' }, 'go on'), onTyped: () => { inBox = false; } };
        host.world = walk[0];
        let outcome: TypingOutcome = await sendTyping(transport, request);
        for (const [i, world] of walk.entries()) {
          const at = `${walk.slice(0, i + 1).join(' → ')}`;
          // The words are in the box exactly until they are typed, and are typed at most once.
          expect(inBox, at).toBe(outcome.kind === 'refused');
          expect(host.typed.length, at).toBe(inBox ? 0 : 1);
          if (!outcome.held) {
            expect(world === 'free' || world === 'gone' || outcome.kind === 'sent', at).toBe(true);
            break;
          }
          // Refused by a window: that one is asked about.
          expect(outcome.held.holderClientId, at).toBe(world);
          expect(outcome.text, at).toMatch(/Type here anyway\?/);
          if (i + 1 === walk.length) break;
          const accepted = outcome.held.holderClientId;
          host.world = walk[i + 1];
          outcome = await acceptHeld(transport, outcome.held);
          if (outcome.kind === 'sent') expect([accepted, 'free'], at).toContain(host.world);
          if (host.world === 'gone') expect(outcome.text, at).toBe('This terminal has ended.');
        }
        // Every repeat is the refused request itself with a holder named: never an attach, a resize or a takeover.
        const { payload } = messageRequest({ processId: 'p', sessionManagerId: 'host:x' }, 'go on');
        for (const s of host.asked) {
          const { force: _force, ...rest } = s.payload;
          expect(s.method).toBe('msg:send');
          expect(rest).toEqual(payload);
        }
      }
    });
  }

  it('is accepted only for the question it was meant for, over a link that is there; else the offer stays', async () => {
    const { host, transport } = daemon('error');
    let asks: 'same' | 'changed' | 'unknown' = 'unknown';
    const { held } = await sendTyping(transport, { ...messageRequest({ processId: 'p', sessionManagerId: null }, 'yes'), stillAsked: async () => asks });
    expect(await acceptHeld(transport, held!)).toMatchObject({ kind: 'refused', held });
    asks = 'same';
    const offline = { ...transport, linkStatus: () => 'disconnected' } as MobileTransport;
    expect(await acceptHeld(offline, held!)).toMatchObject({ kind: 'refused', held, text: expect.stringMatching(/Not connected/) });
    asks = 'changed';
    expect(await acceptHeld(transport, held!)).toMatchObject({ kind: 'refused', held: null, code: 'changed' });
    expect(host.asked).toHaveLength(1);
    asks = 'same';
    expect((await acceptHeld(transport, held!)).kind).toBe('sent');
  });

  it('asks nothing it cannot take an answer to: held by nobody named is said, not asked', async () => {
    const transport = {
      request: async (method: string) => ({ ok: false, error: new RpcError('backend', method, 'c', 'refused', { code: 'held' }) })
    } as unknown as MobileTransport;
    const outcome = await sendTyping(transport, keysRequest({ processId: 'p', sessionManagerId: null }, '1'));
    expect(outcome).toMatchObject({ kind: 'refused', held: null, text: 'Your computer’s window has this terminal open.' });
  });
});
