<script lang="ts">
  /**
   * The identity a phone card leads with (`card-identity.ts`): the project and its branch, then which agent runs there
   * (its face — the same mark and colour the window's dock cards draw — or "Shell"), then where the terminal lives:
   * its host, its desktop, the name the user gave it, and, only when another card would read the same, the one fact
   * that tells them apart. A long project or folder name is shortened in the middle so its distinguishing tail stays.
   *
   * Purely visual: the card that holds it carries the accessible name ("project, agent, state"), so the mark tile and
   * the separators are hidden from assistive tech.
   */
  import { middleTruncate, type CardIdentity } from '$lib/utils/card-identity';

  interface Props {
    identity: CardIdentity;
    disambiguator?: string | null;
    /** Text at the end of the first line (how long ago), when the card shows one there. */
    trailing?: string | null;
  }

  let { identity, disambiguator = null, trailing = null }: Props = $props();

  /** What fits on a 390px phone beside the mark tile and the agent; the full name is the tooltip. */
  const LEAD_CHARS = 26;
  const BRANCH_CHARS = 18;
  const SECONDARY_CHARS = 22;

  const lead = $derived(middleTruncate(identity.lead, LEAD_CHARS));
  const branch = $derived(identity.branch ? middleTruncate(identity.branch, BRANCH_CHARS) : null);
  const secondary = $derived(identity.secondary.map((s) => middleTruncate(s, SECONDARY_CHARS)));
</script>

<span class="identity" data-testid="mobile-card-identity" data-agent={identity.agent.key ?? 'shell'} data-lead-kind={identity.leadKind}>
  <span class="mark" aria-hidden="true" style:--agent={identity.agent.color ?? undefined} data-shell={identity.agent.key ? undefined : ''}>
    {identity.agent.mark}
  </span>
  <span class="lines">
    <span class="primary">
      <span class="project" title={identity.lead} data-testid="mobile-card-project">{lead}</span>
      {#if branch}<span class="branch" title={identity.branch} data-testid="mobile-card-branch">{branch}</span>{/if}
      {#if trailing}<span class="trailing">{trailing}</span>{/if}
    </span>
    <span class="agentline">
      <span class="agent" data-testid="mobile-card-agent">{identity.agent.label}</span>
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

  .project {
    font-size: 17px;
    font-weight: 700;
    line-height: 1.25;
    color: var(--text-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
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

  .tell {
    color: var(--text-primary);
    font-weight: 600;
  }
</style>
