<script lang="ts">
  /**
   * The phone's settings, in a drawer that slides in from the left (☰, or a swipe from just inside the system's
   * back-gesture band — `edge-drawer.ts`) rather than a page: notifications, Face ID approvals, and the quick replies
   * offered beside an agent. Swipe left, tap the scrim, press Esc or the ✕ to close.
   */
  import type { Snippet } from 'svelte';
  import { onMount } from 'svelte';
  import { swipeClose } from '../edge-drawer';
  import { MAX_QUICK_REPLIES, MAX_QUICK_REPLY_CHARS } from '../mobile-settings';

  interface Props {
    onclose: () => void;
    replies: readonly string[];
    onreplies: (next: string[]) => void;
    /** What else belongs here (notifications, approvals): rendered above the quick replies. */
    children?: Snippet;
  }

  let { onclose, replies, onreplies, children }: Props = $props();
  let draft = $state('');
  let panel = $state<HTMLElement | null>(null);

  function add(): void {
    const t = draft.trim();
    if (!t) return;
    onreplies([...replies, t]);
    draft = '';
  }

  onMount(() => {
    panel?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onclose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  });
</script>

<!-- svelte-ignore a11y_click_events_have_key_events (Esc and the ✕ close it from a keyboard) -->
<div class="scrim" role="presentation" onclick={onclose} data-testid="mobile-drawer-scrim"></div>
<div class="drawer" bind:this={panel} use:swipeClose={onclose} role="dialog" aria-modal="true" aria-label="Settings"
  tabindex="-1" data-testid="mobile-drawer">
  <header class="head">
    <h2>Settings</h2>
    <button data-panel-close type="button" class="close" onclick={onclose} aria-label="Close settings" data-testid="mobile-drawer-close">✕</button>
  </header>
  <div class="body">
    {@render children?.()}

    <section class="group" aria-labelledby="qr-title">
      <h3 id="qr-title">Quick replies</h3>
      <p class="hint">Offered beside an agent that is waiting. A tap sends it as your own words at its prompt.</p>
      <ul class="list" data-testid="mobile-quick-reply-list">
        {#each replies as r, i (r)}
          <li>
            <span class="text">{r}</span>
            <button type="button" class="remove" aria-label="Remove “{r}”" data-testid="mobile-quick-reply-remove"
              onclick={() => onreplies(replies.filter((_, j) => j !== i))}>✕</button>
          </li>
        {/each}
      </ul>
      {#if replies.length < MAX_QUICK_REPLIES}
        <form class="add" onsubmit={(e) => { e.preventDefault(); add(); }}>
          <input type="text" bind:value={draft} maxlength={MAX_QUICK_REPLY_CHARS} placeholder="Add a quick reply"
            enterkeyhint="done" aria-label="New quick reply" data-testid="mobile-quick-reply-input" />
          <button type="submit" class="primary" disabled={!draft.trim()} data-testid="mobile-quick-reply-add">Add</button>
        </form>
      {/if}
    </section>
  </div>
</div>

<style>
  .scrim {
    position: fixed;
    inset: 0;
    z-index: 26;
    background: rgb(0 0 0 / 40%);
  }

  .drawer {
    position: fixed;
    top: 0;
    bottom: 0;
    left: 0;
    z-index: 27;
    width: min(86vw, 360px);
    display: flex;
    flex-direction: column;
    background: var(--surface-base);
    color: var(--text-primary);
    box-shadow: 8px 0 30px rgb(0 0 0 / 30%);
    padding: env(safe-area-inset-top) 0 env(safe-area-inset-bottom) env(safe-area-inset-left);
    animation: slide-in 0.18s ease-out;
    outline: none;
    touch-action: pan-y;
  }

  @keyframes slide-in {
    from {
      transform: translateX(-100%);
    }
  }

  @media (prefers-reduced-motion: reduce) {
    .drawer {
      animation: none;
    }
  }

  .head {
    display: flex;
    align-items: center;
    padding: 10px 8px 10px 16px;
    border-bottom: 1px solid var(--border);
  }

  h2 {
    flex: 1;
    font-size: 20px;
    font-weight: 650;
  }

  .close,
  .remove {
    width: 44px;
    height: 44px;
    border: none;
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    font-size: 16px;
    flex: none;
  }

  .body {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    overscroll-behavior: contain;
    -webkit-overflow-scrolling: touch;
    padding: 12px 16px 24px;
    display: flex;
    flex-direction: column;
    gap: 20px;
  }

  .group {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  h3 {
    font-size: 16px;
    font-weight: 650;
  }

  .hint {
    font-size: 14px;
    color: var(--text-muted);
  }

  .list {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    border: 1px solid var(--border);
    border-radius: 12px;
  }

  .list li {
    display: flex;
    align-items: center;
    padding-left: 14px;
    min-height: 48px;
  }

  .list li + li {
    border-top: 1px solid var(--border);
  }

  .text {
    flex: 1;
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .add {
    display: flex;
    gap: 8px;
  }

  input {
    flex: 1;
    min-width: 0;
    min-height: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: 16px;
  }

  .primary {
    min-height: 44px;
    padding: 0 18px;
    border-radius: 10px;
    border: none;
    background: var(--accent);
    color: var(--text-on-accent);
    font: inherit;
    font-weight: 600;
  }

  .primary:disabled {
    opacity: 0.5;
  }
</style>
