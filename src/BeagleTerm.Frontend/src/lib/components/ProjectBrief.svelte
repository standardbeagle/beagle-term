<script lang="ts">
  /** One quiet line that says the AI was told about the project, and when; it opens to read what. */
  import { dayTime } from '$lib/utils/formats.svelte';
  import type { ProjectBrief } from '$lib/utils/project-brief';

  let { brief }: { brief: ProjectBrief } = $props();
</script>

<details class="brief" data-testid="project-brief">
  <summary>Told about the project{brief.at === null ? '' : `, as of ${dayTime(brief.at, Date.now())}`}</summary>
  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <pre tabindex="0" aria-label="What the AI was told">{brief.body}</pre>
</details>

<style>
  .brief { flex: none; padding: 2px 10px; font-family: var(--font-ui); font-size: 0.88em; color: var(--text-muted); }
  summary { width: fit-content; cursor: pointer; }
  summary:hover { color: var(--text-primary); }
  summary:focus-visible, pre:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  pre { max-height: 40vh; margin: 4px 0; padding: 8px 10px; overflow: auto; border: 1px solid var(--border); border-radius: 6px; background: var(--surface-raised); color: var(--text-primary); font: inherit; white-space: pre-wrap; overflow-wrap: anywhere; }
  :global([data-input-mode='touch']) summary { min-height: 44px; display: flex; align-items: center; }
</style>
