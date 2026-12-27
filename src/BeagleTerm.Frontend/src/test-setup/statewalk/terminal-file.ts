/**
 * tests/Statewalk/models/window/terminal-file.kdl against the real store of a terminal's files and the real upload. This plays the
 * agent's host, which holds its answer to the slice until the model says what becomes of it, and the terminal's component.
 */
import { createTerminalFiles } from '$lib/stores/terminal-files.svelte';
import type { TryRequest } from '$lib/utils/host-file-transfer';
import type { Scenario } from './scenarios';

export const fixture = 'one-file-on-a-terminal';

const TERMINAL = 'p1';

type Outcome = { ok: true; value: unknown } | { ok: false; error: { message: string; code: string; payload?: unknown } };

const yes = (value: unknown = {}): Outcome => ({ ok: true, value });
const refused = (code: string): Outcome => ({ ok: false, error: { message: code, code: 'backend', payload: { code } } });

/** A picture whose bytes are read without the disk, so that everything a step sets off is over when it is observed. */
const picture = () => ({ name: 'shot.png', size: 3, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(3) }) }) as unknown as File;

export function start(): Scenario {
  const uploads = new Map<string, 'Part' | 'Whole'>();
  let ids = 0;
  /** Answers the slice that is on its way. */
  let slice: ((outcome: Outcome) => void) | null = null;
  let end: (processId: string) => void = () => {};

  const answer = (method: string, id: string): Outcome | Promise<Outcome> => {
    if (method === 'files:uploadBegin') {
      uploads.set(`u${++ids}`, 'Part');
      return yes({ uploadId: `u${ids}` });
    }
    if (method === 'files:uploadAbort') return yes(uploads.delete(id));
    if (!uploads.has(id)) return refused('unknown-upload');
    if (method === 'files:uploadChunk') return new Promise((resolve) => { slice = resolve; });
    if (method === 'files:uploadStatus') return yes({ received: 0 });
    uploads.set(id, 'Whole');
    return yes({ path: `/host/${id}`, insert: `/host/${id}`, name: 'shot.png', bytes: 3 });
  };
  const answerSlice = (outcome: Outcome) => {
    const resolve = slice;
    slice = null;
    resolve?.(outcome);
  };

  const store = createTerminalFiles({
    tryRequest: (async (method: string, payload: Record<string, unknown> = {}) => answer(method, String(payload.uploadId))) as unknown as TryRequest,
    notify: () => {},
    onEnded: (ended) => { end = ended; }
  });
  let typed = '';
  let ended = false;
  const draw = () => store.shown(TERMINAL, (text) => { typed += text; });
  let hide: (() => void) | null = draw();
  const show = () => { hide = draw(); };
  const item = () => store.of(TERMINAL).items[0];
  const arrives = () => answerSlice(yes());

  const actions: Record<string, () => void> = {
    drop() { store.attach(TERMINAL, 'sm', [picture()]); },
    arrives,
    arrivesUnseen: arrives,
    noRoom() {
      uploads.clear();
      answerSlice(refused('disk-full'));
    },
    retry() { store.of(TERMINAL).retry(item().id); },
    remove() {
      store.of(TERMINAL).remove(item().id);
      // The slice that was on its way is answered after the file was taken off.
      answerSlice(yes());
    },
    hide() {
      hide?.();
      hide = null;
    },
    show,
    showWithFile: show,
    end() {
      // The store listens from the first file on: before that there is nothing to give up.
      end(TERMINAL);
      ended = true;
      answerSlice(yes());
    }
  };

  return {
    perform(action) {
      const act = actions[action];
      if (!act) return false;
      act();
      return true;
    },
    observe(instance) {
      if (instance === 'place') return ended ? 'Ended' : hide ? 'Shown' : 'Hidden';
      if (instance === 'copy') {
        if (uploads.size > 1) return `Other(${uploads.size} uploads)`;
        const [[id, state] = [null, 'None']] = uploads;
        const times = id ? typed.split(`/host/${id} `).length - 1 : 0;
        if (times > 1) return `Other(typed ${times} times)`;
        return state === 'Whole' && times === 1 ? 'Given' : state;
      }
      const shown = item();
      if (!shown) return 'None';
      if (shown.state === 'complete') return 'Ready';
      return shown.state === 'failed' ? 'Failed' : 'Sending';
    }
  };
}
