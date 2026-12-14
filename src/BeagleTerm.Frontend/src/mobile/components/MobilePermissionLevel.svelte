<script lang="ts">
  /**
   * One `/acp` chat's permission level on a phone: a control the thumb can hit (Ask, Accept edits, BeagleTerm
   * reviews, Allow all), an Allow all badge, and one more question before either of the last two is sent. Without Full
   * terminal the phone may not choose those; the choice stays visible, disabled, and says why (`levelChoices`). Shows the level it is given —
   * the host's answer — never the one it asked for; the caller sends the change (`setChatLevel` / `AgentChats.setLevel`).
   *
   * Used by the phone's Agent chats list, and meant for a chat view's header.
   */
  import { ACP_PERMISSION_WORDS, confirmsLevel, confirmText, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
  import { levelChoices } from '../agent-chats.svelte';

  interface Props {
    level: AcpPermissionLevel;
    /** The device has Full terminal (`canAllowAll(scopes)`). */
    canAllowAll: boolean;
    /** A change is in flight: nothing can be chosen. */
    busy?: boolean;
    /** The agent's name, for the control's label and the question. */
    agent?: string;
    /** The user chose a level (Allow all only after saying yes). Resolves when the host has answered. */
    onchange: (level: AcpPermissionLevel) => void | Promise<void>;
  }

  let { level, canAllowAll, busy = false, agent = 'The agent', onchange }: Props = $props();
  let confirming = $state<'review' | 'allow-all' | null>(null);
  const choices = $derived(levelChoices(canAllowAll));

  function pick(next: AcpPermissionLevel, allowed: boolean): void {
    if (next === level || busy || !allowed) return;
    if (confirmsLevel(next) && level !== 'allow-all') {
      confirming = next;
      return;
    }
    confirming = null;
    void onchange(next);
  }

  function confirm(): void {
    const chosen = confirming;
    confirming = null;
    if (chosen) void onchange(chosen);
  }
</script>

<div class="permission" data-testid="mobile-permission" data-level={level}>
  <div class="row">
    <div class="levels" role="radiogroup" aria-label="Permissions for {agent}">
      {#each choices as c (c.level)}
        {@const locked = !c.allowed && level !== c.level}
        <button type="button" role="radio" aria-checked={level === c.level}
          class:on={level === c.level} class:danger={c.level === 'allow-all'}
          disabled={locked || busy}
          title={locked ? c.reason : ACP_PERMISSION_WORDS[c.level].hint}
          data-testid="mobile-permission-level" data-level={c.level}
          onclick={() => pick(c.level, c.allowed)}>{ACP_PERMISSION_WORDS[c.level].label}</button>
      {/each}
    </div>
    {#if level === 'allow-all'}
      <span class="badge" data-testid="mobile-permission-allow-all" title={ACP_PERMISSION_WORDS['allow-all'].hint}>Allow all</span>
    {/if}
  </div>
  {#if confirming}
    <div class="confirm" role="alertdialog" aria-label="{ACP_PERMISSION_WORDS[confirming].label}?" data-testid="mobile-permission-confirm">
      <p>{confirming === 'review' ? confirmText('review', agent) : `${agent} will run commands and change files without asking. Each one is recorded in the chat.`}</p>
      <div class="confirm-actions">
        <button type="button" class="yes" data-testid="mobile-permission-confirm-yes" onclick={confirm}>{confirming === 'review' ? 'Turn on reviews' : 'Allow all'}</button>
        <button type="button" data-testid="mobile-permission-confirm-no" onclick={() => (confirming = null)}>Cancel</button>
      </div>
    </div>
  {/if}
</div>

<style>
  .permission {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .row {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .levels {
    flex: 1;
    display: grid;
    grid-template-columns: repeat(2, 1fr);
    gap: 4px;
    padding: 3px;
    border-radius: 12px;
    background: var(--bg-primary);
  }

  .levels button {
    min-height: 44px;
    border: none;
    border-radius: 9px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-size: 14px;
    font-weight: 600;
  }

  .levels button.on {
    background: var(--surface-raised);
    color: var(--text-primary);
    box-shadow: 0 0 0 1px var(--border);
  }

  .levels button.danger.on {
    background: var(--intent-warning, #b45309);
    color: var(--bg-primary);
  }

  .levels button:disabled {
    opacity: 0.45;
  }

  .badge {
    padding: 2px 8px;
    border-radius: 999px;
    background: var(--intent-warning, #b45309);
    color: var(--bg-primary);
    font-size: 12px;
    font-weight: 700;
    white-space: nowrap;
  }

  .confirm {
    display: flex;
    flex-direction: column;
    gap: 8px;
    font-size: 14px;
  }

  .confirm-actions {
    display: flex;
    gap: 8px;
  }

  .confirm-actions button {
    flex: 1;
    min-height: 44px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--bg-primary);
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
  }

  .confirm-actions .yes {
    background: var(--intent-warning, #b45309);
    color: var(--bg-primary);
    border-color: transparent;
  }
</style>
