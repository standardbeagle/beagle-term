<script lang="ts">
  /**
   * The one mark for something waiting on a terminal, in every view: an icon that says what it is and how many —
   * questions for the user, messages the agent has not read. Drawn only while there are any. Pressing it opens them.
   *
   * It sits at the end of a line that is already there (a title row, an icon's corner), so nothing moves when it comes
   * or goes. Colour is never the only sign: the icon's shape is the kind, the words are the tooltip and the name.
   *
   * `inert` is for a host that is one interactive element with no focusable descendants (a rail treeitem, §5.3; a phone
   * card): a span, hidden from the accessibility tree. The host says the words in its own name and offers the same act
   * from the keyboard (the row's menu).
   */
  import MarkIcon, { type MarkKind } from './MarkIcon.svelte';
  import { badgeCount } from '$lib/utils/dock-tile';

  interface Props {
    kind: Extract<MarkKind, 'question' | 'message'>;
    count: number;
    /** The words: "3 unread messages". */
    label: string;
    onopen: (from: HTMLElement) => void;
    inert?: boolean;
    /** `small`: inside a text line. `touch`: a phone's. */
    size?: 'small' | 'normal' | 'touch';
    testid?: string;
    /** Its place in a host's roving tab stop; a plain button otherwise. */
    tabindex?: number;
    /** No native tooltip: the host shows the words itself (a hover card). */
    quiet?: boolean;
    /** More facts for whoever looks at it from outside. */
    data?: Record<`data-${string}`, string | undefined>;
  }

  let { kind, count, label, onopen, inert = false, size = 'normal', testid, quiet = false, tabindex, data }: Props = $props();

  function open(e: Event) {
    e.stopPropagation();
    e.preventDefault();
    onopen(e.currentTarget as HTMLElement);
  }
  const stop = (e: Event) => e.stopPropagation();
</script>

{#snippet face()}<MarkIcon {kind} size={size === 'touch' ? 15 : size === 'small' ? 11 : 12} /><span class="n">{badgeCount(count)}</span>{/snippet}

{#if count > 0}
  {#if inert}
    <!-- svelte-ignore a11y_no_static_element_interactions, a11y_click_events_have_key_events (inert: the host owns the keys and offers this act) -->
    <span class="count-mark" data-kind={kind} data-size={size} data-count={count} data-testid={testid ?? `${kind}-mark`}
      title={quiet ? undefined : label} {...data} aria-hidden="true" onclick={open} onpointerdown={stop} ondblclick={stop}>{@render face()}</span>
  {:else}
    <button type="button" class="count-mark" data-kind={kind} data-size={size} data-count={count} data-testid={testid ?? `${kind}-mark`}
      title={quiet ? undefined : label} {...data} aria-label={label} {tabindex} aria-haspopup="dialog"
      onclick={open} onpointerdown={stop} ondblclick={stop}
      onkeydown={(e) => { if (e.key === 'Enter' || e.key === ' ') e.stopPropagation(); }}>{@render face()}</button>
  {/if}
{/if}

<style>
  .count-mark {
    --mark-cut: var(--surface-overlay);
    --tone: var(--accent);
    position: relative;
    flex: none;
    align-self: center;
    box-sizing: border-box;
    display: inline-flex;
    align-items: center;
    gap: 3px;
    height: 18px;
    padding: 0 5px;
    border: 1px solid var(--tone);
    border-radius: 9px;
    background: var(--surface-overlay);
    color: var(--tone);
    font-family: var(--font-ui, inherit);
    font-size: calc(11 * var(--px));
    line-height: 1;
    cursor: pointer;
  }
  .count-mark[data-kind='question'] { --tone: var(--st-needs); }
  .count-mark[data-size='small'] { height: 16px; padding: 0 4px; }
  .count-mark[data-size='touch'] { height: 26px; padding: 0 9px; border-radius: 13px; font-size: calc(14 * var(--px)); gap: 5px; }
  /* A finger's target, without taking room. */
  .count-mark[data-size='touch']::after { content: ''; position: absolute; inset: -9px -6px; }
  @media (hover: none) {
    .count-mark::after { content: ''; position: absolute; inset: -8px; }
  }
  .n {
    color: var(--text-primary);
    font-weight: 700;
    font-variant-numeric: tabular-nums;
  }
  .count-mark:hover { background: var(--bg-hover); }
  .count-mark:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
