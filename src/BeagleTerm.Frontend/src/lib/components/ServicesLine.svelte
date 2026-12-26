<script lang="ts">
  /**
   * The services of every connected host as one quiet line at the bottom of the dock, or in the status bar while there
   * is no dock: `Background · 14 running`. It opens their list. Programs meant to stay on are no work in progress: no ring, no motion and no clock here. One that
   * waits for the user, or keeps crashing, is under Needs you like anything else; the line does not repeat it.
   */
  import { services } from '$lib/stores/services.svelte';
  import { runningCount, servicesLine } from '$lib/utils/services';
  import ServicesPanel from './ServicesPanel.svelte';

  interface Props {
    /** The dock is an icon or a strip wide: only the count is drawn. */
    tight?: boolean;
    /** In the status bar. */
    bar?: boolean;
    /** The dock's box: the list stands beside it. */
    dock?: () => DOMRect | undefined;
  }

  let { tight = false, bar = false, dock = () => undefined }: Props = $props();

  let open = $state(false);
  let button = $state<HTMLButtonElement | undefined>(undefined);
  $effect(() => services.start());

  const line = $derived(servicesLine(services.list));

  function close() {
    open = false;
    button?.focus({ preventScroll: true });
  }
</script>

{#if services.list.length > 0}
  <button type="button" class={bar ? 'status-btn' : 'services-line'} class:tight bind:this={button} data-testid="services-line"
    aria-haspopup="dialog" aria-expanded={open} aria-label={line} title={tight ? line : undefined}
    onclick={() => { open = !open; if (open) void services.refresh(); }}>{tight ? runningCount(services.list) : line}</button>
{/if}
<!-- Apart from the line: a list whose last host has just gone says so, and does not come back by itself. -->
{#if open}<ServicesPanel {dock} onClose={close} onShown={() => (open = false)} />{/if}

<style>
  /* As wide as the columns over it, never wider: it must not hold the dock open. */
  .services-line {
    flex: none;
    position: sticky;
    left: 0;
    width: 0;
    min-width: 100%;
    box-sizing: border-box;
    min-height: 28px;
    padding: 4px 8px;
    border: none;
    border-top: 1px solid var(--border-color);
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-size: var(--fs-meta);
    text-align: left;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    cursor: pointer;
  }

  .services-line.tight { padding: 4px 0; text-align: center; }
  .services-line:hover { background: var(--bg-hover, var(--bg-tertiary)); color: var(--text-primary); }
  .services-line:focus-visible { outline: 2px solid var(--accent, #4a9eff); outline-offset: -2px; }
</style>
