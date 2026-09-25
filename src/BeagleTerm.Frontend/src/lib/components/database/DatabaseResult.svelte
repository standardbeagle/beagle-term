<script lang="ts">
  import type { DatabaseQueryResult, DatabaseScalar } from '$lib/types/database';
  import { scalarKind } from '$lib/types/database';
  let { result, loading = false, error = null }: { result?: DatabaseQueryResult | null; loading?: boolean; error?: string | null } = $props();
  const MAX_BLOB_BASE64_DISPLAY = 256;
  function display(value: DatabaseScalar): string {
    switch (scalarKind(value)) {
      case 'null': return 'NULL';
      case 'integer': return value.integerValue ?? 'NULL';
      // A finite double is a JSON number; a non-finite one arrives as "Infinity" / "-Infinity" /
      // "NaN" (AllowNamedFloatingPointLiterals), which String() renders as itself either way.
      case 'real': return value.realValue == null ? 'NULL' : String(value.realValue);
      case 'text': return value.textTruncated
        ? `${value.textValue ?? ''}… [TEXT ${value.textByteLength ?? '?'} bytes, server truncated]`
        : value.textValue ?? '';
      case 'blob': {
        const blob = value.blobValue;
        if (!blob) return 'NULL';
        const displayTruncated = blob.base64.length > MAX_BLOB_BASE64_DISPLAY;
        const base64 = displayTruncated ? `${blob.base64.slice(0, MAX_BLOB_BASE64_DISPLAY)}…` : blob.base64;
        const metadata = [blob.truncated ? 'server truncated' : '', displayTruncated ? 'display truncated' : ''].filter(Boolean).join(', ');
        return `[BLOB ${blob.byteLength} bytes${metadata ? `, ${metadata}` : ''}] ${base64}`;
      }
    }
  }
</script>

{#if loading}<p role="status">Loading query…</p>
{:else if error}<p role="alert">{error}</p>
{:else if !result}<p>No query result.</p>
{:else if result.columns.length === 0}<p>Query returned no columns.</p>
{:else}
  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <div class="table-scroll" role="region" tabindex="0" aria-label="Query results">
    <table>
      <thead><tr>{#each result.columns as column}<th scope="col">{column.name}</th>{/each}</tr></thead>
      <tbody>{#each result.rows as row}<tr>{#each row.values as cell}<td>{display(cell)}</td>{/each}</tr>{/each}</tbody>
    </table>
  </div>
  {#if result.rows.length === 0}<p>No rows.</p>{/if}
  {#if result.truncated}<p role="status">Results truncated.</p>{/if}
{/if}

<style>.table-scroll{overflow:auto;max-width:100%}table{border-collapse:collapse;width:100%}th,td{text-align:left;padding:.35rem .5rem;border-bottom:1px solid var(--border-color, #555);white-space:pre-wrap}</style>
