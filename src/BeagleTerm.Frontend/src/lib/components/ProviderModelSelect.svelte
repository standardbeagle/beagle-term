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
    isSameChoice,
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
    choices.find((c) => isSameChoice(c.value, value))?.name ?? current.model ?? value
  );

  async function openList() {
    if (disabled) return;
    open = true;
    query = '';
    await tick();
    highlighted = Math.max(0, flat.findIndex((c) => isSameChoice(c.value, value)));
    highlightedValue = flat[highlighted]?.value ?? null;
    inputEl?.focus();
  }

  function close() {
    open = false;
    query = '';
  }

  function choose(choice: Choice) {
    close();
    if (!isSameChoice(choice.value, value)) onselect(choice.value);
  }

  /**
   * True while the keyboard is driving the highlight.
   *
   * Scrolling moves rows UNDER a stationary mouse pointer, and every row that passes beneath it
   * fires mouseenter — so arrowing far enough to scroll had the hover handler snatch the
   * highlight back and drop it on whatever slid under the cursor. That is a second, independent
   * cause of the highlight jumping, on top of the re-derivation one handled below. Hover wins
   * again only once the mouse genuinely moves.
   */
  let keyboardNav = $state(false);

  async function move(delta: number) {
    if (flat.length === 0) return;
    keyboardNav = true;
    highlighted = (highlighted + delta + flat.length) % flat.length;
    // Record WHICH row, not just where it sat: the list is re-ranked as the query changes and
    // re-derived when the agent refreshes its options, and an index alone does not survive that.
    highlightedValue = flat[highlighted]?.value ?? null;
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

  /**
   * Keep the highlight on the row the user is actually on.
   *
   * This used to be `$effect(() => { void query; highlighted = 0 })` — reset to the top whenever
   * the effect ran. It was meant to fire only on a new query, but any re-run (the agent
   * refreshing its config options, the list being re-derived) snapped the highlight back to the
   * first row mid-keyboard-navigation, so arrowing down through a long list kept throwing the
   * user back to the top.
   *
   * Now the reset is tied to the query CHANGING, compared explicitly rather than inferred from
   * when an effect happens to run. Anything else re-anchors on the same item — by value, since
   * its index moves as the list is re-ranked — and failing that, clamps into range rather than
   * jumping.
   */
  let lastQuery = $state<string | null>(null);
  let highlightedValue = $state<string | null>(null);

  $effect(() => {
    const flatNow = flat;

    if (query !== lastQuery) {
      lastQuery = query;
      // A new query means a new best match, and that is what the user is aiming at.
      highlighted = 0;
      highlightedValue = flatNow[0]?.value ?? null;
      return;
    }

    if (flatNow.length === 0) return;

    const byValue = highlightedValue
      ? flatNow.findIndex((c) => isSameChoice(c.value, highlightedValue))
      : -1;

    if (byValue >= 0) highlighted = byValue;
    else highlighted = Math.min(highlighted, flatNow.length - 1);

    highlightedValue = flatNow[highlighted]?.value ?? null;
  });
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
    <!-- A real pointer movement hands control back to the mouse; scroll-induced mouseenter
         does not, because the pointer never moved. -->
    <div
      class="pms-list"
      bind:this={listEl}
      role="listbox"
      tabindex="-1"
      onmousemove={() => (keyboardNav = false)}
    >
      {#if flat.length === 0}
        <div class="pms-empty">No match</div>
      {/if}
      <!--
        Keyed by provider AND position, never by provider alone. `groupByProvider` returns
        CONSECUTIVE RUNS, and `filterChoices` sorts by rank — so as soon as the user types,
        one provider's matches can be split across several non-adjacent runs (best match from
        anthropic, best from openai, second-best from anthropic). Keying on the provider then
        produces duplicate keys, which corrupts Svelte's effect linked list and throws
        "Cannot read properties of undefined (reading 'prev')" — on the first keystroke in the
        filter box, and never before it, because the unfiltered list arrives already grouped.
      -->
      {#each grouped as group, groupIndex (group.provider + '#' + groupIndex)}
        {#if group.provider}
          <div class="pms-group">{group.provider}</div>
        {/if}
        {#each group.items as item (item.value)}
          {@const index = flat.indexOf(item)}
          <button
            type="button"
            class="pms-item"
            role="option"
            aria-selected={isSameChoice(item.value, value)}
            data-highlighted={index === highlighted}
            onmouseenter={() => { if (!keyboardNav) highlighted = index; }}
            onmousedown={(e) => { e.preventDefault(); choose(item); }}
          >
            <span class="pms-item-model">{item.name ?? split(item.value).model}</span>
            {#if isSameChoice(item.value, value)}<span class="pms-check">✓</span>{/if}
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
