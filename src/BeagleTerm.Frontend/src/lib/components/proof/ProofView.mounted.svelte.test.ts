// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
import { flushSync, mount, unmount } from 'svelte';
import type { Proof, ProofDraft } from '$lib/types/proof';
import type { ProofActs } from '$lib/utils/proof';
import ProofView from './ProofView.svelte';

const at = '2027-01-01T09:00:00Z';
const proof = (over: Partial<Proof> = {}): Proof => ({
  id: 'bl_1', title: 'Search', project: 'folder:/a', projectName: 'a', stage: 'missing', missing: ['report'], changedAt: at,
  pieces: [{ kind: 'video', file: 'video-1.mp4', bytes: 4, shows: 'search in use', commit: 'abcdef1234567', at, withheld: 0 }],
  reasons: [{ kind: 'report', why: 'the figures are not in', at }, { kind: 'press-release', why: 'no new feature', at }], ...over
});

let view: ReturnType<typeof mount> | null = null;
afterEach(async () => { if (view) await unmount(view); view = null; document.body.innerHTML = ''; });

function show(props: { proof?: Proof; mayAnswer?: boolean; draft?: ProofDraft; mayWrite?: boolean } = {}) {
  const acts = {
    file: vi.fn<ProofActs['file']>(async () => ({ blob: new Blob(['film'], { type: 'video/mp4' }) })),
    accept: vi.fn<ProofActs['accept']>(async () => ({ done: true, say: null })),
    sendBack: vi.fn<ProofActs['sendBack']>(async () => ({ done: true, say: null })),
    write: vi.fn<ProofActs['write']>(async () => ({ done: true, say: null }))
  };
  view = mount(ProofView, { target: document.body, props: { proof: proof(), acts, ...props } });
  flushSync();
  return acts;
}
const q = <T extends HTMLElement>(id: string) => document.querySelector<T>(`[data-testid="${id}"]`);
const press = async (id: string) => { q<HTMLButtonElement>(id)!.click(); await vi.waitFor(() => {}); await new Promise((r) => setTimeout(r)); flushSync(); };

const draft = (over: Partial<ProofDraft> = {}): ProofDraft => ({
  id: 'bl_1', kind: 'press-release', title: 'Search', project: 'folder:/a', projectName: 'a', stage: 'reviewed', askedAt: at, writtenAt: at, bytes: 9,
  remarks: [], writer: 'agy:neon', reviewer: 'codex:astra', turn: 1, ...over
});

describe('the press release written from its facts', () => {
  it('says who wrote and read it, what is left to check, and is read as a draft', async () => {
    const acts = show({ draft: draft({ remarks: ['F2 does not say who it helps.'] }) });
    const text = () => q('proof-draft')!.textContent!.replace(/\s+/g, ' ');
    expect(text()).toContain('Press release Draft by agy:neon, reviewed by codex:astra');
    expect(text()).toContain('F2 does not say who it helps.');
    expect(q('proof-draft-write'), 'not where it may not be asked for').toBeNull();
    await press('proof-draft-read');
    expect(acts.file.mock.calls[0][0]).toEqual({ kind: 'draft', file: 'bl_1.md', bytes: 9 });
    await vi.waitFor(() => { flushSync(); expect(text()).toContain('BeagleTerm sends it nowhere.'); });
  });

  it('says why there is none, and has it tried again', async () => {
    const acts = show({ draft: draft({ stage: 'unwritten', writtenAt: null, writer: null, reviewer: null, problem: 'no agy CLI on this host' }), mayWrite: true });
    expect(q('proof-draft')!.textContent).toContain('Unwritten: no agy CLI on this host');
    expect(q('proof-draft-read')).toBeNull();
    await press('proof-draft-write');
    expect(acts.write).toHaveBeenCalledOnce();
  });
});

describe('ProofView', () => {
  it('says what came, what is missing and why', () => {
    show();
    const text = document.body.textContent!.replace(/\s+/g, ' ');
    for (const said of ['Finished, proof missing: executive report', 'Video search in use', 'made at abcdef1234', 'No executive report the figures are not in', 'No press release no new feature'])
      expect(text).toContain(said);
  });

  it('fetches a video only when it is played, and forgets it when it is closed', async () => {
    const revoked = vi.spyOn(URL, 'revokeObjectURL');
    const acts = show();
    expect(acts.file).not.toHaveBeenCalled();
    await press('proof-open-video');
    expect(q<HTMLVideoElement>('proof-video')!.src).toMatch(/^blob:/);
    await press('proof-open-video');
    expect(q('proof-video')).toBeNull();
    expect(revoked).toHaveBeenCalledOnce();
  });

  it('closes what is open when the agent replaced it, so that a yes is on what was seen', async () => {
    const { proof: first } = { proof: proof() };
    const state = $state({ proof: first });
    const acts = { file: vi.fn<ProofActs['file']>(async () => ({ blob: new Blob(['film']) })), accept: vi.fn<ProofActs['accept']>(async () => ({ done: true, say: null })), sendBack: vi.fn<ProofActs['sendBack']>(), write: vi.fn<ProofActs['write']>() };
    view = mount(ProofView, { target: document.body, props: { get proof() { return state.proof; }, acts } });
    flushSync();
    await press('proof-open-video');
    expect(q('proof-video')).not.toBeNull();
    state.proof = proof({ changedAt: '2027-01-01T09:05:00Z', pieces: [{ ...first.pieces[0], file: 'video-2.mp4' }] });
    flushSync();
    expect(q('proof-video')).toBeNull();
    await press('proof-accept');
    expect(acts.accept).toHaveBeenCalledWith('2027-01-01T09:05:00Z');
  });

  it('sends it back with a comment, and keeps what was written when the host refuses', async () => {
    const acts = show();
    acts.sendBack.mockResolvedValueOnce({ done: false, say: 'Its agent is still at work on it' });
    await press('proof-send-back');
    expect(q<HTMLButtonElement>('proof-send')!.disabled).toBe(true);
    const box = q<HTMLTextAreaElement>('proof-comment')!;
    box.value = ' say for whom ';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    flushSync();
    await press('proof-send');
    expect(acts.sendBack).toHaveBeenCalledWith(at, 'say for whom');
    expect(q('proof-said')!.textContent).toBe('Its agent is still at work on it');
    expect(q<HTMLTextAreaElement>('proof-comment')!.value).toBe(' say for whom ');
    await press('proof-send');
    expect(q('proof-comment')).toBeNull();
  });

  it('asks for the user\'s word only while it is their turn, and only where they may give it', () => {
    show({ proof: proof({ stage: 'accepted' }) });
    expect(q('proof-accept')).toBeNull();
    document.body.innerHTML = '';
    show({ mayAnswer: false });
    expect(q('proof-accept')).toBeNull();
  });
});
