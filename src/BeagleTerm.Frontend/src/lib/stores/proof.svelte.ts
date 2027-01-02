/** What the finished work of each connected host shows for itself (`proof:list`), and the user's word on it. */
import { createHostDutyStore } from './host-duty.svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { isoHere } from '$lib/utils/formats.svelte';
import { proofActs, type ProofActs } from '$lib/utils/proof';
import type { Proof, ProofDraft, ProofHost } from '$lib/types/proof';

const duty = createHostDutyStore<ProofHost>('proof:list');
let off: (() => void) | undefined;
let viewers = 0;

export const proofStore = {
  get hosts() { return duty.hosts; },
  of(hostKey: string, id: string): Proof | null {
    return duty.hosts.find((h) => h.hostKey === hostKey)?.result?.proofs.find((p) => p.id === id) ?? null;
  },
  /** The text written from a task's proof. */
  draftOf(hostKey: string, id: string): ProofDraft | null {
    return duty.hosts.find((h) => h.hostKey === hostKey)?.result?.drafts?.find((d) => d.id === id) ?? null;
  },
  /** The summaries of a project, the last asked for first, and the hosts that have finished work of it. */
  summariesOf(project: string): Array<{ hostKey: string; drafts: ProofDraft[] }> {
    return duty.hosts.filter((h) => h.result?.drafts && (h.result.projects?.includes(project) || h.result.drafts.some((d) => d.kind === 'summary' && d.project === project)))
      .map((h) => ({ hostKey: h.hostKey, drafts: h.result!.drafts!.filter((d) => d.kind === 'summary' && d.project === project) }));
  },
  /** Times in ms; `to` is no longer part of it. The refusal, or null. */
  summarize: (hostKey: string, project: string, from: number, to: number) =>
    duty.act('proof:write', hostKey, { project, from: isoHere(from), to: isoHere(to) }),
  start(): () => void {
    const stop = duty.start();
    if (viewers++ === 0) off = on('proof:changed', () => { void duty.refreshChanged(); });
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
      stop();
      if (--viewers === 0) { off?.(); off = undefined; }
    };
  },
  acts: (hostKey: string, id: string): ProofActs => proofActs(tryRequest, hostKey, id, duty.refreshChanged),
  resetForTests: duty.resetForTests
};
