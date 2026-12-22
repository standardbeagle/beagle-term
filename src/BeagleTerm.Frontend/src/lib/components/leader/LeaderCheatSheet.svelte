<script lang="ts">
  /**
   * Every key of the leader tree on one sheet, drawn from the same layout as the menu, so it shows
   * the user's own keys. Print leaves only the sheet on the page.
   */
  import { onMount } from 'svelte';
  import { leaderStore } from '$lib/stores/leader.svelte';
  import { sheetSections } from '$lib/leader/sheet';

  const sections = $derived(sheetSections(leaderStore.layout, (code) => leaderStore.keyLabel(code)));

  /** On the body, so printing can hide everything else. */
  function onBody(node: HTMLElement) {
    document.body.appendChild(node);
    return { destroy: () => node.remove() };
  }

  let dialog: HTMLElement | undefined = $state();

  onMount(() => {
    const before = document.activeElement as HTMLElement | null;
    dialog?.focus();
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return;
      event.preventDefault();
      event.stopPropagation();
      leaderStore.closeCheatSheet();
    };
    window.addEventListener('keydown', onKey, { capture: true });
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      if (before?.isConnected) before.focus();
    };
  });
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="leader-sheet-scrim" use:onBody onclick={(e) => { if (e.target === e.currentTarget) leaderStore.closeCheatSheet(); }}>
  <div class="leader-sheet" role="dialog" aria-modal="true" aria-labelledby="leader-sheet-title" tabindex="-1"
    data-testid="leader-cheatsheet" bind:this={dialog}>
    <header>
      <div>
        <h2 id="leader-sheet-title">BeagleTerm keys</h2>
        <p>Press <kbd>{leaderStore.label}</kbd>, then each key in order. Pause to see the menu. <kbd>Backspace</kbd> goes up, <kbd>Esc</kbd> cancels.</p>
      </div>
      <button type="button" class="print" onclick={() => window.print()}>Print</button>
      <button type="button" class="close" data-panel-close aria-label="Close the key sheet" title="Close (Esc)"
        onclick={() => leaderStore.closeCheatSheet()}>×</button>
    </header>

    {#if leaderStore.problems.length > 0}
      <ul class="problems" data-testid="leader-problems">
        {#each leaderStore.problems as problem (problem)}<li>{problem}</li>{/each}
      </ul>
    {/if}

    <div class="columns">
      {#each sections as section (section.title)}
        <section>
          <h3>{section.title}</h3>
          <dl>
            {#each section.rows as row (row.keys)}
              <div>
                <dt>{#each row.keys.split(' ') as k, i (i)}<kbd>{k}</kbd>{/each}</dt>
                <dd class:asks={row.asks}>{row.label}{#if row.asks}<span class="also warn">asks first</span>{/if}{#if row.also}<span class="also">or {leaderStore.label} <kbd>{row.also}</kbd></span>{/if}</dd>
              </div>
            {/each}
          </dl>
        </section>
      {/each}
    </div>
  </div>
</div>

<style>
  .leader-sheet-scrim {
    position: fixed;
    inset: 0;
    z-index: 1100;
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 16px;
    background: var(--scrim-overlay);
    font-family: var(--font-ui);
  }

  .leader-sheet {
    width: min(1160px, 100%);
    max-height: 100%;
    overflow-y: auto;
    border: 1px solid var(--border);
    border-radius: 8px;
    background: var(--surface-raised);
    color: var(--text-primary);
    padding: 20px 24px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  header {
    display: flex;
    align-items: flex-start;
    gap: 12px;
    margin-bottom: 12px;
  }

  header div {
    flex: 1;
  }

  h2 {
    margin: 0 0 4px;
    font-size: 18px;
  }

  p {
    margin: 0;
    color: var(--text-muted);
    font-size: 13px;
  }

  button {
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    background: var(--surface-overlay);
    color: inherit;
    font: inherit;
    font-size: 13px;
    padding: 4px 12px;
    cursor: pointer;
  }

  .close {
    border: none;
    background: none;
    font-size: 20px;
    line-height: 1;
    padding: 2px 6px;
  }

  .problems {
    color: var(--intent-warning);
    font-size: 13px;
  }

  .columns {
    columns: 4 230px;
    column-gap: 24px;
  }

  section {
    break-inside: avoid;
    margin-bottom: 14px;
  }

  h3 {
    margin: 0 0 4px;
    padding-bottom: 3px;
    border-bottom: 1px solid var(--border);
    font-size: 13px;
    white-space: pre;
  }

  dl {
    margin: 0;
  }

  dl div {
    display: flex;
    gap: 10px;
    padding: 1px 0;
    font-size: 13px;
  }

  dt {
    min-width: 52px;
    display: flex;
    gap: 3px;
    align-items: flex-start;
  }

  .asks {
    color: var(--intent-error);
  }

  .also {
    margin-left: 8px;
    color: var(--text-muted);
    font-size: 11px;
  }

  .warn {
    border: 1px solid currentColor;
    border-radius: 3px;
    padding: 0 4px;
    font-weight: 600;
  }

  .leader-sheet:focus {
    outline: none;
  }

  dd {
    margin: 0;
  }

  kbd {
    font-family: var(--font-mono);
    font-size: 12px;
    font-weight: 600;
    min-width: 20px;
    box-sizing: border-box;
    text-align: center;
    display: inline-block;
    padding: 0 5px;
    border: 1px solid var(--text-subtle);
    border-radius: 4px;
    white-space: nowrap;
  }

  @page {
    size: landscape;
    margin: 12mm;
  }

  @media print {
    :global(body:has(.leader-sheet) > :not(.leader-sheet-scrim)) {
      display: none !important;
    }

    :global(body:has(.leader-sheet)),
    :global(html:has(.leader-sheet)) {
      height: auto !important;
      overflow: visible !important;
      background: white !important;
    }

    .leader-sheet-scrim {
      position: static;
      display: block;
      padding: 0;
      background: white;
    }

    .leader-sheet {
      max-height: none;
      overflow: visible;
      width: 100%;
      border: none;
      box-shadow: none;
      padding: 8px;
      background: white;
      color: black;
    }

    .leader-sheet .also,
    .leader-sheet .asks,
    .leader-sheet kbd {
      color: black;
      border-color: #444;
    }

    .columns {
      columns: 4;
    }

    .leader-sheet p,
    .leader-sheet .problems {
      color: black;
    }

    button {
      display: none;
    }
  }
</style>
