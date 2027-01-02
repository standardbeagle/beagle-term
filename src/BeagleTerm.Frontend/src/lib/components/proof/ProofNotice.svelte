<script lang="ts">
  /** The proof itself in the notice about it: played, read and answered there (registered by `proof-notices.ts`). */
  import type { Post } from '$lib/stores/post-model';
  import { proofStore } from '$lib/stores/proof.svelte';
  import ProofView from './ProofView.svelte';

  let { post }: { post: Post } = $props();
  $effect(() => proofStore.start());
  const proof = $derived(post.itemId ? proofStore.of(post.hostKey, post.itemId) : null);
  const acts = $derived(post.itemId ? proofStore.acts(post.hostKey, post.itemId) : null);
</script>

{#if proof && acts}<ProofView {proof} {acts} draft={proofStore.draftOf(post.hostKey, proof.id)} mayWrite />{/if}
