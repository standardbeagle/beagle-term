<script lang="ts">
  import HttpJsonNode from './HttpJsonNode.svelte';

  /** One value of a parsed JSON body; objects and arrays collapse (native <details>, no DOM state kept). */
  interface Props {
    value: unknown;
    name?: string | null;
    depth?: number;
  }

  let { value, name = null, depth = 0 }: Props = $props();

  const isArray = $derived(Array.isArray(value));
  const isObject = $derived(!!value && typeof value === 'object');
  const entries = $derived(
    isObject ? (isArray ? (value as unknown[]).map((v, i) => [String(i), v] as const) : Object.entries(value as Record<string, unknown>)) : []
  );
  const kind = $derived(value === null ? 'null' : typeof value);
</script>

{#if isObject}
  <details class="json-node" open={depth < 2}>
    <summary>
      {#if name !== null}<span class="json-key">{name}</span>:{' '}{/if}<span class="json-brace">{isArray ? `[${entries.length}]` : `{${entries.length}}`}</span>
    </summary>
    <div class="json-children">
      {#each entries as [key, child] (key)}
        <HttpJsonNode value={child} name={key} depth={depth + 1} />
      {/each}
    </div>
  </details>
{:else}
  <div class="json-leaf">
    {#if name !== null}<span class="json-key">{name}</span>:{' '}{/if}<span class="json-{kind}">{kind === 'string' ? JSON.stringify(value) : String(value)}</span>
  </div>
{/if}

<style>
  .json-node > summary { cursor: pointer; list-style: revert; }
  .json-children { padding-left: 14px; }
  .json-leaf { padding-left: 14px; white-space: pre-wrap; word-break: break-all; }
  .json-key { color: var(--accent); }
  .json-brace { color: var(--fg-muted); }
  .json-string { color: var(--intent-success); }
  .json-number, .json-boolean { color: var(--intent-warning); }
  .json-null { color: var(--fg-muted); font-style: italic; }
</style>
