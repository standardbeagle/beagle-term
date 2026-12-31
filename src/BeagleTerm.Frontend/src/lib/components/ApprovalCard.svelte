<script lang="ts">
  /**
   * The card a `/claude` chat asks for an approval with: where it stands, what has the keyboard, and the answers.
   * What is to be approved is its content (PermissionDialog).
   *
   * Keys, once the user is in it: a number chooses, Escape denies, Enter presses the button that has the focus and nothing
   * else. Alt+A brings the keyboard here from anywhere in the chat, and an answer puts it back.
   */
  import { onMount, tick, type Snippet } from 'svelte';
  import { keepClear } from '$lib/actions/clear-of-entry';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { cardKey, isComposing, keyboardOf, type CardKeyboard } from '$lib/utils/approval-keyboard';
  import { placeQuestion, type QuestionPlacement } from '$lib/utils/question-placement';

  interface Choice {
    label: string;
    /** What it allows beyond this once, in words: written on the card. */
    scope?: string;
    act: () => void;
  }

  interface Props {
    /** What is to be approved. */
    children: Snippet;
    title?: string;
    /** The ways to say yes: this once first, then those that reach further. */
    approvals: Choice[];
    /** No, with what Claude is told when there is something to say. */
    onDeny: (reason?: string) => void;
    /** What saying no with a reason is called here. */
    denyWithReason?: { open: string; send: string; placeholder: string };
    /** Why the last answer to it was not sent; then it can also be closed without one ({@link onDismiss}). */
    failure?: string | null;
    /** The reason that answer gave: still there. */
    draft?: string;
    onDismiss?: () => void;
  }

  let {
    children, title = 'Permission Request', approvals, onDeny,
    denyWithReason = { open: 'Give a reason…', send: 'Deny with this reason', placeholder: 'Why not, or what should Claude do instead?' },
    failure = null, draft = '', onDismiss
  }: Props = $props();

  let approveRef = $state<HTMLButtonElement>();
  let rootRef: HTMLDivElement;
  let reasonRef = $state<HTMLTextAreaElement>();
  let keyboard: CardKeyboard | null = null;
  // In place until the chat is known to be off screen (question-placement.ts owns the rule).
  let placement = $state<QuestionPlacement>('in-place');
  // svelte-ignore state_referenced_locally (where it starts)
  let reason = $state(draft);
  // svelte-ignore state_referenced_locally
  let explaining = $state(draft !== '');

  const denyKey = $derived(approvals.length + 1);

  async function explain() {
    explaining = true;
    await tick();
    reasonRef?.focus();
  }

  let answered = false;
  /** The no, with the reason if one was written: whichever key or button says it. */
  function deny() {
    answered = true;
    onDeny(reason.trim() || undefined);
  }
  function approve(choice: Choice) {
    answered = true;
    choice.act();
  }

  /** The choices as the numbers on the card name them. */
  function choose(n: number) {
    if (n <= approvals.length) approve(approvals[n - 1]);
    else if (n === denyKey) deny();
    else if (n === denyKey + 1) void explain();
    else return false;
    return true;
  }

  function handleKeyDown(event: KeyboardEvent) {
    // Not the chat's either: Escape there would stop the turn.
    if (isComposing(event)) return event.stopPropagation();
    const key = cardKey(event);
    if (!key) return;
    if (key === 'deny') {
      if (failure && onDismiss) onDismiss();
      else deny();
    } else if (key === 'deny-with-reason') {
      if (reason.trim()) deny();
    } else if (!choose(key.choice)) return;
    // Answered here: the chat's own Escape would stop the turn as well.
    event.preventDefault();
    event.stopPropagation();
  }

  /** Alt+A, by the key's place, so also where Alt makes another letter of it. Not AltGr, which is Ctrl+Alt on Windows. */
  function reach(event: KeyboardEvent) {
    if (event.code !== 'KeyA' || !event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    event.stopPropagation();
    keyboard?.take();
  }

  onMount(() => {
    const chat = rootRef.closest<HTMLElement>('.ai-chat');
    const messageBox = () => chat?.querySelector<HTMLTextAreaElement>('.input-area textarea:not(:disabled)') ?? chat;
    const own = keyboard = keyboardOf(rootRef, chat, () => (placement === 'in-place' ? messageBox() : null));
    chat?.addEventListener('keydown', reach, true);
    // On screen, the chat's ring is the signal and the card waits at the bottom of the chat for the
    // user to come to it: nothing takes the keyboard. Off screen it is a dialog, and takes the
    // keyboard unless the user is typing somewhere (center-focus claimDialog).
    placement = placeQuestion(rootRef.parentElement?.closest('.ai-chat') ?? rootRef.parentElement);
    const asked = placement === 'in-place' ? null : approveRef;
    if (asked) centerFocus.claimDialog(asked);
    return () => {
      chat?.removeEventListener('keydown', reach, true);
      if (asked) centerFocus.releaseDialog(asked);
      own.giveBack(answered && !failure);
    };
  });
</script>

{#snippet key(n: number)}<kbd aria-hidden="true">{n}</kbd>{/snippet}

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="permission-overlay" class:in-place={placement === 'in-place'} bind:this={rootRef} data-placement={placement}
  onkeydown={handleKeyDown} role={placement === 'dialog' ? 'dialog' : 'group'} aria-label={title} tabindex="-1">
  <div class="permission-card" use:keepClear>
    <h2>{title}</h2>
    {@render children()}
    {#if approvals.some((a) => a.scope)}
      <dl class="scopes" data-testid="permission-scope">
        {#each approvals.filter((a) => a.scope) as { label, scope } (label)}
          <div><dt>{label}:</dt> <dd>{scope}</dd></div>
        {/each}
      </dl>
    {/if}
    {#if failure}<p class="not-sent" role="alert" data-testid="permission-failure">{failure}</p>{/if}
    {#if explaining}
      <textarea class="reason" rows="2" data-testid="permission-reason" aria-label={denyWithReason.placeholder}
        placeholder={denyWithReason.placeholder} bind:value={reason} bind:this={reasonRef}></textarea>
    {/if}
    <div class="actions">
      {#if placement === 'in-place'}<span class="hint"><kbd>Alt+A</kbd> brings the keyboard here</span>{/if}
      {#if failure && onDismiss}
        <button data-panel-close type="button" class="deny-btn" data-testid="permission-dismiss" title="Close this without answering" onclick={onDismiss}>Dismiss</button>
      {/if}
      {#each approvals as choice, i (choice.label)}
        {@const { label, scope } = choice}
        {#if i === 0}
          <button type="button" class="approve-btn" aria-keyshortcuts="1" title={scope} bind:this={approveRef} onclick={() => approve(choice)}>{@render key(1)}{label}</button>
        {:else}
          <button type="button" class="always-btn" aria-keyshortcuts={String(i + 1)} data-testid="permission-always" title={scope} onclick={() => approve(choice)}>{@render key(i + 1)}{label}</button>
        {/if}
      {/each}
      <button type="button" class="deny-btn" aria-keyshortcuts={`${denyKey} Escape`} data-testid="permission-deny" onclick={deny}>{@render key(denyKey)}Deny</button>
      {#if explaining}
        <button type="button" class="explain-btn" data-testid="permission-deny-reason" disabled={!reason.trim()} onclick={deny}>{denyWithReason.send}</button>
      {:else}
        <button type="button" class="explain-btn" aria-keyshortcuts={String(denyKey + 1)} data-testid="permission-explain" data-answers-nothing onclick={explain}>{@render key(denyKey + 1)}{denyWithReason.open}</button>
      {/if}
    </div>
  </div>
</div>

<style>
  .permission-overlay {
    position: absolute;
    inset: 0;
    z-index: 10;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  /* In place: a card docked at the bottom of the chat, over nothing (see QuestionDialog). */
  .permission-overlay.in-place {
    inset: auto 0 0 0;
    align-items: stretch;
    box-sizing: border-box;
    max-height: min(100%, max(100vh - 180px, 18em));
    padding: 8px;
    background-color: transparent;
  }

  .permission-overlay.in-place .permission-card {
    max-width: none;
    width: 100%;
    padding: 12px min(16px, 5%);
    box-sizing: border-box;
    border-color: var(--accent-orange);
    box-shadow: 0 -2px 12px var(--scrim-overlay);
  }

  /* Never taller than the chat, nor so tall that a waiting notification has no room above it (placeToasts):
     a long command scrolls, and the buttons stay in view. */
  .permission-card {
    display: flex;
    flex-direction: column;
    box-sizing: border-box;
    max-height: min(100%, max(100vh - 180px, 18em));
    overflow-y: auto;
    background-color: var(--surface-raised);
    border: 1px solid var(--category-accent);
    border-radius: 8px;
    padding: 24px min(32px, 8%);
    /* Wide enough for the lines of a change. */
    max-width: 760px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    flex-shrink: 0;
    margin: 0 0 16px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--category-accent);
  }

  .not-sent {
    flex-shrink: 0;
    margin: 12px 0 0;
    font-size: 0.9em;
    color: var(--intent-warning);
  }

  .scopes {
    flex-shrink: 0;
    margin: 12px 0 0;
    font-size: 0.85em;
    color: var(--text-muted);
    overflow-wrap: anywhere;
  }

  .scopes dt { display: inline; font-weight: 600; }
  .scopes dd { display: inline; margin: 0; }

  .reason {
    flex-shrink: 0;
    box-sizing: border-box;
    width: 100%;
    max-height: 200px;
    margin-top: 12px;
    resize: vertical;
    font: inherit;
    font-size: 0.9em;
  }

  kbd {
    margin-right: 0.5em;
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
    opacity: 0.7;
  }

  .hint {
    margin-right: auto;
    align-self: center;
    font-size: 0.8em;
    color: var(--text-muted);
  }

  .hint kbd { margin-right: 0; }

  .actions {
    display: flex;
    flex-shrink: 0;
    /* In a chat too low for the smallest card the whole card scrolls: under these. */
    position: sticky;
    bottom: 0;
    background-color: var(--surface-raised);
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 16px;
  }

  /* In a pane a few letters wide a button is as wide as the card, not wider: cut at the left it can't be scrolled to. */
  .deny-btn, .explain-btn, .approve-btn, .always-btn {
    max-width: 100%;
    padding: 6px min(16px, 5%);
    overflow-wrap: anywhere;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .deny-btn, .explain-btn {
    background-color: transparent;
    color: var(--text-primary);
  }

  .always-btn {
    background-color: transparent;
    color: var(--intent-success);
    border-color: var(--intent-success);
  }

  .always-btn:hover {
    background-color: var(--surface-hover);
  }

  .deny-btn:hover, .explain-btn:hover {
    background-color: var(--surface-hover);
  }

  .approve-btn {
    background-color: var(--intent-success);
    color: var(--text-on-accent);
    border-color: var(--intent-success);
    font-weight: 500;
  }

  .approve-btn:hover {
    background-color: color-mix(in srgb, var(--intent-success) 85%, white);
  }

  .explain-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .approve-btn:focus {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
  }
</style>
