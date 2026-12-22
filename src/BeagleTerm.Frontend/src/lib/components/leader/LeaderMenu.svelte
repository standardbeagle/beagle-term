<script lang="ts">
  /**
   * The leader's menu, which-key style: one level of the command tree, easiest key first
   * (docs/features/leader-key.md). It takes no focus: the keys are read at the window, and a click
   * on an entry is the same act as its key.
   */
  import { flushSync, onMount } from 'svelte';
  import { leaderStore } from '$lib/stores/leader.svelte';
  import type { LeaderOutcome } from '$lib/leader/machine';

  interface Props {
    /** Runs what a clicked entry chose. */
    onRun: (id: string) => void;
  }

  let { onRun }: Props = $props();

  let panel: HTMLElement | undefined = $state();

  const level = $derived(leaderStore.level);
  // Commands, then groups; each easiest key first.
  const lists = $derived([
    level.entries.filter((e) => e.kind === 'leaf'),
    level.entries.filter((e) => e.kind === 'group')
  ].filter((l) => l.length > 0));
  const inGroup = $derived(leaderStore.state.path.length > 0);
  /** The key that opened the group, so the header reads as the sequence typed so far. */
  const groupKey = $derived(
    leaderStore.layout.root.entries.find((e) => e.kind === 'group' && e.group.id === leaderStore.state.path[0])?.code);
  /** The single key at the top level that also runs a command. */
  const shortcuts = $derived(new Map(leaderStore.layout.root.entries.flatMap((e) =>
    e.kind === 'leaf' ? [[e.leaf.id, leaderStore.keyLabel(e.code)] as const] : [])));
  /** A few of the commands only that group has, so it need not be opened to know what is in it. */
  const preview = (group: typeof leaderStore.level) => {
    const own = group.entries.flatMap((e) =>
      (e.kind === 'leaf' && !shortcuts.has(e.leaf.id) ? [e.leaf.label.replace('…', '').toLowerCase()] : []));
    return own.slice(0, 2).join(' · ') + (own.length > 2 ? ` +${own.length - 2}` : '');
  };
  const arrows = $derived(level.fixed.filter((f) => f.key.startsWith('Arrow')));
  const digits = $derived(level.fixed.filter((f) => /^[1-9]$/.test(f.key)));
  const others = $derived(level.fixed.filter((f) => !f.key.startsWith('Arrow') && !/^[1-9]$/.test(f.key)));

  function pick(code: string): void {
    const outcome: LeaderOutcome = leaderStore.pick(code);
    flushSync();
    if (outcome.kind === 'run') onRun(outcome.id);
  }

  onMount(() => {
    const outside = (event: PointerEvent) => {
      if (panel && !panel.contains(event.target as Node)) leaderStore.close();
    };
    window.addEventListener('pointerdown', outside, { capture: true });
    return () => window.removeEventListener('pointerdown', outside, { capture: true });
  });
</script>

<!-- A click must not move the keyboard off what the user was typing into. -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="leader-menu"
  role="dialog"
  aria-label="Commands"
  tabindex="-1"
  data-testid="leader-menu"
  bind:this={panel}
  onmousedown={(e) => e.preventDefault()}
>
  <header>
    <span class="crumbs" data-testid="leader-crumbs">
      <kbd>{leaderStore.label}</kbd>
      {#if inGroup && groupKey}
        <span aria-hidden="true">›</span><kbd>{leaderStore.keyLabel(groupKey)}</kbd><span class="crumb">+{level.label}</span>
      {/if}
    </span>
    <span class="missed" role="status" data-testid="leader-missed">
      {#if leaderStore.state.missed}Nothing on {leaderStore.state.missed}{:else if !inGroup}<span class="how">Press a key to run a command or open a +group</span>{/if}
    </span>
    <button type="button" class="close" data-panel-close aria-label="Close the command menu" title="Close (Esc)"
      onclick={() => leaderStore.close()}>×</button>
  </header>

  {#each lists as entries, i (i)}
    {@const groups = entries[0].kind === 'group'}
    {#if !inGroup}<h3>{groups ? 'Groups' : 'One key'}</h3>{/if}
    <ul class:groups aria-label={groups ? 'Groups' : 'Commands'}>
      {#each entries as entry (entry.code)}
        <li>
          <button type="button" class:group={entry.kind === 'group'}
            class:asks={entry.kind === 'leaf' && entry.leaf.confirm}
            data-testid="leader-entry" data-id={entry.kind === 'group' ? `+${entry.group.id}` : entry.leaf.id}
            data-key={entry.code}
            title={entry.kind === 'leaf' ? entry.leaf.detail : `${entry.group.entries.length} commands`}
            onclick={() => pick(entry.code)}>
            <kbd>{leaderStore.keyLabel(entry.code)}</kbd>
            <span class="label">
              {entry.kind === 'group' ? `+${entry.group.label}` : entry.leaf.label}
              {#if entry.kind === 'group'}<small>{preview(entry.group)}</small>{/if}
              {#if entry.kind === 'leaf' && entry.leaf.confirm}<small>asks first</small>
              {:else if entry.kind === 'leaf' && inGroup && shortcuts.has(entry.leaf.id)}<small>or {leaderStore.label} {shortcuts.get(entry.leaf.id)}</small>{/if}
            </span>
          </button>
        </li>
      {/each}
    </ul>
  {/each}

  <footer>
    {#if inGroup}<span><kbd>Backspace</kbd> back</span>{/if}
    <span><kbd>Esc</kbd> cancel</span>
    {#each others as fixed (fixed.key)}<span><kbd>{fixed.glyph}</kbd> {fixed.label.toLowerCase()}</span>{/each}
    {#if arrows.length}<span><kbd>← ↓ ↑ →</kbd> focus a pane</span>{/if}
    {#if digits.length}<span><kbd>1</kbd>–<kbd>9</kbd> desktop by number</span>{/if}
  </footer>
</div>

<style>
  .leader-menu {
    position: fixed;
    left: 50%;
    bottom: 72px;
    transform: translateX(-50%);
    /* Over the toasts: the menu is what the user is reading. */
    z-index: 10001;
    width: min(760px, calc(100vw - 24px));
    max-height: calc(100vh - 96px);
    overflow-y: auto;
    box-sizing: border-box;
    border: 1px solid var(--border-strong);
    border-radius: 8px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    box-shadow: 0 8px 32px var(--scrim-overlay);
    font-family: var(--font-ui);
    font-size: 13px;
  }

  header {
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 8px 8px 8px 14px;
    border-bottom: 1px solid var(--border);
  }

  .crumbs {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .crumb {
    font-weight: 600;
  }

  .missed {
    flex: 1;
    color: var(--intent-warning);
  }

  .how {
    color: var(--text-muted);
    font-size: 12px;
  }

  h3 {
    margin: 0;
    padding: 6px 14px 0;
    color: var(--text-muted);
    font-size: 11px;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  .close {
    border: none;
    background: none;
    color: var(--text-muted);
    font-size: 18px;
    line-height: 1;
    padding: 2px 8px;
    cursor: pointer;
    border-radius: 4px;
  }

  .close:hover {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  ul {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(176px, 1fr));
    gap: 2px 8px;
    list-style: none;
    margin: 0;
    padding: 8px;
  }

  ul + h3 {
    border-top: 1px solid var(--border);
    padding-top: 8px;
  }

  li button {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    width: 100%;
    padding: 5px 6px;
    border: none;
    border-radius: 4px;
    background: none;
    color: inherit;
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  li button:hover {
    background: var(--surface-hover);
  }

  .label {
    min-width: 0;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  small {
    display: block;
    color: var(--text-muted);
    font-size: 12px;
    font-weight: 400;
    white-space: normal;
    display: -webkit-box;
    -webkit-box-orient: vertical;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    overflow: hidden;
  }

  .asks .label {
    color: var(--intent-error);
  }

  .group .label {
    font-weight: 600;
    color: var(--accent);
  }

  kbd {
    display: inline-block;
    min-width: 20px;
    box-sizing: border-box;
    padding: 1px 5px;
    border: 1px solid var(--text-subtle);
    border-radius: 4px;
    background: var(--surface-base);
    font-family: var(--font-mono);
    font-size: 13px;
    font-weight: 600;
    text-align: center;
  }

  footer {
    display: flex;
    flex-wrap: wrap;
    gap: 4px 16px;
    padding: 8px 14px;
    border-top: 1px solid var(--border);
    color: var(--text-muted);
    font-size: 12px;
  }
</style>
