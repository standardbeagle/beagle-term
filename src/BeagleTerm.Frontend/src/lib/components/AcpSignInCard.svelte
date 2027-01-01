<script lang="ts">
  /**
   * "<Agent> is signed out. Run `<cmd>` in a terminal, then Retry." (D9, P0). Renders what the daemon
   * decided (`acp:signedOut`, AcpSignIn): the registry's login command when one is verified, else the
   * agent's own `authMethods`. Retry re-creates the chat's session; the P1 login terminal will sit
   * beside it and run the same `loginCommand`.
   */
  import { copyText } from '$lib/utils/terminal-copy';
  import type { AcpSignIn } from '$lib/utils/acp-sign-in';

  interface Props {
    signIn: AcpSignIn;
    /** Re-creates the session. Absent where the host cannot reopen the chat: the card then only informs. */
    onRetry?: () => void;
  }

  let { signIn, onRetry }: Props = $props();

  let copied = $state<boolean | null>(null);

  async function copy() {
    if (!signIn.loginCommand) return;
    copied = await copyText(signIn.loginCommand);
  }

  const title = $derived(signIn.reason === 'session-refused'
    ? `${signIn.agentName} could not start a session and did not say why. It may need you to sign in`
    : signIn.reason === 'no-models'
      ? `${signIn.agentName} has no model to work with. Its sign-in has probably expired`
      : `${signIn.agentName} is signed out`);
</script>

<div class="acp-signin" role="alert" data-testid="acp-signin-card">
  <div class="acp-signin-card">
    <div class="acp-signin-title" data-testid="acp-signin-title">{title}</div>
    {#if signIn.loginCommand}
      <div class="acp-signin-body">
        Run
        <code class="acp-signin-command" data-testid="acp-signin-command">{signIn.loginCommand}</code>
        <button
          type="button"
          class="acp-signin-btn secondary"
          data-testid="acp-signin-copy"
          title="Copy the command"
          onclick={copy}
        >{copied === true ? 'Copied' : copied === false ? 'Copy failed' : 'Copy'}</button>
        in a terminal, then Retry.
      </div>
    {:else if signIn.methods.length > 0}
      <ul class="acp-signin-methods" data-testid="acp-signin-methods">
        {#each signIn.methods as m (m.id)}
          <li>{m.description ?? m.name}</li>
        {/each}
      </ul>
      <div class="acp-signin-body">Then Retry.</div>
    {:else}
      <div class="acp-signin-body">Sign it in from a terminal, then Retry.</div>
    {/if}
    {#if onRetry}
      <div class="acp-signin-actions">
        <button type="button" class="acp-signin-btn" data-testid="acp-signin-retry" onclick={onRetry}>Retry</button>
      </div>
    {/if}
  </div>
</div>

<style>
  /* The permission card's look (AcpChat .acp-permission): the same "this needs you" band. */
  .acp-signin {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }
  .acp-signin-card { display: flex; flex-direction: column; gap: var(--spacing-sm); width: 100%; }
  .acp-signin-title { font-size: 0.85em; color: var(--fg-primary); font-weight: 500; }
  .acp-signin-body {
    font-size: 0.85em;
    color: var(--fg-secondary);
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--spacing-xs);
  }
  .acp-signin-command {
    font-family: var(--font-mono);
    padding: 1px 6px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-primary);
    user-select: all;
  }
  .acp-signin-methods { margin: 0; padding-left: 1.2em; font-size: 0.85em; color: var(--fg-secondary); }
  .acp-signin-actions { display: flex; gap: var(--spacing-sm); }
  .acp-signin-btn {
    padding: 6px 14px;
    background-color: var(--intent-success, var(--accent-green));
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
  }
  .acp-signin-btn.secondary { padding: 2px 10px; background-color: var(--bg-tertiary); color: var(--fg-secondary); }
  .acp-signin-btn:hover { filter: brightness(1.1); }
</style>
