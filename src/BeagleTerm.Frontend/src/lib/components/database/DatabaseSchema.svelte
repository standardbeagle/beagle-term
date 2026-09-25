<script lang="ts">
  import { DATABASE_MAX_COLUMNS, type DatabaseSchema } from '$lib/types/database';
  let { schema, loading = false, error = null, onSelectTable }: {
    schema?: DatabaseSchema | null;
    loading?: boolean;
    error?: string | null;
    /** When given, each table/view name is a button that asks to browse it. */
    onSelectTable?: (name: string) => void;
  } = $props();
</script>

{#if loading}<p role="status">Loading schema…</p>
{:else if error}<p role="alert">{error}</p>
{:else if !schema || schema.tables.length === 0}<p>No tables or views.</p>
{:else}
  {#each schema.tables as table}
    <section aria-labelledby={`db-object-${table.name}`}>
      <h3 id={`db-object-${table.name}`}>
        {#if onSelectTable}
          <button type="button" class="db-table-button" title={`Browse ${table.name}`} onclick={() => onSelectTable(table.name)}>{table.name}</button>
        {:else}{table.name}{/if}
      </h3>
      <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
      <div class="table-scroll" role="region" tabindex="0" aria-label={`${table.name} columns`}>
        <table>
          <thead><tr><th scope="col">Column</th><th scope="col">Type</th><th scope="col">Nullable</th><th scope="col">Key</th></tr></thead>
          <tbody>{#each table.columns as column}<tr><th scope="row">{column.name}</th><td>{column.declaredType ?? ''}</td><td>{column.nullable ? 'Yes' : 'No'}</td><td>{column.primaryKey ? 'Primary' : ''}</td></tr>{/each}</tbody>
        </table>
      </div>
      {#if table.columnsTruncated}<p role="status" class="db-columns-truncated">Showing the first {DATABASE_MAX_COLUMNS} columns.</p>{/if}
    </section>
  {/each}
  {#if schema.truncated}<p role="status">Schema truncated.</p>{/if}
{/if}

<style>.table-scroll{overflow:auto;max-width:100%}table{border-collapse:collapse;width:100%}th,td{text-align:left;padding:.35rem .5rem;border-bottom:1px solid var(--border-color, #555)}.db-table-button{background:none;border:none;padding:0;color:var(--accent-color, #6cf);font:inherit;cursor:pointer;text-decoration:underline}</style>
