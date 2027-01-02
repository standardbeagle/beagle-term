<script lang="ts">
  /** What finished work shows for itself, on the phone: one task's (`itemId`), or all of a project's. */
  import ProofView from '$lib/components/proof/ProofView.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { START_AGENTS_SCOPE } from '../project-agents.svelte';
  import { openOnPhone } from '../open-link';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';

  interface Props { store: MobileInboxStore; hostKey: string; itemId?: string; project?: string }
  let { store, hostKey, itemId, project }: Props = $props();

  $effect(() => store.proofs.hold());
  let scopes = $state<string[]>([]);
  $effect(() => { void store.deviceScopes().then((s) => { scopes = [...s]; }); });
  const one = $derived(itemId ? store.proofs.of(hostKey, itemId) : null);
  const list = $derived(one ? [one] : project ? store.proofs.forProject(hostKey, project) : []);
</script>

{#if project && list.length}<h3>Finished work</h3>{/if}
{#each list as proof (proof.id)}
  <div data-testid="mobile-proof">
    {#if project}<p>{proof.title}</p>{/if}
    <ProofView {proof} draft={store.proofs.draftOf(hostKey, proof.id)} acts={store.proofs.acts(hostKey, proof.id)} mayAnswer={scopes.includes('respond')}
      maySendBack={scopes.includes(START_AGENTS_SCOPE)} wholeScreen openLink={openOnPhone(hostLabelOf(hostKey))} />
  </div>
{/each}

<style>
  h3 { font-size: 15px; font-weight: 650; margin: 16px 4px 0; }
  p { margin: 8px 0 0; font-weight: 650; overflow-wrap: anywhere; }
</style>
