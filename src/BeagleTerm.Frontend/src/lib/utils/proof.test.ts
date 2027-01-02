import { describe, expect, it, vi } from 'vitest';
import type { Proof, ProofDraft, ProofPiece } from '$lib/types/proof';
import { draftWords, fetchProof, MOST_SHOWN_BYTES, proofActs, proofWords, type ProofRequest } from './proof';

const piece = (over: Partial<ProofPiece> = {}): ProofPiece => ({ kind: 'report', file: 'report-1.html', bytes: 5, shows: 'x', at: '2027-01-01T09:00:00Z', withheld: 0, ...over });
const proof = (over: Partial<Proof>): Proof =>
  ({ id: 'bl_1', title: 'Search', project: 'folder:/a', projectName: 'a', stage: 'open', missing: [], pieces: [], reasons: [], changedAt: '2027-01-01T09:00:00Z', ...over });
const ok = (result: unknown) => ({ ok: true, value: { hostKey: 'local', result } });
const no = (code: string, message: string) => ({ ok: false, error: { code, message } });
const noWait = () => Promise.resolve();

/** A host that answers with these in turn. */
function host(...answers: unknown[]) {
  const ask = vi.fn(async (_type: string, _payload: Record<string, unknown>) => answers.shift());
  return { ask, request: ask as unknown as ProofRequest };
}

describe('proofWords', () => {
  it('says what is missing, and nothing of work that brought nothing yet', () => {
    expect(proofWords(proof({ stage: 'missing', missing: ['presentation', 'report'] }))).toBe('Finished, proof missing: presentation and executive report');
    expect(proofWords(proof({ stage: 'missing', missing: ['video', 'presentation', 'report'] }))).toBe('Finished, proof missing: video, presentation and executive report');
    expect(proofWords(proof({}))).toBeNull();
    // What an agent before this one brought is not its own.
    expect(proofWords(proof({ pieces: [piece()], beganAt: '2027-01-01T10:00:00Z' }))).toBeNull();
    expect(proofWords(proof({ pieces: [piece()], beganAt: '2027-01-01T08:00:00Z' }))).toContain('handed in so far');
  });
});

describe('draftWords', () => {
  const draft = (over: Partial<ProofDraft>) => ({ id: 'bl_1', kind: 'press-release', stage: 'reviewed', writer: 'agy:w', reviewer: 'codex:r', remarks: [], turn: 1, ...over }) as ProofDraft;
  it('says why a text that is there could not be written again', () => {
    expect(draftWords(draft({}))).toBe('Draft by agy:w, reviewed by codex:r');
    expect(draftWords(draft({ rewriteProblem: 'No agy CLI on this host.' }))).toBe('Draft by agy:w, reviewed by codex:r. It could not be written again: No agy CLI on this host');
  });
});

describe('fetchProof', () => {
  it('puts the parts together, and waits for a lost connection without beginning again', async () => {
    const { ask, request } = host(ok({ data: btoa('<p>'), offset: 0, file: 'report-1.html' }), no('disconnected', 'gone'), ok({ data: btoa('hi'), offset: 3, file: 'report-1.html' }));
    const got = await fetchProof(request, 'local', 'bl_1', piece(), () => {}, () => true, noWait);
    expect('blob' in got && (await got.blob.text())).toBe('<p>hi');
    expect('blob' in got && got.blob.type).toBe('text/html');
    expect(ask.mock.calls.map((c) => c[1].offset)).toEqual([0, 3, 3]);
  });

  it('never mixes two files', async () => {
    const { request } = host(ok({ data: btoa('<p>'), offset: 0, file: 'report-1.html' }), ok({ data: btoa('hi'), offset: 3, file: 'report-2.html' }));
    expect(await fetchProof(request, 'local', 'bl_1', piece(), () => {}, () => true, noWait)).toEqual({ error: expect.stringContaining('another one') });
  });

  it('asks for nothing that is too large to hold, or that nobody waits for', async () => {
    const { ask, request } = host();
    expect(await fetchProof(request, 'local', 'bl_1', piece({ bytes: MOST_SHOWN_BYTES + 1 }), () => {})).toHaveProperty('error');
    expect(await fetchProof(request, 'local', 'bl_1', piece(), () => {}, () => false)).toHaveProperty('error');
    expect(ask).not.toHaveBeenCalled();
  });
});

describe('proofActs', () => {
  it('tells a refusal from a comment that is kept while the agent was not told', async () => {
    const at = '2027-01-01T09:00:00.1234567Z';
    const after = vi.fn(noWait);
    const { ask, request } = host(no('backend', 'It is accepted already'), ok({ untold: 'Its folder is gone' }), ok({ untold: null }));
    const acts = proofActs(request, 'local', 'bl_1', after);
    expect(await acts.accept(at)).toEqual({ done: false, say: 'It is accepted already' });
    expect(await acts.sendBack(at, 'shorter')).toEqual({ done: true, say: 'Your comment is kept, but its agent was not told: Its folder is gone.' });
    expect(await acts.sendBack(at, 'shorter')).toEqual({ done: true, say: null });
    expect(ask.mock.calls[1]).toEqual(['proof:sendBack', { hostKey: 'local', id: 'bl_1', seen: at, comment: 'shorter' }, { timeoutMs: 60_000 }]);
    expect(after).toHaveBeenCalledTimes(3);
  });
});
