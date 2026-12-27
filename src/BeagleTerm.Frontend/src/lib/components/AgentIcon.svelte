<script lang="ts">
  /**
   * Which agent a chat connects to: its vendor's own mark where the vendor's terms allow that (assets/agent-marks,
   * README.md there), else our tile with the agent's letters in its colour. Decorative: the name stands beside it.
   */
  import { agentFace } from '$lib/utils/dock-identity';
  import { themeStore } from '$lib/theme/theme.svelte';
  import opencodeLight from '$lib/assets/agent-marks/opencode-light.svg?inline';
  import opencodeDark from '$lib/assets/agent-marks/opencode-dark.svg?inline';

  let { agent }: { agent: string } = $props();

  const MARKS: Record<string, { light: string; dark: string }> = {
    opencode: { light: opencodeLight, dark: opencodeDark }
  };

  const face = $derived(agentFace(agent));
  const mark = $derived(Object.hasOwn(MARKS, agent) ? MARKS[agent][themeStore.current.appearance] : null);
</script>

{#if mark}
  <img class="mark" src={mark} alt="" width="16" height="20" data-testid="agent-icon" data-agent={agent} />
{:else}
  <span class="tile" style:--agent-color={face.color} aria-hidden="true" data-testid="agent-icon" data-agent={agent}>{face.mark}</span>
{/if}

<style>
  /* The vendor's rule: whole pixels, and two strokes (8px) clear on every side; the header's gap is the right side. */
  .mark {
    flex: none;
    width: 16px;
    height: 20px;
  }

  .tile {
    flex: none;
    display: grid;
    place-items: center;
    width: calc(22 * var(--px));
    height: calc(22 * var(--px));
    box-sizing: border-box;
    border-radius: 6px;
    border: 1px solid var(--agent-color);
    background: color-mix(in srgb, var(--agent-color) 22%, var(--bg-tertiary));
    color: var(--text-primary);
    font-size: calc(11 * var(--px));
    font-weight: 700;
    line-height: 1;
  }
</style>
