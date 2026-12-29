<script lang="ts">
  /**
   * The identity a phone card leads with (`card-identity.ts`, built on the shared terminal descriptor): the terminal's
   * one NAME (docs/design/terminal-names.md — the same headline the window's Inbox card, dock and pane header show),
   * then its context — the project and its branch, which agent runs there (its face: the same mark and colour the
   * window's dock cards draw, or "Shell") — and where it lives: its host by its one label, its desktop when that says
   * more, and, only when another card would read the same, the one fact that tells them apart. Long names are
   * shortened in the middle so their distinguishing tail stays.
   *
   * Purely visual: the card that holds it carries the accessible name, so the mark tile and separators are hidden.
   */
  import { CONSOLE, middleTruncate, type CardIdentity } from '$lib/utils/card-identity';
  import ConsoleIcon from '$lib/components/ConsoleIcon.svelte';
  import type { OrbState } from '$lib/components/rail/StateOrb.svelte';
  import When from '$lib/components/When.svelte';

  interface Props {
    identity: CardIdentity;
    disambiguator?: string | null;
    /** Text at the end of the first line (how long ago), when the card shows one there. */
    trailing?: string | null;
    /** The moment `trailing` is about: its full date and time then show on a tap. */
    trailingAt?: number | null;
    /** The list already says the host (the Terminals tab groups by host): no chip. */
    hideHost?: boolean;
    /** A console's state, the badge on its icon. */
    consoleState?: OrbState | null;
  }

  let { identity, disambiguator = null, trailing = null, trailingAt = null, hideHost = false, consoleState = null }: Props = $props();
  const HOST_CHARS = 18;
  const hostChip = $derived(!hideHost && identity.host ? middleTruncate(identity.host, HOST_CHARS) : null);

  /** What fits on a 390px phone beside the mark tile and the agent; the full name is the tooltip. */
  const HEADLINE_CHARS = 34;
  const LEAD_CHARS = 26;
  const BRANCH_CHARS = 18;
  const SECONDARY_CHARS = 22;

  const headline = $derived(middleTruncate(identity.headline, HEADLINE_CHARS));
  // The place, unless it already is the headline (a shell nothing names is headed by where it works).
  const lead = $derived(identity.leadKind === 'none' || identity.lead === identity.headline ? null : middleTruncate(identity.lead, LEAD_CHARS));
  const branch = $derived(identity.branch ? middleTruncate(identity.branch, BRANCH_CHARS) : null);
  const showAgent = $derived(identity.agent.label.trim().toLowerCase() !== identity.headline.trim().toLowerCase());
  const secondary = $derived(identity.secondary.map((s) => middleTruncate(s, SECONDARY_CHARS)));
</script>

<span class="identity" data-testid="mobile-card-identity" data-agent={identity.agent.key ?? 'shell'} data-lead-kind={identity.leadKind}>
  {#if identity.agent === CONSOLE}<ConsoleIcon state={consoleState} size="34px" />{:else}<span class="mark" aria-hidden="true" style:--agent={identity.agent.color ?? undefined} data-shell={identity.agent.key ? undefined : ''}>
    {identity.agent.mark}
  </span>{/if}
  <span class="lines">
    <span class="primary">
      <span class="headline" title={identity.detail ?? identity.headline} data-testid="mobile-card-name">{headline}</span>
      {#if trailing}<span class="trailing"><When at={trailingAt}>{trailing}</When></span>{/if}
    </span>
    <span class="agentline" data-testid="mobile-card-context">
      {#if lead}
        <span class="project" title={identity.lead} data-testid="mobile-card-project">{lead}</span>
        {#if branch}<span class="branch" title={identity.branch} data-testid="mobile-card-branch">{branch}</span>{/if}
        {#if showAgent}<span class="sep" aria-hidden="true">·</span>{/if}
      {/if}
      <!-- Not a second time: a terminal the program named after itself is headed by that name already. -->
      {#if showAgent}<span class="agent" data-testid="mobile-card-agent">{identity.agent.label}</span>{/if}
      {#if hostChip}
        <span class="host-chip" title={identity.host} data-testid="mobile-card-host">{hostChip}</span>
      {/if}
      {#each secondary as part, i (i)}
        <span class="sep" aria-hidden="true">·</span><span class="part" title={identity.secondary[i]}>{part}</span>
      {/each}
      {#if disambiguator}
        <span class="sep" aria-hidden="true">·</span><span class="tell" data-testid="mobile-card-tell">{disambiguator}</span>
      {/if}
    </span>
  </span>
</span>

<style>
  .identity {
    display: flex;
    align-items: flex-start;
    gap: 10px;
    min-width: 0;
  }

  .mark {
    --agent: var(--text-muted);
    flex: none;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 34px;
    height: 34px;
    border-radius: 9px;
    border: 1px solid color-mix(in srgb, var(--agent) 65%, transparent);
    background: color-mix(in srgb, var(--agent) 22%, var(--surface-raised));
    /* Letters in the theme's text colour, never the hue: contrast never depends on the agent's colour. */
    color: var(--text-primary);
    font-size: 13px;
    font-weight: 750;
    letter-spacing: 0.01em;
  }

  .mark[data-shell] {
    font-family: var(--font-mono, ui-monospace, monospace);
    background: var(--surface-overlay, var(--surface-raised));
    border-color: var(--border);
  }

  .lines {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
    flex: 1;
  }

  .primary {
    display: flex;
    align-items: baseline;
    gap: 8px;
    min-width: 0;
  }

  .headline {
    font-size: 17px;
    font-weight: 700;
    line-height: 1.25;
    color: var(--text-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .project {
    color: var(--text-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    max-width: 60%;
  }

  .branch {
    flex: none;
    max-width: 45%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    padding: 1px 6px;
    border-radius: 6px;
    border: 1px solid var(--border);
    font-family: var(--font-mono, ui-monospace, monospace);
    font-size: 12px;
    color: var(--text-muted);
  }

  .trailing {
    margin-left: auto;
    flex: none;
    font-size: 13px;
    color: var(--text-muted);
  }

  .agentline {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    column-gap: 6px;
    row-gap: 0;
    min-width: 0;
    font-size: 14px;
    color: var(--text-muted);
  }

  .agent {
    color: var(--text-primary);
    font-weight: 650;
  }

  .part {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    max-width: 100%;
  }

  /* The host, said only when it tells the user something: once, compact, by its alias. */
  .host-chip {
    flex: none;
    padding: 0 6px;
    border-radius: 6px;
    border: 1px solid var(--border);
    font-size: 12px;
    line-height: 18px;
    color: var(--text-muted);
    white-space: nowrap;
  }

  .tell {
    color: var(--text-primary);
    font-weight: 600;
  }
</style>
