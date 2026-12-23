<script lang="ts">
  /**
   * A relative or shortened time ("5m ago"), with the whole of it (date, time and zone, in the reader's formats) on
   * hover, and in place on a tap where there is no hover. Inside a button the tap stays the button's.
   */
  import type { Snippet } from 'svelte';
  import { full, isMoment } from '$lib/utils/formats.svelte';

  let { at, children, class: cls = '' }: { at: number | string | null | undefined; children: Snippet; class?: string } = $props();

  const ms = $derived(typeof at === 'string' ? Date.parse(at) : at ?? NaN);
  const known = $derived(isMoment(ms));
  let shown = $state(false);

  function tap(e: MouseEvent) {
    if ((e as PointerEvent).pointerType !== 'touch') return;
    if ((e.currentTarget as HTMLElement).closest('button, a, [role="button"]')) return;
    shown = !shown;
  }
</script>

{#if known}<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions (a pointer without hover's way to the title) --><time class={cls} datetime={new Date(ms).toISOString()} title={full(ms)} onclick={tap}>{#if shown}{full(ms)}{:else}{@render children()}{/if}</time>{:else}{@render children()}{/if}
