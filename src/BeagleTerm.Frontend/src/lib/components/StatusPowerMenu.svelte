<script lang="ts">
  /**
   * The status bar's power control: a labelled button ("Exit…") that opens a menu saying what each
   * way of leaving does. Nothing acts from the button itself. The one that ends work (Close all)
   * asks first. It used to be a bare ⏻ glyph with a two-item menu, easy to miss and unnamed.
   *
   * The acts are the host's (App: `app:exit`, `app:closeAll`, a reload); this owns only the menu.
   */
  import { POWER_ACTIONS, type PowerActionId } from '$lib/utils/power-actions';

  interface Props {
    /** Runs one act. A destructive one is only called after its confirmation was accepted. */
    onAction: (id: PowerActionId) => void;
    /** Asks before a destructive act; window.confirm by default. */
    confirmAction?: (question: string) => boolean;
  }

  let { onAction, confirmAction = (q) => confirm(q) }: Props = $props();

  let open = $state(false);
  let wrapEl = $state<HTMLElement | undefined>(undefined);

  function choose(id: PowerActionId) {
    open = false;
    const action = POWER_ACTIONS.find((a) => a.id === id);
    if (action?.confirm && !confirmAction(action.confirm)) return;
    onAction(id);
  }

  function onKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape' && open) {
      e.stopPropagation();
      open = false;
      (wrapEl?.querySelector('.power-btn') as HTMLElement | null)?.focus();
    }
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<span
  class="power-wrap"
  bind:this={wrapEl}
  onkeydown={onKeydown}
  onfocusout={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) open = false; }}
>
  <button
    type="button"
    class="status-btn power-btn"
    data-testid="status-power"
    class:active={open}
    onclick={() => { open = !open; }}
    title="Exit…: reload, exit, or close everything"
    aria-label="Exit…: reload, exit, or close everything"
    aria-haspopup="menu"
    aria-expanded={open}
  >
    <span class="status-glyph" aria-hidden="true">&#x23FB;</span><span class="status-label" aria-hidden="true">Exit…</span>
  </button>
  {#if open}
    <div class="power-menu" role="menu" data-testid="power-menu" aria-label="Exit">
      {#each POWER_ACTIONS as action (action.id)}
        <button type="button" role="menuitem" data-testid={action.testId} class:destructive={!!action.confirm}
          onclick={() => choose(action.id)}>
          {action.label}{action.confirm ? '…' : ''} <small>{action.description}</small>
        </button>
      {/each}
    </div>
  {/if}
</span>

<style>
  .power-wrap { position: relative; display: inline-block; margin-left: 4px; }
  .power-menu {
    position: absolute;
    right: 0;
    bottom: calc(100% + 6px);
    z-index: 50;
    min-width: 260px;
    display: flex;
    flex-direction: column;
    background: var(--bg-secondary, #252526);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 4px 16px rgba(0, 0, 0, 0.4);
    padding: 4px;
  }
  .power-menu button {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 1px;
    padding: 6px 10px;
    background: transparent;
    border: none;
    border-radius: 3px;
    color: var(--fg-primary, inherit);
    font-size: 0.9em;
    cursor: pointer;
    text-align: left;
  }
  .power-menu button.destructive { color: var(--accent-red, #e06c75); }
  .power-menu button:hover,
  .power-menu button:focus-visible { background: var(--bg-hover, rgba(255, 255, 255, 0.08)); outline: none; }
  .power-menu small { color: var(--fg-muted); font-size: 0.8em; }
</style>
