<script lang="ts">
  /**
   * A desktop's 24px monogram tile and its corner badge (spec v11 §7.4–7.5).
   *
   * The badge element is ALWAYS present, class `state-indicator` (§9.1): it carries the
   * `state-idle` / `state-executing` / `state-error` / `state-none` classes the E2E suite reads,
   * decided by `desktopStateIndicator` from `desktopStore.isDesktopExecuting`, exactly as the old
   * dot was. What it DRAWS is the parent aggregate (`desktopBadge`), which ranks more facts than
   * those four classes know. Quiet is a transparent 12×12 box: it has size and is not hidden, so
   * `toBeVisible()` holds at rest.
   *
   * Unseen activity is the badge too (a solid accent dot, class `unread-badge`), so an unread
   * mark never appears on the open desktop: the row passes `unseen` false for it (§9.1).
   */
  import type { DesktopBadge, DesktopStateIndicator } from '$lib/utils/desktop-aggregate';
  import StateOrb from './StateOrb.svelte';
  import { hasWide } from '$lib/utils/rail-fit';

  interface Props {
    text: string;
    /** The connection profile's colour, laid over the tile as a 14% wash (§7.5). */
    tint?: string;
    active?: boolean;
    badge: DesktopBadge | null;
    indicator: DesktopStateIndicator;
    /** Tooltip for the badge; the row's accessible name carries the same words. */
    badgeLabel?: string;
  }

  let { text, tint, active = false, badge, indicator, badgeLabel }: Props = $props();
</script>

<!--
  The initials are drawn by CSS (`::before` from `data-initials`), not written as text. They are
  decoration for the name beside them, and as DOM text they were words the row's accessible name
  does not contain: axe's label-content-name-mismatch (WCAG 2.5.3) measures what is visible ON
  SCREEN, so aria-hidden does not take them out of it.
-->
<span class="tile card-initials" class:active class:wide={hasWide(text)} style:--tint={tint} data-initials={text}>
  <span
    class="bdg state-indicator"
    class:state-idle={indicator.idle}
    class:state-executing={indicator.executing}
    class:state-error={indicator.error}
    class:state-none={indicator.none}
    class:state-needs={badge === 'needs'}
    class:state-off={badge === 'off'}
    class:state-unseen={badge === 'unseen'}
    class:unread-badge={badge === 'unseen'}
    class:lit={badge !== null}
    title={badgeLabel}
    aria-hidden="true"
  >
    {#if badge}<StateOrb state={badge} />{/if}
  </span>
</span>

<style>
  .tile {
    position: relative;
    width: 24px;
    height: 24px;
    flex: none;
    display: grid;
    place-items: center;
    border-radius: 6px;
    border: 1px solid var(--border-strong);
    background: color-mix(in srgb, var(--tint, transparent) 14%, var(--surface-overlay));
    color: var(--text-primary);
    font-family: var(--font-ui);
    font-size: min(var(--fs-label), 14px); /* two letters fit the tile at every text size */
    font-weight: 700;
    letter-spacing: 0.02em;
    line-height: 1;
    user-select: none;
  }

  .tile.wide { font-size: min(var(--fs-label), 10px); letter-spacing: 0; }

  .tile::before {
    content: attr(data-initials);
  }

  /* The open desktop's tile: accent, with --on-accent letters (contrast pair "active tile"). */
  .tile.active {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--on-accent);
  }

  .bdg {
    position: absolute;
    right: -5px;
    bottom: -5px;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    display: grid;
    place-items: center;
  }

  /* A 1.5px ring in the surface the tile sits on, so the badge's shape reads against the tile. */
  .bdg.lit {
    background: var(--bdg-bg, var(--rail-bg));
    box-shadow: 0 0 0 1.5px var(--bdg-bg, var(--rail-bg));
  }
</style>
