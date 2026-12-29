<script lang="ts">
  /**
   * The files that go with an answer, or with new work: the list and the button that adds some. Pasting and dropping belong to the card around it
   * (`file-intake.svelte.ts`), which says here when files are being dragged over it.
   */
  import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
  import ChatAttachmentList from '$lib/components/ai/ChatAttachmentList.svelte';
  import { kindWords } from '$lib/utils/file-kinds';

  interface Props {
    files: ChatAttachments;
    disabled?: boolean;
    dropping?: boolean;
    /** On the phone: a thumb's size, and nothing about pasting or dropping. */
    touch?: boolean;
    /** What a drop here attaches them to. */
    to?: string;
  }
  let { files, disabled = false, dropping = false, touch = false, to = 'your answer' }: Props = $props();

  let picker: HTMLInputElement;
</script>

<div class="question-files" class:touch class:dropping data-testid="question-files">
  <fieldset {disabled}>
    {#if files.kinds}
      <p class="asked" data-testid="question-files-asked">Asks for a file{files.kinds.length ? `: ${kindWords(files.kinds)}` : ''}</p>
    {/if}
    <ChatAttachmentList attachments={files} />
    <input bind:this={picker} type="file" multiple hidden aria-label="Attach files" accept={files.kinds?.join(',') || undefined} data-testid="question-attach-input"
      onchange={() => { files.add([...(picker.files ?? [])]); picker.value = ''; }} />
    <button type="button" class="attach" data-testid="question-attach" title={touch ? undefined : 'Attach files, or paste or drop them here'}
      onclick={() => picker.click()}>{dropping ? `Drop to attach to ${to}` : 'Attach files'}</button>
  </fieldset>
</div>

<style>
  fieldset {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 6px;
    min-width: 0;
    margin: 0;
    padding: 0;
    border: 0;
  }

  .question-files :global(.attachments) {
    width: 100%;
    box-sizing: border-box;
    border-top: 0;
    background: transparent;
  }

  .asked {
    margin: 0;
    color: var(--fg-primary);
  }

  .attach {
    padding: 2px 10px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    font: inherit;
    cursor: pointer;
  }

  .attach:hover:not(:disabled) {
    background: var(--bg-hover);
  }

  .attach:focus-visible {
    outline: 2px solid var(--accent);
    outline-offset: 1px;
  }

  .attach:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .dropping .attach {
    border-style: dashed;
    border-color: var(--accent);
  }

  .touch :global(button) {
    min-width: 44px;
    min-height: 44px;
    touch-action: manipulation;
  }

  .touch .asked {
    color: var(--text-primary);
  }

  .touch .attach {
    padding: 10px 14px;
    border-color: var(--border-strong);
    border-radius: 10px;
    background: var(--surface-overlay);
    color: var(--text-primary);
  }
</style>
