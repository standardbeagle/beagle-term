<script lang="ts">
  /**
   * The working trees a project's terminals stand in — a branch or linked worktree each — with how many
   * agents and terminals are in it and its last commit. The daemon read the branch from its repo cache and
   * the commit with `git log -1` (detail only, cached).
   */
  import When from '$lib/components/When.svelte';
  import type { ProjectView } from '$lib/types/project-summary';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { agoText } from '$lib/utils/project-summary';
  import UiActionButtons from '../UiActionButtons.svelte';
  import { actionRoute } from '$lib/stores/ui-actions-wiring';

  interface Props {
    project: Pick<ProjectView, 'features'>;
    now: number;
  }

  let { project, now }: Props = $props();
</script>

<div data-testid="project-features">
  {#if project.features.length === 0}
    <p class="empty">No terminal is in a working tree of this project.</p>
  {:else}
    <ul>
      {#each project.features as f (f.hostKey + '|' + f.root)}
        <li data-testid="project-feature">
          <span class="branch mono">{f.branch ?? '(detached)'}</span>
          {#if f.isLinkedWorktree}<span class="tag">worktree</span>{/if}
          <span class="muted">{f.agents} agent{f.agents === 1 ? '' : 's'}, {f.terminals} terminal{f.terminals === 1 ? '' : 's'}</span>
          {#if f.hostKey !== 'local'}<span class="muted">{hostLabelOf(f.hostKey, f.hostLabel)}</span>{/if}
          <span class="root mono muted" title={f.root}>{f.root}</span>
          {#if f.isLinkedWorktree && actionRoute(f.hostKey)}
            <!-- A linked worktree's actions (docs/features/ui-actions.md), e.g. Remove this worktree. -->
            <span class="actions">
              <UiActionButtons place={{ sessionManagerId: actionRoute(f.hostKey), target: 'worktree', path: f.root }}
                label={`Actions for ${f.branch ?? f.root}`} />
            </span>
          {/if}
          {#if f.lastCommit}
            <span class="commit">
              <span class="mono">{f.lastCommit.sha.slice(0, 7)}</span> {f.lastCommit.subject}
              <span class="muted"><When at={f.lastCommit.atMs}>{agoText(f.lastCommit.atMs, now)}</When></span>
            </span>
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
</div>

<style>
  .empty {
    margin: 0;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  ul {
    list-style: none;
    margin: 0;
    padding: 0;
    font-size: var(--fs-meta);
  }

  li {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 2px 8px;
    padding: 3px 0;
    border-bottom: 1px solid var(--border);
  }

  .branch {
    font-weight: 600;
  }

  .tag {
    padding: 0 4px;
    border-radius: 3px;
    background: var(--surface-raised);
    color: var(--text-muted);
    font-size: var(--fs-label);
  }

  .actions:not(:has(button)) {
    display: none;
  }

  .root,
  .commit {
    flex-basis: 100%;
    overflow-wrap: anywhere;
  }

  .mono {
    font-family: var(--font-mono);
  }

  .muted {
    color: var(--text-subtle);
  }
</style>
