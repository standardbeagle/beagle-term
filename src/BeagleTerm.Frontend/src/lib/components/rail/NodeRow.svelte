<script lang="ts" module>
  import type { LeafStatus } from '$lib/utils/rail-nodes';
  import type { OrbState } from './StateOrb.svelte';

  /** A leaf's orb (§7.5). A quiet leaf has none: it shows its kind's glyph instead. */
  export const ORB_OF: Record<LeafStatus, OrbState | null> = {
    needs: 'needs',
    working: 'working',
    quiet: null,
    done: 'done',
    failed: 'fail',
    exited: 'exit',
    lost: 'off',
    disconnected: 'off',
    unverified: 'unv'
  };
</script>

<script lang="ts">
  /**
   * One child row under a desktop (spec v11 §4.1, §7.4): a process, an inline terminal or command
   * turn, an agent chat, or a task. Level 2 of the "Open desktops" tree (§5.3).
   *
   * A quiet child is one 26px line — its kind's glyph, the title, the age. Anything else leads
   * with its orb and carries a meta line led by the state word, so "needs you" and "can't verify"
   * are read before the title's details. A shell whose last command failed says so
   * ("last command failed · exit 1") until its next command starts.
   *
   * No focusable descendants (§5.3) and no key handling of its own: the tree owns the keys and
   * the roving tab stop, this row only renders `tabindex` from `tabStop`.
   */
  import type { RailNode } from '$lib/utils/rail-nodes';
  import {
    STATUS_WORD,
    lastFailurePhrases,
    nodeAccessibleName,
    nodeSince,
    shortAge
  } from '$lib/utils/rail-nodes';
  import StateOrb from './StateOrb.svelte';
  import MetaLine, { type MetaPhrase } from './MetaLine.svelte';
  import HostTag from './HostTag.svelte';
  import RailIcon, { type RailIconName } from './rail-icons.svelte';

  interface Props {
    node: RailNode;
    /** Epoch ms the ages are measured against (the rail's shared clock). */
    now: number;
    /** This row holds the tree's one tab stop. */
    tabStop: boolean;
    posinset: number;
    setsize: number;
    onActivate: (node: RailNode) => void;
  }

  let { node, now, tabStop, posinset, setsize, onActivate }: Props = $props();

  const orb = $derived(ORB_OF[node.status]);
  const glyph = $derived<RailIconName>(
    node.kind === 'agent' ? 'agent'
      : node.kind === 'task' ? 'task'
      : (node.kind === 'process' && node.tile) || (node.kind === 'terminal' && node.pty) ? 'tty'
      : 'shell'
  );
  const since = $derived(nodeSince(node));
  const age = $derived(since !== undefined ? shortAge(since, now) : null);
  const failure = $derived(lastFailurePhrases(node));

  const TONE: Partial<Record<LeafStatus, MetaPhrase['tone']>> = {
    needs: 'needs',
    failed: 'err',
    lost: 'err',
    disconnected: 'warn',
    unverified: 'warn',
    done: 'ok'
  };

  const phrases = $derived.by<MetaPhrase[]>(() => {
    const out: MetaPhrase[] = [];
    const word = STATUS_WORD[node.status];
    if (word) out.push({ key: 'state', text: word, tone: TONE[node.status] });
    failure.forEach((text, i) => out.push({ key: `fail${i}`, text, tone: i === 0 ? 'err' : undefined }));
    if (node.detail) out.push({ key: 'detail', text: node.detail, title: node.detail, elide: true });
    return out;
  });
  // A quiet row with nothing to add is one line; a host tag or a failure earns the second.
  const twoLines = $derived(orb !== null || failure.length > 0 || !!node.hostLabel);
</script>

<!-- svelte-ignore a11y_click_events_have_key_events (the tree owns the keys) -->
<div
  class="node"
  class:two={twoLines}
  role="treeitem"
  aria-level={2}
  aria-selected={false}
  aria-posinset={posinset}
  aria-setsize={setsize}
  aria-label={nodeAccessibleName(node, age)}
  tabindex={tabStop ? 0 : -1}
  data-row-key={node.key}
  data-kind={node.kind}
  data-status={node.status}
  onclick={() => onActivate(node)}
>
  <span class="lead">
    {#if orb}
      <StateOrb state={orb} halo={orb === 'needs'} />
    {:else}
      <span class="glyph"><RailIcon name={glyph} /></span>
    {/if}
  </span>
  <span class="tx">
    <span class="l1">
      <span class="t" title={node.title}>{node.title}</span>
      {#if age}<span class="age">{age}</span>{/if}
    </span>
    {#if twoLines}
      <MetaLine phrases={orb === null ? phrases.filter((p) => p.key !== 'state') : phrases} lead={node.hostLabel ? hostLead : undefined} />
    {/if}
  </span>
</div>

{#snippet hostLead()}
  {#if node.hostLabel}
    <HostTag label={node.hostLabel} title={`on ${node.hostLabel}`} />
  {/if}
{/snippet}

<style>
  .node {
    position: relative;
    display: flex;
    align-items: flex-start;
    gap: 6px;
    min-height: 26px;
    margin: 0 6px 0 0;
    padding: 4px 6px;
    border-radius: 4px;
    cursor: pointer;
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
    outline: none;
  }

  .node.two {
    min-height: 40px;
  }

  .node:hover {
    background: var(--rail-hover);
  }

  .node:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .lead {
    flex: none;
    width: 14px;
    height: 18px;
    display: grid;
    place-items: center;
  }

  .glyph {
    display: grid;
    color: var(--text-muted);
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  .t {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    font-family: var(--font-mono, inherit);
  }

  .age {
    flex: none;
    margin-left: auto;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }
</style>
