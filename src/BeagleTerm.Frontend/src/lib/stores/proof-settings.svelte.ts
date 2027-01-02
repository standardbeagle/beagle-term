/** What each connected host asks of finished work, and how much of it it keeps (`proof:settings`, docs/features/proof.md). */
import { createHostDutyStore } from './host-duty.svelte';
import type { ProofSettings, ProofWishes } from '$lib/types/proof';

export interface ProofSettingsHost {
  hostKey: string;
  label: string;
  result?: ProofSettings | null;
  error?: string | null;
  unsupported?: boolean;
}

/** One request changes the names or a project, not both: each is a list of the host's file. */
export type ProofSettingsChange = { wishes?: ProofWishes; taskMb?: number; hostGb?: number; oldVideos?: string; writer?: string; reviewer?: string }
  & ({ privateNames?: string[]; project?: never } | { project?: { key: string; wishes: ProofWishes }; privateNames?: never });

const duty = createHostDutyStore<ProofSettingsHost>('proof:settings');

export const proofSettings = {
  get hosts() { return duty.hosts; },
  start: duty.start,
  /** The refusal, or null. */
  set: (hostKey: string, change: ProofSettingsChange) => duty.act('proof:set', hostKey, change),
  resetForTests: duty.resetForTests
};
