<script lang="ts">
  /**
   * Where something the user gave for a computer that is away stands: one line, and Take back while no courier ever had it.
   * The words and the rule are `given-list.svelte.ts`'s; the same line is shown in the window and on the phone.
   */
  import { hostLabelOf } from '$lib/utils/host-name';
  import { canTakeBack, givenWord, type GivenItem, type GivenList } from '$lib/stores/given-list.svelte';

  interface Props {
    item: GivenItem;
    /** The computer's connection key, where the page knows it. */
    hostKey?: string | null;
    list: Pick<GivenList, 'takeBack'>;
  }

  let { item, hostKey = null, list }: Props = $props();

  let asking = $state(false);
  let error = $state<string | null>(null);

  async function takeBack() {
    asking = true;
    error = await list.takeBack(item);
    asking = false;
  }
</script>

<p class="given" role="status" data-testid="given-note" data-state={item.state}>
  <span>{givenWord(item, hostLabelOf(hostKey ?? item.host))}</span>
  {#if canTakeBack(item)}
    <button type="button" data-testid="given-take-back" disabled={asking} onclick={() => void takeBack()}>Take back</button>
  {/if}
</p>
{#if error}<p class="error" role="alert" data-testid="given-error">{error}.</p>{/if}

<style>
  .given {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px 8px;
    margin: 0;
    color: var(--text-muted);
  }
  button {
    padding: 0 2px;
    border: none;
    background: transparent;
    color: var(--accent-blue, var(--text-primary));
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
  }
  button:disabled {
    opacity: 0.5;
    cursor: default;
  }
  @media (pointer: coarse) {
    button {
      min-height: 44px;
      padding: 0 8px;
    }
  }
  .error {
    margin: 0;
    color: var(--intent-error);
  }
</style>
