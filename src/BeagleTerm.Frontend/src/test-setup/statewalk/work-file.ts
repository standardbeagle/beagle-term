/**
 * tests/Statewalk/models/window/work-file.kdl against the real list of the files on the Add work form and the real upload. This plays
 * both hosts: each holds its answer to the slice until the model says that it arrived.
 */
import { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
import type { TryRequest } from '$lib/utils/host-file-transfer';
import type { Scenario } from './scenarios';

export const fixture = 'one-file-on-new-work';

/** A picture whose bytes are read without the disk, so that everything a step sets off is over when it is observed. */
const picture = () => ({ name: 'shot.png', size: 3, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(3) }) }) as unknown as File;

export function start(): Scenario {
  const uploads = new Map<string, { on: string; state: 'Part' | 'Whole' | 'Given' }>();
  let ids = 0;
  const slices: (() => void)[] = [];
  const yes = (value: unknown = {}) => ({ ok: true, value });

  const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
    const on = String(payload.sessionManagerId);
    if (method === 'files:uploadBegin') {
      uploads.set(`u${++ids}`, { on, state: 'Part' });
      return yes({ uploadId: `u${ids}`, forAnswer: payload.for === 'backlog:add' });
    }
    const id = String(payload.uploadId);
    const upload = uploads.get(id);
    // An upload is known to its own host only.
    if (upload?.on !== on) return { ok: false, error: { message: 'unknown', code: 'backend', payload: { code: 'unknown-upload' } } };
    if (method === 'files:uploadAbort') return yes(uploads.delete(id));
    if (method === 'files:uploadChunk') return new Promise((resolve) => slices.push(() => resolve(yes())));
    if (method === 'files:uploadEnd') upload.state = 'Whole';
    return yes({ path: `/host/${id}/shot.png`, name: 'shot.png', bytes: 3 });
  }) as unknown as TryRequest;

  const to = (host: string) => ({ for: 'backlog:add', route: () => ({ sessionManagerId: host }) });
  let host = 'first';
  let added = false;
  const files = new ChatAttachments(tryRequest, to(host));

  const answerSlices = () => { for (const resolve of slices.splice(0)) resolve(); };
  const choose = (next: string) => {
    host = next;
    files.retarget(to(next));
    // What was on its way to the host before is answered only now.
    answerSlices();
  };
  /** As addWork.add, and what the session server then does with the ids. */
  const add = () => {
    if (files.blocked) return;
    const given = files.uploads();
    for (const id of given) uploads.get(id)!.state = 'Given';
    files.given(given);
    added = true;
  };

  const actions: Record<string, () => void> = {
    attach() { files.add([picture()]); },
    arrives: answerSlices,
    remove() {
      files.remove(files.items[0].id);
      answerSlices();
    },
    chooseFirst: () => choose('first'),
    chooseSecond: () => choose('second'),
    add,
    addTooEarly: add
  };

  return {
    perform(action) {
      const act = actions[action];
      if (!act) return false;
      act();
      return true;
    },
    observe(instance) {
      if (instance === 'work') return `${added ? 'Added' : ''}On${host === 'first' ? 'First' : 'Second'}`;
      if (instance === 'file') {
        const state = files.items[0]?.state;
        return !state ? 'None' : state === 'waiting' ? 'Sending' : state[0].toUpperCase() + state.slice(1);
      }
      const here = [...uploads.values()].filter((u) => u.on === instance);
      return here.length > 1 ? `Other(${here.length} uploads)` : (here[0]?.state ?? 'None');
    }
  };
}
