<script lang="ts">
  /**
   * Combobox for agent settings whose values are two-stage `provider/model` identifiers.
   *
   * A plain <select> does not survive this shape. opencode reports every model the user's
   * credentials reach — dozens, across providers — as flat strings like
   * `zai-coding-plan/glm-4.7` or `kimi-for-coding/k3`. Rendered as one long list they are
   * unscannable, the provider prefix repeats on every row, and choosing means reading the whole
   * list because the interesting half sits to the right of the slash.
   *
   * So: filter on BOTH halves independently, group by provider, and let `provider/` narrow the way
   * a path does. Matching is subsequence-based, so "glm47" finds "glm-4.7" — the model half is what
   * people remember, and a plain prefix search is what makes that half hardest to reach.
   */
  import { tick } from 'svelte';
  import {
    splitProviderModel as split,
    filterChoices,
    groupByProvider,
    type ProviderModelChoice as Choice
  } from '$lib/utils/provider-model';

  interface Props {
    choices: Choice[];
    value: string;
    label: string;
    disabled?: boolean;
    onselect: (value: string) => void;
  }

  let { choices, value, label, disabled = false, onselect }: Props = $props();

  let open = $state(false);
  let query = $state('');
  let highlighted = $state(0);
  let inputEl = $state<HTMLInputElement | null>(null);
  let listEl = $state<HTMLDivElement | null>(null);

  // Blur closes on a delay so a click on a list item lands first. The timer must not outlive the
  // component — see .claude/rules/cleanup-on-destroy.md.
  let destroyed = false;
  let blurTimer: ReturnType<typeof setTimeout> | null = null;
  $effect(() => () => {
    destroyed = true;
    if (blurTimer !== null) clearTimeout(blurTimer);
  });

  function closeAfterBlur() {
    if (blurTimer !== null) clearTimeout(blurTimer);
    blurTimer = setTimeout(() => {
      if (destroyed) return;
      close();
    }, 120);
  }

  const filtered = $derived(filterChoices(choices, query));

  const grouped = $derived(groupByProvider(filtered));

  const flat = $derived(grouped.flatMap((g) => g.items));
  const current = $derived(split(value));
  const currentLabel = $derived(
    choices.find((c) => c.value === value)?.name ?? current.model ?? value
  );

  async function openList() {
    if (disabled) return;
    open = true;
    query = '';
    await tick();
    highlighted = Math.max(0, flat.findIndex((c) => c.value === value));
    inputEl?.focus();
  }

  function close() {
    open = false;
    query = '';
  }

  function choose(choice: Choice) {
    close();
    if (choice.value !== value) onselect(choice.value);
  }

  async function move(delta: number) {
    if (flat.length === 0) return;
    highlighted = (highlighted + delta + flat.length) % flat.length;
    await tick();
    listEl?.querySelector('[data-highlighted="true"]')?.scrollIntoView({ block: 'nearest' });
  }

  function onKeydown(e: KeyboardEvent) {
    switch (e.key) {
      case 'ArrowDown': e.preventDefault(); move(1); break;
      case 'ArrowUp': e.preventDefault(); move(-1); break;
      case 'Enter':
        e.preventDefault();
        if (flat[highlighted]) choose(flat[highlighted]);
        break;
      case 'Escape':
        e.preventDefault();
        // Stop propagation: Escape also aborts the agent's turn, and closing a picker must not.
        e.stopPropagation();
        close();
        break;
      case 'Tab':
        // Completes to the highlighted provider, mirroring shell path completion.
        if (flat[highlighted] && !query.includes('/')) {
          const { provider } = split(flat[highlighted].value);
          if (provider) {
            e.preventDefault();
            query = provider + '/';
          }
        }
        break;
    }
  }

  // Reset the highlight whenever the query changes, so Enter never picks a stale row.
  $effect(() => { void query; highlighted = 0; });
</script>

<div class="pms" class:open>
  <span class="pms-label">{label}</span>

  {#if open}
    <input
      bind:this={inputEl}
      class="pms-input"
      type="text"
      bind:value={query}
      placeholder={current.provider ? current.provider + '/…' : 'Type to filter…'}
      onkeydown={onKeydown}
      onblur={closeAfterBlur}
      aria-label={'Filter ' + label}
    />
  {:else}
    <button type="button" class="pms-trigger" {disabled} onclick={openList} title={value}>
      {#if current.provider}<span class="pms-provider">{current.provider}/</span>{/if}
      <span class="pms-model">{currentLabel}</span>
    </button>
  {/if}

  {#if open}
    <div class="pms-list" bind:this={listEl} role="listbox">
      {#if flat.length === 0}
        <div class="pms-empty">No match</div>
      {/if}
      {#each grouped as group (group.provider)}
        {#if group.provider}
          <div class="pms-group">{group.provider}</div>
        {/if}
        {#each group.items as item (item.value)}
          {@const index = flat.indexOf(item)}
          <button
            type="button"
            class="pms-item"
            role="option"
            aria-selected={item.value === value}
            data-highlighted={index === highlighted}
            onmouseenter={() => (highlighted = index)}
            onmousedown={(e) => { e.preventDefault(); choose(item); }}
          >
            <span class="pms-item-model">{item.name ?? split(item.value).model}</span>
            {#if item.value === value}<span class="pms-check">✓</span>{/if}
          </button>
        {/each}
      {/each}
    </div>
  {/if}
</div>

<style>
  .pms { position: relative; display: inline-flex; align-items: center; gap: 0.35rem; }
  .pms-label { font-size: 0.7rem; opacity: 0.7; text-transform: uppercase; letter-spacing: 0.03em; }

  .pms-trigger, .pms-input {
    font: inherit;
    font-size: 0.78rem;
    background: var(--surface-2, #1e1e1e);
    color: var(--text, #ddd);
    border: 1px solid var(--border, #3a3a3a);
    border-radius: 4px;
    padding: 0.15rem 0.4rem;
    max-width: 22ch;
  }
  .pms-trigger {
    cursor: pointer;
    text-align: left;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .pms-trigger:disabled { opacity: 0.5; cursor: default; }
  .pms-input { width: 22ch; outline: none; border-color: var(--accent, #4a9eff); }

  /* The provider is context, the model is the answer — weight them accordingly. */
  .pms-provider { opacity: 0.55; }
  .pms-model { font-weight: 500; }

  .pms-list {
    position: absolute;
    top: 100%;
    right: 0;
    z-index: 40;
    min-width: 26ch;
    max-height: 18rem;
    overflow-y: auto;
    background: var(--surface-1, #181818);
    border: 1px solid var(--border, #3a3a3a);
    border-radius: 6px;
    box-shadow: 0 8px 24px rgb(0 0 0 / 0.45);
    padding: 0.2rem;
  }
  .pms-group {
    font-size: 0.65rem;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    opacity: 0.5;
    padding: 0.35rem 0.5rem 0.15rem;
    position: sticky;
    top: 0;
    background: var(--surface-1, #181818);
  }
  .pms-item {
    display: flex;
    justify-content: space-between;
    gap: 0.5rem;
    width: 100%;
    font: inherit;
    font-size: 0.78rem;
    text-align: left;
    background: none;
    border: 0;
    color: var(--text, #ddd);
    padding: 0.25rem 0.5rem;
    border-radius: 4px;
    cursor: pointer;
  }
  .pms-item[data-highlighted='true'] { background: var(--accent-dim, #2a3f5f); }
  .pms-check { opacity: 0.8; }
  .pms-empty { padding: 0.5rem; font-size: 0.78rem; opacity: 0.6; }
</style>
