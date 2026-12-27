<script lang="ts">
  /** Somebody else's plan for this branch: one line while the user's own draft is on screen, its reasons while it is itself. */
  import { proposalText, type HistoryPreview, type Proposal } from './git-history';

  interface Props {
    proposal: Proposal;
    preview: HistoryPreview;
    disabled: boolean;
    subject: (hash: string) => string;
    onLook: () => void;
    onBack: () => void;
    /** Put it in the user's draft (true), or let it go. */
    onSettle: (take: boolean) => void;
    onSelect: (hash: string) => void;
  }

  let { proposal, preview, disabled, subject, onLook, onBack, onSettle, onSelect }: Props = $props();
</script>

<section class="proposal" aria-label="Proposal">
  <p>
    <strong>{proposal.by ? `${proposal.by} proposes` : 'Proposed'}: {proposal.title}</strong>
    <span>{proposalText(proposal, preview)}</span>
    {#if !proposal.current}
      <span>{proposal.shown
        ? 'Your branch or its base has changed since then. Below is what it comes to now.'
        : 'That was before your branch or its base changed.'}</span>
    {/if}
  </p>
  {#if proposal.shown && proposal.reasons.length}
    <ul>
      {#each proposal.reasons as reason, i (i)}
        <li>
          {#if preview.rows.some((r) => r.hash === reason.hash)}
            <button type="button" class="commit" onclick={() => onSelect(reason.hash)}>{subject(reason.hash)}</button>: {reason.text}
          {:else}
            <code>{reason.hash.slice(0, 7)}</code> (no longer on your branch): {reason.text}
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
  <div class="actions">
    {#if proposal.shown}
      <button type="button" {disabled} title="Put it in your draft. Undo brings yours back." onclick={() => onSettle(true)}>Work on from here</button>
      <button type="button" {disabled} onclick={onBack}>Back to mine</button>
    {:else}
      <button type="button" {disabled} onclick={onLook}>Look at it</button>
    {/if}
    <button type="button" {disabled} title="Delete this proposal" onclick={() => onSettle(false)}>Dismiss</button>
  </div>
</section>

<style>
  .proposal { margin: 0 0 10px; padding: 6px 10px; border: 1px solid var(--border); border-radius: 4px; }
  p { margin: 0 0 4px; overflow-wrap: anywhere; }
  ul { margin: 4px 0; padding-left: 20px; }
  li { overflow-wrap: anywhere; }
  .actions { display: flex; flex-wrap: wrap; gap: 6px; }
  button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  .commit { background: none; border: none; padding: 0; text-align: left; text-decoration: underline; }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
