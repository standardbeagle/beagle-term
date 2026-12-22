<script lang="ts">
  /**
   * A terminal's status badges (activity-badges.ts) as a row of chips: `key=value`, each ellipsized, the
   * full text on hover. A badge with an action is pressable and tells its program
   * (`process:press-badge`); one without is plain text. Badges are never an attention state, so nothing
   * here colours by urgency.
   *
   * `inert` is for a host that is itself one interactive element with no focusable descendants (the
   * rail's desktop row is a treeitem, §5.3): the chips are spans pressed on mousedown, hidden from the
   * accessibility tree, and the dock card — where they are real buttons — is the keyboard path.
   */
  import { badgeText, badgeTitle } from '$lib/terminal/activity-badges';
  import { pressBadge, type OwnedBadge } from '$lib/stores/badge-press';

  interface Props {
    badges: OwnedBadge[];
    inert?: boolean;
  }

  let { badges, inert = false }: Props = $props();

  function press(e: Event, b: OwnedBadge) {
    e.stopPropagation();
    e.preventDefault();
    void pressBadge(b);
  }
</script>

{#if badges.length > 0}
  <span class="activity-badges" data-testid="activity-badges" aria-hidden={inert ? 'true' : undefined}>
    {#each badges as b (b.processId + ':' + b.key)}
      {#if b.action && !inert}
        <button
          type="button"
          class="activity-badge pressable"
          data-testid="activity-badge"
          data-key={b.key}
          title={badgeTitle(b)}
          aria-label={badgeTitle(b)}
          onclick={(e) => press(e, b)}
          ondblclick={(e) => e.stopPropagation()}
          onkeydown={(e) => e.stopPropagation()}
        >{badgeText(b)}</button>
      {:else if b.action}
        <!-- svelte-ignore a11y_no_static_element_interactions, a11y_click_events_have_key_events (inert: the host owns the keys; the dock card's chips are the keyboard path) -->
        <span
          class="activity-badge pressable"
          data-testid="activity-badge"
          data-key={b.key}
          title={badgeTitle(b)}
          onmousedown={(e) => press(e, b)}
          onclick={(e) => e.stopPropagation()}
          ondblclick={(e) => e.stopPropagation()}
        >{badgeText(b)}</span>
      {:else}
        <span class="activity-badge" data-testid="activity-badge" data-key={b.key} title={badgeTitle(b)}>{badgeText(b)}</span>
      {/if}
    {/each}
  </span>
{/if}

<style>
  .activity-badges {
    display: flex;
    flex-wrap: wrap;
    gap: 3px;
    min-width: 0;
    max-width: 100%;
  }

  .activity-badge {
    display: inline-block;
    max-width: 14ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    padding: 0 5px;
    border: 1px solid var(--border-color, rgba(128, 128, 128, 0.35));
    border-radius: 8px;
    font: inherit;
    font-size: calc(10 * var(--px));
    line-height: calc(15 * var(--px));
    color: var(--fg-muted, inherit);
    background: var(--bg-tertiary, transparent);
  }

  .activity-badge.pressable {
    cursor: pointer;
  }

  .activity-badge.pressable:hover,
  .activity-badge.pressable:focus-visible {
    color: var(--text-primary, inherit);
    border-color: var(--accent, #4a9eff);
  }
</style>
