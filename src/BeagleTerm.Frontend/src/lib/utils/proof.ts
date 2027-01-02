/** What finished work shows for itself, in words, and its files in parts. Shared by the window and the phone. */
import type { RpcOptions, RpcOutcome } from '$lib/stores/rpc';
import type { Proof, ProofDraft, ProofKind, ProofPiece, ProofWish, ProofWishes } from '$lib/types/proof';

export const PROOF_NAME: Record<ProofKind, string> = {
  video: 'Video', presentation: 'Presentation', report: 'Executive report', 'press-release': 'Press release'
};
export const PROOF_ACT: Record<ProofKind, string> = { video: 'Play', presentation: 'Open', report: 'Read', 'press-release': 'Read' };

export const PROOF_KINDS = Object.keys(PROOF_NAME) as ProofKind[];
export const WISH_NAME: Record<ProofWish, string> = { always: 'Always', 'when-it-applies': 'When it applies', never: 'Never' };
/** When each kind applies. */
export const PROOF_APPLIES: Record<ProofKind, string> = {
  video: 'The finished thing in use, 30 to 90 seconds with captions. It applies when something visible changed.',
  presentation: 'A few pages with before and after, figures, and what is not proven. It applies when there is something to present.',
  report: 'One page in plain words: what is better and for whom, evidence, risk, cost, what comes next. It applies when the work matters beyond its task.',
  'press-release': 'The facts of work worth telling others. It applies to new features and releases. Nothing is published by itself.'
};

/** As `backlog:add` takes it; undefined: nothing was chosen. */
export const wishText = (w: ProofWishes): string | undefined => PROOF_KINDS.filter((k) => w[k]).map((k) => `${k}=${w[k]}`).join(',') || undefined;

/** The category of the notice about a task's proof (ProofNotices.cs). */
export const PROOF_NOTICE = 'beagleterm.proof';

/** More than this is not taken into the memory of a phone or a window; it can be seen with a player on its host. */
export const MOST_SHOWN_BYTES = 200 * 1024 * 1024;

function names(kinds: ProofKind[]): string {
  const all = kinds.map((k) => PROOF_NAME[k].toLowerCase());
  return [...all.slice(0, -2), all.slice(-2).join(' and ')].join(', ');
}

/** An agent before the last one brought it: it does not count for this one's work. */
export const isEarlier = (p: Proof, piece: ProofPiece) => p.beganAt !== undefined && Date.parse(piece.at) < Date.parse(p.beganAt);

/** Where it stands, in one line. Null: its agent is at work and brought nothing yet. */
export function proofWords(p: Proof): string | null {
  switch (p.stage) {
    case 'missing': return `Finished, proof missing: ${names(p.missing)}`;
    case 'handedIn': return p.pieces.some((x) => !isEarlier(p, x)) ? 'Finished, with its proof' : 'Finished, nothing to show';
    case 'accepted': return 'You accepted its proof';
    case 'sentBack': return 'You sent its proof back';
    case 'open': return p.pieces.some((x) => !isEarlier(p, x)) ? 'Its agent is at work; this was handed in so far' : null;
  }
}

/** Where a written text stands, in one line. */
export function draftWords(d: ProofDraft): string {
  const again = d.rewriteProblem ? `. It could not be written again: ${d.rewriteProblem.replace(/\.$/, '')}` : '';
  const why = d.problem ? `: ${d.problem.replace(/\.$/, '')}` : '';
  switch (d.stage) {
    case 'writing': return d.writtenAt ? 'It is being written again' : 'It is being written';
    case 'unwritten': return `Unwritten${why}`;
    case 'unreviewed': return `Draft by ${d.writer}, unreviewed${why}${again}`;
    case 'reviewed': return `Draft by ${d.writer}, reviewed by ${d.reviewer}${again}`;
  }
}

/** A file that can be read from a host: one that was handed in, or a text written from it. */
export type ProofSource = Pick<ProofPiece, 'file' | 'bytes'> & { kind: string };
export const draftFile = (d: ProofDraft): ProofSource => ({ kind: 'draft', file: `${d.id}.md`, bytes: d.bytes });

export type ProofRequest = <T>(type: string, payload: Record<string, unknown>, options?: RpcOptions) => Promise<RpcOutcome<T>>;
export type ProofFile = { blob: Blob } | { error: string };

const TYPES: Record<string, string> = { mp4: 'video/mp4', webm: 'video/webm', html: 'text/html', md: 'text/markdown' };
const RETRIES = 20;
const RETRY_EVERY_MS = 1_500;

/** Fetches a file part after part; a lost connection is waited for. `live` false: nobody waits for it any more. */
export async function fetchProof(request: ProofRequest, hostKey: string, id: string, piece: ProofSource, onProgress: (received: number, bytes: number) => void,
  live: () => boolean = () => true, pause = (ms: number) => new Promise<void>((r) => setTimeout(r, ms))): Promise<ProofFile> {
  if (piece.bytes > MOST_SHOWN_BYTES) return { error: 'It is too large to show here. Its file is on the host, in the data folder under proof.' };
  const parts: Uint8Array<ArrayBuffer>[] = [];
  let at = 0;
  let lost = 0;
  while (at < piece.bytes) {
    if (!live()) return { error: 'It was closed.' };
    const outcome = await request<{ result?: { data?: unknown; offset?: unknown; file?: unknown } }>('proof:read', { hostKey, id, kind: piece.kind, offset: at });
    if (!outcome.ok) {
      if (outcome.error.code !== 'disconnected' || ++lost > RETRIES) return { error: outcome.error.message };
      await pause(RETRY_EVERY_MS);
      continue;
    }
    lost = 0;
    const { data, offset, file } = outcome.value?.result ?? {};
    if (file !== piece.file) return { error: 'Its agent handed in another one meanwhile. Open it again.' };
    const part = typeof data === 'string' ? Uint8Array.from(atob(data), (c) => c.charCodeAt(0)) : new Uint8Array();
    if (offset !== at || !part.length || at + part.length > piece.bytes) return { error: 'The file did not arrive whole.' };
    parts.push(part);
    at += part.length;
    onProgress(at, piece.bytes);
  }
  return { blob: new Blob(parts, { type: TYPES[piece.file.split('.').pop() ?? ''] ?? 'application/octet-stream' }) };
}

/** What a view of one task's proof can ask of its host. */
export interface ProofActs {
  file(piece: ProofSource, onProgress: (received: number, bytes: number) => void, live: () => boolean): Promise<ProofFile>;
  /** `seen`: the `changedAt` of what is on screen. The host refuses a word on something it changed since. */
  accept(seen: string): Promise<ProofSaid>;
  sendBack(seen: string, comment: string): Promise<ProofSaid>;
  /** Has the text made from it written again. */
  write(): Promise<ProofSaid>;
}
/** `done`: the host has the user's word. `say`: what the user has to know, a refusal or that the agent could not be told. */
export interface ProofSaid { done: boolean; say: string | null }

/** @param after Brings the list up to date once the host answered. */
export function proofActs(request: ProofRequest, hostKey: string, id: string, after: () => Promise<unknown>): ProofActs {
  async function act(type: string, fields: Record<string, unknown>): Promise<ProofSaid> {
    const outcome = await request<{ result?: { untold?: unknown } }>(type, { hostKey, id, ...fields }, { timeoutMs: 60_000 });
    await after();
    if (!outcome.ok) return { done: false, say: outcome.error.message };
    const untold = outcome.value?.result?.untold;
    return { done: true, say: typeof untold === 'string' ? `Your comment is kept, but its agent was not told: ${untold.replace(/\.$/, '')}.` : null };
  }
  return {
    file: (piece, onProgress, live) => fetchProof(request, hostKey, id, piece, onProgress, live),
    accept: (seen) => act('proof:accept', { seen }),
    sendBack: (seen, comment) => act('proof:sendBack', { seen, comment }),
    write: () => act('proof:write', {})
  };
}
