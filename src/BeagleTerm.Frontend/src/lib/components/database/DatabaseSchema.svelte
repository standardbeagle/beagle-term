<script lang="ts">
  import type { DatabaseSchema } from '$lib/types/database';
  let { schema, loading = false, error = null }: { schema?: DatabaseSchema | null; loading?: boolean; error?: string | null } = $props();
</script>

{#if loading}<p role="status">Loading schema…</p>
{:else if error}<p role="alert">{error}</p>
{:else if !schema || schema.objects.length === 0}<p>No tables or views.</p>
{:else}
  {#each schema.objects as object}
    <section aria-labelledby={`db-object-${object.kind}-${object.name}`}>
      <h3 id={`db-object-${object.kind}-${object.name}`}>{object.name} <small>{object.kind}</small></h3>
      <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
      <div class="table-scroll" role="region" tabindex="0" aria-label={`${object.name} columns`}>
        <table>
          <thead><tr><th scope="col">Column</th><th scope="col">Type</th><th scope="col">Nullable</th><th scope="col">Key</th></tr></thead>
          <tbody>{#each object.columns as column}<tr><th scope="row">{column.name}</th><td>{column.dataType}</td><td>{column.nullable ? 'Yes' : 'No'}</td><td>{column.primaryKey ? 'Primary' : ''}</td></tr>{/each}</tbody>
        </table>
      </div>
    </section>
  {/each}
{/if}

<style>.table-scroll{overflow:auto;max-width:100%}table{border-collapse:collapse;width:100%}th,td{text-align:left;padding:.35rem .5rem;border-bottom:1px solid var(--border-color, #555)}small{font-weight:normal;text-transform:uppercase}</style>
