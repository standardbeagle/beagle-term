<script lang="ts" module>
  import type { WorkKind } from '$lib/utils/work-items';

  /** One line drawing per kind of work, on a 24 unit square. The bare prompt sign is the console's (ConsoleIcon). */
  const PATHS: Record<Exclude<WorkKind, 'agent'>, string> = {
    monitor: 'M2 12h4l2-6 4 13 3-9 2 4h5',
    lint: 'M9 4h6v3H9zM9 5H6v15h12V5h-3M9 13l2 2 4-4',
    server: 'M5.5 4h13A1.5 1.5 0 0 1 20 5.5v4a1.5 1.5 0 0 1-1.5 1.5h-13A1.5 1.5 0 0 1 4 9.5v-4A1.5 1.5 0 0 1 5.5 4zM5.5 13h13a1.5 1.5 0 0 1 1.5 1.5v4a1.5 1.5 0 0 1-1.5 1.5h-13A1.5 1.5 0 0 1 4 18.5v-4A1.5 1.5 0 0 1 5.5 13zM8 7.5h.01M8 16.5h.01M12 7.5h4M12 16.5h4',
    script: 'M6 3h9l4 4v14H6zM14 3v5h5M10 12l-2 2 2 2M14 12l2 2-2 2',
    job: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM12 7v5l3.5 2',
    test: 'M9 3h6M10 3v6l-5 9a2 2 0 0 0 2 3h10a2 2 0 0 0 2-3l-5-9V3M8 15h8',
    build: 'M14 6a4 4 0 0 0-5 5l-6 6 4 4 6-6a4 4 0 0 0 5-5l-3 3-3-1-1-3z',
    terminal: 'M4 5h16v14H4zM7 9.5l3 2.5-3 2.5M12 15h4',
    command: 'M8 5.5l10 6.5-10 6.5z'
  };
</script>

<script lang="ts">
  import { agentFace } from '$lib/utils/dock-identity';

  /** What kind of work an item is, as a drawing. An agent wears its own mark, as it does everywhere else. */
  let { kind, agent = null }: { kind: WorkKind; agent?: string | null } = $props();

  let mark = $derived(kind === 'agent' && agent ? agentFace(agent)?.mark : null);
</script>

{#if mark}
  <span class="mark" aria-hidden="true">{mark}</span>
{:else}
  <svg viewBox="0 0 24 24" aria-hidden="true" data-glyph={kind}><path d={PATHS[kind === 'agent' ? 'terminal' : kind]} /></svg>
{/if}

<style>
  svg { width: 52%; height: 52%; fill: none; stroke: currentColor; stroke-width: 1.7; stroke-linecap: round; stroke-linejoin: round; }
  .mark { font-weight: 600; }
</style>
