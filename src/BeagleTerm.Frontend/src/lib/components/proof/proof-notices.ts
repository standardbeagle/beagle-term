/** Registers the proof of a finished task under the notice about it, in the one post card. */
import { registerPostExtra } from '$lib/utils/post-extras';
import { PROOF_NOTICE } from '$lib/utils/proof';
import ProofNotice from './ProofNotice.svelte';

export const registerProofNotices = (): (() => void) =>
  registerPostExtra('proof', { matches: (post) => post.category === PROOF_NOTICE && !!post.itemId, component: ProofNotice });
