/**
 * tests/Statewalk/models/window/chat-attachment.kdl against the real list of a chat's files and the real upload. This plays the
 * agent's host: it holds its answer to the slice until the model says what becomes of it.
 */
import { ChatAttachments, messageWithFiles } from '$lib/stores/chat-attachments.svelte';
import { RETRY_WAITS_MS, type TryRequest } from '$lib/utils/host-file-transfer';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'one-file-on-a-message';

type Outcome = { ok: true; value: unknown } | { ok: false; error: { message: string; code: string; payload?: unknown } };

const yes = (value: unknown = {}): Outcome => ({ ok: true, value });
const refused = (code: string): Outcome => ({ ok: false, error: { message: code, code: 'backend', payload: { code } } });
const silence: Outcome = { ok: false, error: { message: 'no answer', code: 'timeout' } };

/** A picture whose bytes are read without the disk, so that everything a step sets off is over when it is observed. */
const picture = () => ({ name: 'shot.png', size: 3, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(3) }) }) as unknown as File;

export function start({ passTime }: ScenarioHost): Scenario {
  const uploads = new Map<string, 'Part' | 'Whole'>();
  let ids = 0;
  let silent = false;
  /** Answers the slice that is on its way. */
  let slice: ((outcome: Outcome) => void) | null = null;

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
    return yes({ path: `/host/${id}/shot.png`, name: 'shot.png', bytes: 3 });
  };
  const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) =>
    (silent && method !== 'files:uploadAbort' ? silence : answer(method, String(payload.uploadId)))) as unknown as TryRequest;

  const files = new ChatAttachments(tryRequest);
  let sent: string | null = null;
  let closed = false;

  const answerSlice = (outcome: Outcome) => {
    const resolve = slice;
    slice = null;
    resolve?.(outcome);
  };
  /** Lets every wait between two tries pass, each once what came before it has been handled. */
  const waitOut = async () => {
    for (let i = 0; i < RETRY_WAITS_MS.length; i++) {
      for (let turn = 0; turn < 50; turn++) await Promise.resolve();
      passTime(Math.max(...RETRY_WAITS_MS));
    }
  };
  /** As AiChat's sendMessage. */
  const send = () => {
    const taken = files.blocked ? null : files.take();
    if (taken) sent = messageWithFiles('Look', taken);
  };
  const close = () => {
    files.clear();
    closed = true;
    answerSlice(yes());
  };

  const actions: Record<string, () => void> = {
    attach() { files.add([picture()]); },
    arrives() { answerSlice(yes()); },
    hostSilent() {
      silent = true;
      answerSlice(silence);
    },
    hostBack() {
      silent = false;
      passTime(Math.max(...RETRY_WAITS_MS));
    },
    staysSilent() { void waitOut(); },
    noRoom() {
      uploads.clear();
      answerSlice(refused('disk-full'));
    },
    retry() {
      silent = false;
      files.retry(files.items[0].id);
    },
    remove() {
      files.remove(files.items[0].id);
      // The slice that was on its way is answered after the file was taken off.
      answerSlice(yes());
      silent = false;
    },
    send,
    sendTooEarly: send,
    close,
    closeAfter: close
  };

  return {
    perform(action) {
      const act = actions[action];
      if (!act) return false;
      act();
      return true;
    },
    observe(instance) {
      if (instance === 'message') return sent ? (closed ? 'ClosedAfter' : 'SentWithFile') : closed ? 'Closed' : 'Draft';
      if (instance === 'copy') {
        if (uploads.size > 1) return `Other(${uploads.size} uploads)`;
        const [[id, state] = [null, 'None']] = uploads;
        return state === 'Whole' && sent?.includes(`/host/${id}/shot.png`) ? 'Given' : state;
      }
      if (files.items.length === 0) return 'None';
      const { state } = files.items[0];
      return state[0].toUpperCase() + state.slice(1);
    }
  };
}
