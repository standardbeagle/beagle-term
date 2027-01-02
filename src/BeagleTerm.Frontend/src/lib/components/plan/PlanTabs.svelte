<script lang="ts" generics="T extends string">
  /** The tabs of a planning page: arrow keys, Home and End move and open at once; Tab goes on into the page. */
  import { tick } from 'svelte';

  interface Tab { id: T; name: string; /** What is there, in a few words. */ note?: string | null; /** What waits for the user there. */ need?: string | null }
  interface Props { label: string; tabs: ReadonlyArray<Tab>; value: T; onPick: (id: T) => void; /** The id of the element that the open tab fills. */ panel: string }
  let { label, tabs, value, onPick, panel }: Props = $props();

  let bar: HTMLElement;
  const open = () => bar?.querySelector<HTMLElement>('[aria-selected="true"]');
  // Of more tabs than a narrow page shows, the open one is in sight.
  $effect(() => { void value; open()?.scrollIntoView?.({ block: 'nearest', inline: 'nearest' }); });

  async function onKeydown(e: KeyboardEvent) {
    if (e.ctrlKey || e.altKey || e.metaKey || e.shiftKey) return;
    const at = tabs.findIndex((t) => t.id === value);
    const to = ({ ArrowRight: (at + 1) % tabs.length, ArrowLeft: (at - 1 + tabs.length) % tabs.length, Home: 0, End: tabs.length - 1 } as Record<string, number>)[e.key];
    if (to === undefined) return;
    e.preventDefault();
    onPick(tabs[to].id);
    await tick();
    open()?.focus();
  }
</script>

<!-- svelte-ignore a11y_interactive_supports_focus (its tabs take the keyboard) -->
<div class="tabs" role="tablist" aria-label={label} bind:this={bar} onkeydown={onKeydown}>
  {#each tabs as t (t.id)}
    <button type="button" role="tab" id="{panel}-{t.id}" aria-controls={panel} aria-selected={t.id === value} tabindex={t.id === value ? 0 : -1} data-tab={t.id} onclick={() => onPick(t.id)}>
      {t.name}{#if t.need}<span class="need">{t.need}</span>{/if}{#if t.note}<span class="note">{t.note}</span>{/if}
    </button>
  {/each}
</div>

<style>
  .tabs { flex: none; display: flex; gap: 2px; padding: 0 10px; border-bottom: 1px solid var(--border); overflow-x: auto; scrollbar-width: none; }
  .tabs:has(button:first-child .need) { scroll-padding-left: 11em; }
  button { flex: none; display: flex; align-items: center; gap: 7px; padding: 8px 10px 9px; border: 0; background: none; color: var(--text-muted); font: inherit; white-space: nowrap; cursor: pointer; }
  button:hover { color: var(--text-primary); background: var(--surface-hover); }
  button[aria-selected='true'] { color: var(--text-primary); font-weight: 650; box-shadow: inset 0 -2px 0 var(--accent); }
  .tabs button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: -3px; }
  span { font-size: 0.86em; font-weight: 400; }
  .need { padding: 0 7px; border: 1px solid var(--plan-need); border-radius: 9px; color: var(--tx-needs); font-weight: 650; }
  /* What waits for the user stays in sight while the tabs scroll. */
  button:first-child:has(.need) { position: sticky; left: -10px; z-index: 1; background: var(--surface-base); }
  @container plan (max-width: 700px) { .need + .note { display: none; } }
  :global([data-input-mode='touch']) button { min-width: 44px; min-height: 44px; }
</style>
