<script lang="ts">
  import type { TreeNodeData } from './tree-utils';
  import Self from './TreeNode.svelte';

  interface Props {
    node: TreeNodeData;
    path: string;
    depth?: number;
    searchTerm?: string;
    expandedPaths?: Set<string>;
    onTogglePath?: (path: string, expanded: boolean) => void;
    onCopyPath?: (path: string) => void;
  }

  let { node, path, depth = 0, searchTerm = '', expandedPaths, onTogglePath, onCopyPath }: Props = $props();

  function getNodePath() {
    return path || node.key;
  }

  function getInitialExpanded() {
    return expandedPaths ? expandedPaths.has(getNodePath()) : depth < 1;
  }

  const nodePath = $derived(getNodePath());
  let expanded = $state(getInitialExpanded());

  const hasChildren = $derived(
    node.type === 'object' || node.type === 'array',
  );

  const childEntries = $derived(
    hasChildren && node.children ? node.children : [],
  );

  const matchesSearch = $derived(
    searchTerm.length > 0 &&
      (node.key.toLowerCase().includes(searchTerm.toLowerCase()) ||
        (node.type !== 'object' &&
          node.type !== 'array' &&
          String(node.value).toLowerCase().includes(searchTerm.toLowerCase()))),
  );

  const typeClass = $derived(
    node.type === 'string'
      ? 'type-string'
      : node.type === 'number'
        ? 'type-number'
        : node.type === 'boolean'
          ? 'type-boolean'
          : node.type === 'null'
            ? 'type-null'
            : '',
  );

  const summary = $derived(
    node.type === 'array'
      ? `[${node.childCount} item${node.childCount === 1 ? '' : 's'}]`
      : node.type === 'object'
        ? `{${node.childCount} key${node.childCount === 1 ? '' : 's'}}`
        : '',
  );

  const displayValue = $derived(
    node.type === 'string'
      ? `"${node.value}"`
      : node.type === 'null'
        ? 'null'
        : String(node.value),
  );

  function toggle() {
    if (hasChildren) {
      expanded = !expanded;
      onTogglePath?.(nodePath, expanded);
    }
  }

  function handleKeyClick(event: KeyboardEvent) {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      toggle();
    }
  }

  function copyPath() {
    onCopyPath?.(path);
  }
</script>

<div
  class="tree-node"
  class:match={matchesSearch}
  style="padding-left: {depth * 16}px"
>
  <div class="node-row">
    {#if hasChildren}
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <span
        class="toggle"
        class:expanded
        onclick={toggle}
        onkeydown={handleKeyClick}
        role="button"
        tabindex="0"
        aria-expanded={expanded}
        aria-label={expanded ? 'Collapse' : 'Expand'}
      >
        {expanded ? '\u25BC' : '\u25B6'}
      </span>
    {:else}
      <span class="toggle-placeholder"></span>
    {/if}

    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <span
      class="node-key"
      onclick={copyPath}
      onkeydown={(e) => { if (e.key === 'Enter') copyPath(); }}
      role="button"
      tabindex="0"
      title="Click to copy path: {path}"
    >
      {node.key}
    </span>

    {#if hasChildren}
      <span class="node-summary">{summary}</span>
    {:else}
      <span class="node-colon">:</span>
      <span class="node-value {typeClass}">{displayValue}</span>
    {/if}
  </div>

  {#if hasChildren && expanded}
    <div class="children">
      {#each childEntries as child (child.key)}
        <Self
          node={child}
          path={node.type === 'array' ? `${path}[${child.key}]` : path ? `${path}.${child.key}` : child.key}
          depth={depth + 1}
          {searchTerm}
          {expandedPaths}
          {onTogglePath}
          {onCopyPath}
        />
      {/each}
    </div>
  {/if}
</div>

<style>
  .tree-node {
    font-family: var(--font-mono);
    font-size: calc(13 * var(--px));
    line-height: 1.6;
  }

  .node-row {
    display: flex;
    align-items: baseline;
    gap: 4px;
    white-space: nowrap;
  }

  .tree-node.match > .node-row {
    background-color: color-mix(in srgb, var(--intent-warning) 20%, transparent);
    border-radius: 2px;
  }

  .toggle {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 14px;
    font-size: 0.7em;
    color: var(--fg-muted);
    cursor: pointer;
    flex-shrink: 0;
    user-select: none;
  }

  .toggle:hover {
    color: var(--fg-primary);
  }

  .toggle-placeholder {
    display: inline-block;
    width: 14px;
    flex-shrink: 0;
  }

  .node-key {
    color: var(--fg-primary);
    cursor: pointer;
    flex-shrink: 0;
  }

  .node-key:hover {
    text-decoration: underline;
    color: var(--accent);
  }

  .node-colon {
    color: var(--fg-muted);
    flex-shrink: 0;
  }

  .node-summary {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .node-value {
    overflow: hidden;
    text-overflow: ellipsis;
    max-width: 400px;
  }

  .type-string {
    color: var(--intent-success);
  }

  .type-number {
    color: var(--accent);
  }

  .type-boolean {
    color: var(--obj-process);
  }

  .type-null {
    color: var(--fg-muted);
    font-style: italic;
  }

  .children {
    border-left: 1px solid var(--border-color);
    margin-left: 7px;
  }
</style>
