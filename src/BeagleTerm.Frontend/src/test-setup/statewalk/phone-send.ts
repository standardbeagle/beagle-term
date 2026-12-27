/**
 * tests/Statewalk/models/window/phone-send.kdl against the phone's real file transfer and the real upload. This plays the
 * terminal's computer, which holds its answer to each slice until the model says what becomes of it, and the terminal's prompt.
 */
import { createFileTransfer } from '../../mobile/file-transfer.svelte';
import type { MobileTransport } from '../../mobile/transport';
import { RETRY_WAITS_MS } from '$lib/utils/host-file-transfer';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'two-files-from-the-phone';

type Outcome = { ok: true; value: unknown } | { ok: false; error: { message: string; code: string; payload?: unknown } };
type Name = 'first' | 'second';

const yes = (value: unknown = {}): Outcome => ({ ok: true, value });
const refused = (code: string): Outcome => ({ ok: false, error: { message: code, code: 'backend', payload: { code } } });
const silence: Outcome = { ok: false, error: { message: 'no answer', code: 'timeout' } };

/** A file whose bytes are read without the disk, so that everything a step sets off is over when it is observed. */
const file = (name: Name) => ({ name, size: 3, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(3) }) }) as unknown as File;

export function start({ passTime }: ScenarioHost): Scenario {
  const uploads = new Map<string, { name: string; state: 'Part' | 'Whole' }>();
  /** Answers the slice of an upload that is on its way. */
  const slices = new Map<string, (outcome: Outcome) => void>();
  let ids = 0;
  let silent = false;
  let typed = '';
  let refuseToType = false;

  const answer = (method: string, payload: Record<string, unknown>): Outcome | Promise<Outcome> => {
    const id = String(payload.uploadId);
    if (method === 'files:uploadBegin') {
      uploads.set(`u${++ids}`, { name: String(payload.name), state: 'Part' });
      return yes({ uploadId: `u${ids}` });
    }
    if (method === 'files:uploadAbort') return yes(uploads.delete(id));
    const upload = uploads.get(id);
    if (!upload) return refused('unknown-upload');
    if (method === 'files:uploadChunk') return new Promise((resolve) => { slices.set(id, resolve); });
    if (method === 'files:uploadStatus') return yes({ received: 0 });
    upload.state = 'Whole';
    return yes({ path: `/host/${id}`, insert: `/host/${id}`, name: upload.name, bytes: 3 });
  };
  const request = async (method: string, payload: Record<string, unknown> = {}) =>
    (silent && method !== 'files:uploadAbort' ? silence : answer(method, payload));

  const files = createFileTransfer({ request } as unknown as MobileTransport, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], {
    type: async (text, onTyped) => {
      if (refuseToType) return refuseToType = false;
      typed += text;
      onTyped();
      return true;
    }
  });

  const idOf = (name: Name) => [...uploads].find(([, upload]) => upload.name === name)?.[0] ?? '';
  const answerSlice = (name: Name, outcome: Outcome) => {
    const id = idOf(name);
    const resolve = slices.get(id);
    if (!resolve) throw new Error(`no slice of the ${name} file is on its way`);
    slices.delete(id);
    resolve(outcome);
  };
  const press = (button: 'cancel' | 'retry' | 'typePaths') => {
    const act = files.status?.[button];
    if (!act) throw new Error(`the status line has no ${button}: ${files.status?.text}`);
    act();
  };
  const choose = (name: Name) => {
    silent = false;
    void files.attach([file(name)]);
  };
  /** Every try goes unanswered, and every wait between two tries passes, each once what came before it has been handled. */
  const lose = (name: Name) => {
    silent = true;
    answerSlice(name, silence);
    void (async () => {
      for (let i = 0; i < RETRY_WAITS_MS.length; i++) {
        for (let turn = 0; turn < 50; turn++) await Promise.resolve();
        passTime(Math.max(...RETRY_WAITS_MS));
      }
    })();
  };
  const noRoom = (name: Name) => {
    const resolve = slices.get(idOf(name));
    slices.delete(idOf(name));
    uploads.delete(idOf(name));
    resolve?.(refused('disk-full'));
  };
  const retry = () => {
    silent = false;
    press('retry');
  };
  const answerAll = () => {
    for (const name of ['first', 'second'] as const) if (slices.has(idOf(name))) answerSlice(name, yes());
  };

  const actions: Record<string, () => void> = {
    choose: () => choose('first'),
    chooseMore: () => choose('second'),
    chooseAfterCancel: () => choose('second'),
    chooseAfterCancelOfSecond: () => {
      const cancelled = idOf('second');
      choose('second');
      slices.get(cancelled)!(yes());
      slices.delete(cancelled);
    },
    chooseInstead: () => choose('second'),
    firstArrives: () => answerSlice('first', yes()),
    firstArrivesRefused: () => {
      refuseToType = true;
      answerSlice('first', yes());
    },
    firstOfTwoArrives: () => answerSlice('first', yes()),
    secondArrives: () => answerSlice('second', yes()),
    loseFirst: () => lose('first'),
    loseSecond: () => lose('second'),
    noRoomForFirst: () => noRoom('first'),
    noRoomForSecond: () => noRoom('second'),
    retryFirst: retry,
    retrySecond: retry,
    cancelFirst: () => press('cancel'),
    cancelSecond: () => press('cancel'),
    cancelled: answerAll,
    cancelledWithOne: answerAll,
    givenUp: () => answerSlice('first', yes()),
    dismiss: () => files.dismiss(),
    typePath: () => press('typePaths')
  };

  const sendState = (): string => {
    const status = files.status;
    if (!status) return 'Idle';
    const { kind, text } = status;
    if (kind === 'done') return status.typePaths ? 'Offer' : 'Idle';
    if (text === 'Cancelling…') return 'Stopping';
    if (kind === 'busy' && status.cancel) {
      if (text === 'Sending first…') return 'First';
      if (text === 'Sending first (1 of 2)…') return 'Both';
      if (text === 'Sending second…' || text === 'Sending second (2 of 2)…') return 'Second';
    }
    if (kind === 'error' && status.retry) {
      if (text.startsWith('first was not sent.')) return 'FirstStopped';
      if (text.startsWith('first and 1 more were not sent.')) return 'BothStopped';
      if (text.startsWith('second was not sent.')) return 'SecondStopped';
    }
    if (kind === 'error' && status.typePaths) return 'Offer';
    return `Other(${kind}: ${text})`;
  };

  return {
    perform(action) {
      const act = actions[action];
      if (!act) return false;
      act();
      return true;
    },
    observe(instance) {
      if (instance === 'send') return sendState();
      const all = [...uploads].filter(([, upload]) => upload.name === instance);
      if (all.length > 1) return `Other(${all.length} uploads)`;
      if (!all.length) return 'None';
      const [id, { state }] = all[0];
      const times = typed.split(`/host/${id} `).length - 1;
      if (times > 1) return `Other(typed ${times} times)`;
      return state === 'Whole' && times === 1 ? 'Given' : state;
    }
  };
}
