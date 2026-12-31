<!--
  Claude refused a message: it is signed out, or its usage limit is reached. The host keeps the message in the chat's queue; this says
  what it waits for and what the user can do about it. What is sent, and when, the host decides.
-->
<script lang="ts">
  import type { ChatQueueOp, ChatRefusal } from '$lib/stores/chat-queue';
  import type { ChatSignIn } from '$lib/stores/chat-queue-state.svelte';
  import { dayTime } from '$lib/utils/formats.svelte';

  interface Props {
    refusal: ChatRefusal;
    signIn: ChatSignIn;
    onSignIn: () => void;
    onCancelSignIn: () => void;
    onOp: (op: ChatQueueOp) => void;
  }

  let { refusal, signIn, onSignIn, onCancelSignIn, onOp }: Props = $props();
  const until = $derived(refusal.until === null ? null : dayTime(refusal.until, Date.now()));
</script>

<section class="refusal" aria-label={refusal.why === 'signed-out' ? 'Claude is signed out' : 'Claude usage limit'} data-testid="chat-refusal" data-why={refusal.why}>
  {#if refusal.why === 'signed-out'}
    {#if signIn.waiting}
      <span role="status">Finish signing in to Claude in your browser. Your message is sent after that.</span>
      <button type="button" data-testid="chat-sign-in-cancel" onclick={onCancelSignIn}>Cancel</button>
    {:else}
      <span role="status">Claude is signed out on this chat's computer. Sign in, and your message is sent again.</span>
      <button type="button" class="primary" data-testid="chat-sign-in" onclick={onSignIn}>Sign in</button>
    {/if}
    {#if signIn.problem}<span class="problem" role="alert" data-testid="chat-sign-in-problem">{signIn.problem}</span>{/if}
  {:else if until === null}
    <span role="status">Claude's usage limit is reached. Claude did not say until when. Your message is kept; press Continue to try again.</span>
  {:else if refusal.goesOn}
    <span role="status">Your message is sent by itself when the limit ends, {until}.</span>
    <button type="button" data-testid="chat-limit-cancel" onclick={() => onOp({ op: 'limitWait', text: 'off' })}>Cancel</button>
  {:else}
    <span role="status">Claude's usage limit is reached until {until}. Your message is kept.</span>
    <button type="button" class="primary" data-testid="chat-limit-go-on" onclick={() => onOp({ op: 'limitWait', text: 'on' })}>Send it by itself then</button>
  {/if}
</section>

<style>
  .refusal {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--spacing-sm);
    margin: 0 var(--spacing-sm) var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--intent-warning);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 0.85em;
    flex-shrink: 0;
  }
  .refusal span { flex: 1; min-width: 12rem; }
  .refusal .problem { flex-basis: 100%; color: var(--intent-error); }
  button {
    padding: 2px 10px;
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font: inherit;
    cursor: pointer;
  }
  button.primary { border-color: var(--accent-blue); }
</style>
