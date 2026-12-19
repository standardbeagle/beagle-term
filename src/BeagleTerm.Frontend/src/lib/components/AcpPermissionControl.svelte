<script lang="ts">
  /**
   * An `/acp` chat's permission level — Ask, Accept edits, BeagleTerm reviews or Allow all — in the chat header beside the agent's own
   * settings. Always shows the level the HOST reports (`acp:created`, `acp:attached`, `acp:permissionLevel`), never the
   * one just asked for: the host decides, and may refuse (Allow all is set only by the user). Allow all is marked with
   * a badge that stays in the header while it holds, so a chat that approves everything never looks like one that asks.
   *
   * Choosing Allow all asks once, in place, before it is sent: it is the one choice that hands the agent every
   * command, and a stray click on a phone-sized header is the case it guards.
   */
  import { ACP_PERMISSION_LEVELS, ACP_PERMISSION_WORDS, confirmsLevel, confirmText, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';

  interface Props {
    /** The level the host reports; null until the chat is bound (or for a host too old to report one). */
    level: AcpPermissionLevel | null;
    disabled: boolean;
    onchange: (level: AcpPermissionLevel) => void;
  }

  let { level, disabled, onchange }: Props = $props();

  /** The level chosen and waiting for its confirmation (Allow all, BeagleTerm reviews). */
  let confirming = $state<'review' | 'allow-all' | null>(null);

  function choose(next: AcpPermissionLevel, select: HTMLSelectElement): void {
    if (next === level) return;
    // Going down from Allow all to reviews asks more, not less: nothing to confirm.
    if (confirmsLevel(next) && level !== 'allow-all') {
      confirming = next;
      return;
    }
    confirming = null;
    // Back to the host's level until the host reports the new one: a refused change must not look made.
    if (level) select.value = level;
    onchange(next);
  }

  function confirm(): void {
    const chosen = confirming;
    confirming = null;
    if (chosen) onchange(chosen);
  }
</script>

{#if level}
  <span class="acp-level-control" data-testid="acp-level-control" data-level={level}>
    {#if level === 'allow-all'}
      <span class="acp-allow-all-badge" data-testid="acp-allow-all-badge" title={ACP_PERMISSION_WORDS['allow-all'].hint}>
        Allow all
      </span>
    {/if}
    <label class="acp-level" title={ACP_PERMISSION_WORDS[level].hint}>
      <span class="acp-level-label">Permissions</span>
      <select
        aria-label="Permissions"
        data-testid="acp-permission-select"
        value={confirming ?? level}
        {disabled}
        onchange={(e) => { const select = e.currentTarget as HTMLSelectElement; choose(select.value as AcpPermissionLevel, select); }}
      >
        {#each ACP_PERMISSION_LEVELS as option (option)}
          <option value={option} title={ACP_PERMISSION_WORDS[option].hint}>{ACP_PERMISSION_WORDS[option].label}</option>
        {/each}
      </select>
    </label>
    {#if confirming}
      <span class="acp-level-confirm" role="alertdialog" aria-label="{ACP_PERMISSION_WORDS[confirming].label}?" data-testid="acp-allow-all-confirm">
        <span>{confirmText(confirming)}</span>
        <button type="button" class="danger" data-testid="acp-allow-all-yes" onclick={confirm}>{confirming === 'review' ? 'Turn on reviews' : 'Allow all'}</button>
        <button type="button" data-testid="acp-allow-all-no" onclick={() => (confirming = null)}>Cancel</button>
      </span>
    {/if}
  </span>
{/if}

<style>
  .acp-level-control {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    flex-shrink: 0;
    position: relative;
  }

  .acp-level {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.75rem;
    color: var(--text-muted);
  }

  .acp-level-label {
    opacity: 0.7;
  }

  .acp-level select {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.2rem;
    font-size: 0.75rem;
  }

  .acp-level-control[data-level='allow-all'] .acp-level select {
    border-color: var(--intent-warning);
  }

  .acp-level select:disabled {
    opacity: 0.5;
  }

  .acp-allow-all-badge {
    padding: 0.05rem 0.4rem;
    border-radius: 999px;
    font-size: 0.7rem;
    font-weight: 700;
    letter-spacing: 0.02em;
    color: var(--bg-primary);
    background: var(--intent-warning);
  }

  /* Under the control, over the chat: a paragraph in the header's own row would stretch the header around it. */
  .acp-level-confirm {
    position: absolute;
    top: calc(100% + 6px);
    right: 0;
    z-index: 20;
    width: min(360px, 80vw);
    display: flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 0.5rem;
    padding: 0.75rem;
    font-size: 0.8rem;
    line-height: 1.45;
    color: var(--text-primary);
    background: var(--bg-primary);
    border: 1px solid var(--intent-warning);
    border-radius: 6px;
    box-shadow: 0 6px 20px rgb(0 0 0 / 0.25);
  }

  .acp-level-confirm span {
    flex: 1 1 100%;
  }

  .acp-level-confirm button {
    padding: 0.1rem 0.45rem;
    font-size: 0.75rem;
    border-radius: 3px;
    border: 1px solid var(--border-color);
    background: var(--bg-tertiary);
    color: var(--text-primary);
    cursor: pointer;
  }

  .acp-level-confirm button.danger {
    background: var(--intent-warning);
    border-color: var(--intent-warning);
    color: var(--bg-primary);
    font-weight: 600;
  }
</style>
