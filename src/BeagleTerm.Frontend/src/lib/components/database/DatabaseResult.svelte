<script lang="ts">
  import type { DatabaseQueryResult, DatabaseScalar } from '$lib/types/database';
  let { result, loading = false, error = null }: { result?: DatabaseQueryResult | null; loading?: boolean; error?: string | null } = $props();
  const MAX_BLOB_BASE64_DISPLAY = 256;
  function display(value: DatabaseScalar): string {
    switch (value.type) {
      case 'null': return 'NULL';
      case 'integer': return value.value;
      case 'float': return String(value.value);
      case 'text': return value.value;
      case 'blob': {
        const displayTruncated = value.base64.length > MAX_BLOB_BASE64_DISPLAY;
        const base64 = displayTruncated ? `${value.base64.slice(0, MAX_BLOB_BASE64_DISPLAY)}…` : value.base64;
        const metadata = [value.truncated ? 'server truncated' : '', displayTruncated ? 'display truncated' : ''].filter(Boolean).join(', ');
        return `[BLOB ${value.size} bytes${metadata ? `, ${metadata}` : ''}] ${base64}`;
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
      <thead><tr>{#each result.columns as column}<th scope="col">{column}</th>{/each}</tr></thead>
      <tbody>{#each result.rows as row}<tr>{#each row as cell}<td>{display(cell)}</td>{/each}</tr>{/each}</tbody>
    </table>
  </div>
  {#if result.rows.length === 0}<p>No rows.</p>{/if}
  {#if result.truncated}<p role="status">Results truncated.</p>{/if}
{/if}

<style>.table-scroll{overflow:auto;max-width:100%}table{border-collapse:collapse;width:100%}th,td{text-align:left;padding:.35rem .5rem;border-bottom:1px solid var(--border-color, #555);white-space:pre-wrap}</style>
