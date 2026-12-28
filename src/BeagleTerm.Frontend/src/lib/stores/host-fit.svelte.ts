/**
 * How well each connected host could take one more agent for a project, and the one to suggest. Every host judges itself and
 * the suggestion is made where all of them are seen (`plan:fit`); this only asks, and keeps the answer to the last question.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { parseHosts } from '$lib/utils/project-plan-parse';

export interface HostFit {
  hostKey: string;
  /** Null when it can run there. */
  refusal: string | null;
  hasPlace: boolean;
  text: string;
}

const TIMEOUT_MS = 20_000;
interface Fit { refusal: string | null; hasPlace: boolean; text: string }
const parseFit = (v: unknown): Fit => {
  const f = v as Record<string, unknown>;
  return { refusal: typeof f.refusal === 'string' ? f.refusal : null, hasPlace: f.hasPlace === true, text: typeof f.text === 'string' ? f.text : '' };
};

export function createHostFit() {
  let hosts = $state.raw<HostFit[]>([]);
  let suggested = $state<string | null>(null);
  let loading = $state(false);
  let error = $state<string | null>(null);
  let turn = 0;
  /** What the answers on hand are about. */
  let about = '';

  return {
    /** Those that answered. A host too old for the question, or silent, is not among them. */
    get hosts() { return hosts; },
    get suggested() { return suggested; },
    get loading() { return loading; },
    get error() { return error; },
    async ask(q: { project: string; agent?: string; hostKey?: string }): Promise<void> {
      const mine = ++turn;
      const what = `${q.project} ${q.agent ?? ''}`;
      if (what !== about) [hosts, suggested, about] = [[], null, what];
      loading = true;
      error = null;
      const r = await tryRequest<Record<string, unknown>>('plan:fit', q, { timeoutMs: TIMEOUT_MS });
      if (mine !== turn) return;
      loading = false;
      if (r.ok) {
        hosts = parseHosts(r.value, parseFit).flatMap((h) => (h.result ? [{ hostKey: h.hostKey, ...h.result }] : []));
        suggested = typeof r.value.suggested === 'string' ? r.value.suggested : null;
      } else {
        [hosts, suggested, error] = [[], null, r.error.message];
      }
      flushSync();
    },
    forget() { turn++; [hosts, suggested, loading, error] = [[], null, false, null]; }
  };
}
