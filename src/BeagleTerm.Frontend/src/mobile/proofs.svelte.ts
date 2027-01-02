/** What finished work shows for itself, on the phone: listed while something on screen shows it. */
import type { Proof, ProofDraft, ProofHost } from '$lib/types/proof';
import { proofActs, type ProofActs } from '$lib/utils/proof';
import type { MobileTransport } from './transport';

export type MobileProofs = ReturnType<typeof createProofs>;

export function createProofs(transport: Pick<MobileTransport, 'request' | 'on' | 'onLink'>) {
  let hosts = $state.raw<ProofHost[]>([]);
  let error = $state<string | null>(null);
  let holders = 0;
  let release: Array<() => void> = [];
  let asked = 0;

  async function refresh(): Promise<void> {
    const ask = ++asked;
    const outcome = await transport.request<{ hosts?: ProofHost[] }>('proof:list', {}, { timeoutMs: 20_000 });
    // A later ask has the newer state.
    if (ask !== asked) return;
    if (outcome.ok && Array.isArray(outcome.value?.hosts)) hosts = outcome.value.hosts;
    error = outcome.ok ? null : outcome.error.message;
  }

  return {
    get error() { return error; },
    of: (hostKey: string, id: string): Proof | null => hosts.find((h) => h.hostKey === hostKey)?.result?.proofs.find((p) => p.id === id) ?? null,
    draftOf: (hostKey: string, id: string): ProofDraft | null => hosts.find((h) => h.hostKey === hostKey)?.result?.drafts?.find((d) => d.id === id) ?? null,
    forProject: (hostKey: string, project: string): Proof[] =>
      (hosts.find((h) => h.hostKey === hostKey)?.result?.proofs ?? []).filter((p) => p.project === project && p.stage !== 'open'),
    /** Listed, and kept up to date, until the returned function is called. */
    hold(): () => void {
      if (holders++ === 0) {
        void refresh();
        release = [transport.on('proof:changed', () => { void refresh(); }), transport.onLink((_status, reconnected) => { if (reconnected) void refresh(); })];
      }
      let held = true;
      return () => {
        if (!held) return;
        held = false;
        if (--holders === 0) { for (const off of release) off(); release = []; }
      };
    },
    acts: (hostKey: string, id: string): ProofActs => proofActs((type, payload, options) => transport.request(type, payload, options), hostKey, id, refresh)
  };
}
