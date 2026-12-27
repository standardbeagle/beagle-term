/**
 * tests/Statewalk/models/window/question-file.kdl against the real files of a question and the one place its answer goes through.
 * This plays the host: what an upload leaves there, and its reply to the answer.
 */
import { createQuestionFiles, SENDING, type Given } from '$lib/utils/question-files';
import type { TryRequest } from '$lib/utils/host-file-transfer';
import type { Scenario } from './scenarios';

export const fixture = 'one-file-on-an-answer';

const QUESTION = { hostKey: 'box', for: 'post:n-1', sessionManagerId: 'sm' };
/** Its bytes are read without the disk, so that everything a step sets off is over when it is observed. */
const picture = () => ({ name: 'shot.png', type: 'image/png', size: 3, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(3) }) }) as unknown as File;

export function start(): Scenario {
  const uploads = new Map<string, 'Whole' | 'Given'>();
  let ids = 0;
  const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
    const id = String(payload.uploadId);
    if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: `u${++ids}`, forAnswer: true } };
    if (method === 'files:uploadEnd') {
      uploads.set(id, 'Whole');
      return { ok: true, value: { path: `/host/${id}`, name: 'shot.png', bytes: 3 } };
    }
    if (method === 'files:uploadAbort' && uploads.get(id) === 'Whole') uploads.delete(id);
    return { ok: true, value: {} };
  }) as unknown as TryRequest;

  const questions = createQuestionFiles(tryRequest, () => ({}));
  const files = questions.of(QUESTION);
  let reply: ((done: Given) => void) | null = null;
  let told = false;
  let over: 'Answered' | 'Settled' | null = null;
  let secondWent = false;

  const send = () => {
    void questions.send(QUESTION, (sent) => new Promise((resolve) => {
      reply = (done) => {
        // The host has them only when they were still there.
        if (!done.refused && !done.settled) for (const id of sent) if (uploads.has(id)) uploads.set(id, 'Given');
        resolve(done);
      };
    }));
    void questions.send(QUESTION, async () => { secondWent = true; return { refused: SENDING }; });
  };
  const answer = (done: Given, as: typeof over = null) => {
    over = as;
    reply!(done);
    reply = null;
  };

  const actions: Record<string, () => void> = {
    attach() { files.add([picture()]); },
    remove() { files.remove(files.items[0].id); },
    send,
    told() {
      told = true;
      questions.over(QUESTION);
    },
    taken() { answer({ refused: null }, 'Answered'); },
    refused() { answer({ refused: 'No' }); },
    refusedAfterAll() { answer({ refused: 'The terminal that asked has ended' }, 'Settled'); },
    tooLate() { answer({ refused: null, settled: true }, 'Settled'); },
    settledElsewhere() {
      over = 'Settled';
      questions.over(QUESTION);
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
      if (instance === 'answer') return secondWent ? 'Other(a second answer went)' : over ?? (reply ? (told ? 'SendingTold' : 'Sending') : 'Open');
      if (instance === 'copy') return uploads.size > 1 ? `Other(${uploads.size} files)` : [...uploads.values()][0] ?? 'None';
      if (!files.items.length) return 'None';
      return files.items[0].state === 'complete' ? 'Attached' : `Other(${files.items[0].state})`;
    }
  };
}
