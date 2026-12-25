/**
 * tests/Statewalk/models/checked/typed-overtake.kdl, walked: the phone's own code (typed-keys.svelte.ts under terminal-view) and a
 * session server that numbers keys and guards a held terminal, through every order in which two requests can arrive.
 */
import { describe, it, expect } from 'vitest';
import { RpcError, type RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import { createTerminalView } from './terminal-view.svelte';

const settle = async () => { for (let i = 0; i < 4; i++) await new Promise((r) => setTimeout(r, 0)); };
const CTRL_C = '\u0003';

/** Steps: the oldest request on its way arrives, the newest does, the user presses Ctrl+C. */
type Step = 'oldest' | 'newest' | 'ctrlC';

async function walk(steps: Step[], held: boolean): Promise<string | null> {
  const way: Array<() => void> = [];
  const got: string[] = [];
  let [run, through] = [0, 0];
  let refusedAsHeld = 0;
  const no = (code: string, extra = {}): RpcOutcome<unknown> => ({ ok: false, error: new RpcError('backend', 'screen:input', 'c', 'no', { code, ...extra }) });
  const answer = (p: Record<string, unknown>): RpcOutcome<unknown> => {
    const typed = p.typed as { run: number; seq: number };
    if (typed.run !== run) [run, through] = [typed.run, 0];
    if (typed.seq > through + 1) return no('typed-gap', { typedThrough: through });
    if (typed.seq > through) {
      if (held && p.force !== 'win-1') {
        refusedAsHeld++;
        return no('held', { holderClientId: 'win-1', typedThrough: through });
      }
      got.push(atob(p.data as string));
      through = typed.seq;
    }
    return { ok: true, value: { typed: { run, through, shows: 'unknown', place: 'p' } } };
  };
  const transport = {
    name: 'dev', start: async () => ({ kind: 'ready' }), saveFile: async () => ({ name: '', size: 0 }), scopes: async () => ['observe', 'respond'],
    request: (_: string, p: Record<string, unknown>) => new Promise((resolve) => way.push(() => resolve(answer(p)))),
    on: () => () => {}, onLink: () => () => {}, linkStatus: () => 'connected'
  } as unknown as MobileTransport;
  const view = createTerminalView(transport, { processId: 'p1', sessionManagerId: null, agent: 'claude' });

  const going: Promise<unknown>[] = [view.keys('a')];
  if (held) {
    way.shift()!();
    await settle();
    if (view.status?.held?.holderClientId !== 'win-1') return 'the held terminal was not reported';
    going.push(view.typeAnyway());
    // The yes is given once it is checked that the terminal still asks the same.
    await settle();
    refusedAsHeld = 0;
  }
  let pressed = false;
  let typed = false;
  const check = () => {
    // Nobody but the phone itself is waited for, so it is sending until all of it has arrived.
    const all = got.join('') === (pressed ? `a${CTRL_C}` : 'a');
    if (!all && view.status?.kind !== 'sending') return `says ${JSON.stringify(view.status)} with ${JSON.stringify(got)}`;
    return refusedAsHeld ? 'the Type anyway was lost' : null;
  };
  for (const step of [...steps, ...Array<Step>(8).fill('oldest')]) {
    if (step === 'ctrlC') {
      if (pressed || typed) continue;
      pressed = true;
      going.push(view.keys(CTRL_C));
    } else (step === 'oldest' ? way.shift() : way.pop())?.();
    await settle();
    typed ||= got.length > 0;
    const fault = check();
    if (fault) return fault;
  }
  await Promise.all(going);
  if (got.join('') !== (pressed ? `a${CTRL_C}` : 'a')) return `the terminal got ${JSON.stringify(got)}`;
  if (view.status?.kind !== 'sent') return `ends with ${JSON.stringify(view.status)}`;
  view.stop();
  return null;
}

describe('a key that overtakes another, walked', () => {
  const steps: Step[] = ['oldest', 'newest', 'ctrlC'];
  for (const held of [false, true])
    it(`arrives in its turn${held ? ', with the Type anyway' : ''}, and is not called waiting`, async () => {
      const faults: string[] = [];
      for (let n = 0; n < 3 ** 4; n++) {
        const order = [0, 1, 2, 3].map((d) => steps[Math.floor(n / 3 ** d) % 3]);
        const fault = await walk(order, held);
        if (fault) faults.push(`${order}: ${fault}`);
      }
      expect(faults.slice(0, 3)).toEqual([]);
    });
});
