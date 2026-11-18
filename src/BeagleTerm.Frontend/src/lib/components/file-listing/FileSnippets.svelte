<!--
  The pieces every render mode draws the same way: a coloured name with its `ls -F` classifier, a
  size split into number and dim unit, a permission string coloured per character. Snippets rather
  than components: a 5,000-row listing must not pay for 15,000 component instances.
-->
<script module lang="ts">
  import { permRuns, type FileEntry } from './file-entry';
  export { fileName, fileSize, filePerms, fileDate };
</script>

{#snippet fileName(e: FileEntry)}
  <span class="fname c-{e.category}" class:is-hidden={e.isHidden} title={e.fullPath}>{e.name}<span class="sfx">{e.suffix}</span></span>
{/snippet}

{#snippet fileSize(e: FileEntry)}
  {#if e.sizeNum}
    <span class="sz-{e.sizeBucket}">{e.sizeNum}</span><span class="unit">{e.sizeUnit}</span>
  {:else}
    <span class="sz-none">-</span>
  {/if}
{/snippet}

{#snippet filePerms(e: FileEntry)}
  {#if e.perms}
    <span class="perms">{#each permRuns(e.perms) as run, i (i)}<span class={run.cls}>{run.ch}</span>{/each}</span>
  {/if}
{/snippet}

{#snippet fileDate(e: FileEntry)}
  <span class="age-{e.age}" title={e.dateFull}>{e.dateLabel}</span>
{/snippet}
