<script lang="ts">
  /** What somebody said in a chat: the user, the agent (as markdown), or the app about the chat. */
  import { count, time } from '$lib/utils/formats.svelte';
  import { formatTokens } from '$lib/stores/agent-stats.svelte';
  import { splitFiles } from '$lib/stores/chat-attachments.svelte';
  import { copyClickedCode, handleMarkdownClick } from '$lib/utils/markdown-actions';
  import { linkedText } from '$lib/utils/agent-path-links';
  // marked + KaTeX load on first use, not at app start; until then replies render as plain text.
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { splitBrief } from '$lib/utils/project-brief';
  import ProjectBriefLine from '../ProjectBrief.svelte';
  import FileThumb from '../file-listing/FileThumb.svelte';
  import { attachedPicture } from '../file-listing/file-thumbnails';
  import type { ProseMessage } from '$lib/stores/ai-chat.svelte';

  interface Props {
    message: ProseMessage;
    assistantLabel: string;
    /** The session on the agent's host, where the attached files are. */
    hostId?: string;
    onInsertCommand?: (command: string) => void;
  }

  let { message, assistantLabel, hostId, onInsertCommand }: Props = $props();

  const told = $derived(message.role === 'user' ? splitBrief(message.content) : null);
  const text = $derived(told?.before ?? message.content);
  const files = $derived(message.role === 'user' ? splitFiles(text) : null);
  const inputTokens = $derived(message.usage?.inputTokens ?? 0);
  const outputTokens = $derived(message.usage?.outputTokens ?? 0);

  function onContentClick(event: MouseEvent) {
    const result = handleMarkdownClick(event);
    if (!result) return;
    if (result.action === 'copy') {
      void copyClickedCode(event);
    } else if (result.action === 'insert') {
      onInsertCommand?.(result.code);
    }
  }
</script>

<div class="message {message.role}" class:failed={message.failed} data-entry={message.id} class:streaming={message.isStreaming}>
  <div class="message-header">
    <span class="role">
      {#if message.role === 'user'}
        You
      {:else if message.role === 'assistant'}
        {assistantLabel}
      {:else}
        System
      {/if}
    </span>
    {#if message.timestamp}<span class="time">{time(message.timestamp.getTime())}</span>{/if}
  </div>
  <!-- svelte-ignore a11y_click_events_have_key_events -->
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="message-content"
    onclick={message.role === 'assistant' ? onContentClick : undefined}
  >
    {#if message.role === 'assistant'}
      {#if markdownRenderer.render}
        {@html markdownRenderer.render(message.content)}
      {:else}
        <span class="markdown-pending" {@attach linkedText(message.content)}></span>
      {/if}
    {:else}
      {files?.before ?? text}{#if files}<ul class="files" aria-label="Attached files">{#each files.files as file (file.path)}{@const picture = attachedPicture(file.path, file.name, file.size)}<li class:picture={!!picture} title={picture ? file.name : file.path}>{#if picture}<FileThumb entry={picture} sessionManagerId={hostId} variant="message" />{/if}{file.name} <span>{file.size}</span></li>{/each}</ul>{/if}{#if told}<ProjectBriefLine brief={told.brief} />{/if}
    {/if}
    {#if message.isStreaming}
      <span class="cursor">&#9610;</span>
    {/if}
  </div>
  {#if message.usage}
    <div class="message-usage" title="Tokens in {count(inputTokens)}, out {count(outputTokens)}">
      &#8593;{formatTokens(inputTokens)} &#8595;{formatTokens(outputTokens)}
    </div>
  {/if}
</div>

<style>
  .message {
    max-width: 85%;
    padding: var(--spacing-sm) var(--spacing-md);
    border-radius: 12px;
    animation: fadeIn 0.2s ease-out;
  }

  @keyframes fadeIn {
    from {
      opacity: 0;
      transform: translateY(8px);
    }
    to {
      opacity: 1;
      transform: translateY(0);
    }
  }

  .message.user {
    align-self: flex-end;
    background: var(--provider-fill);
    color: var(--provider-on-fill);
    border-bottom-right-radius: 4px;
  }

  .message.assistant {
    align-self: flex-start;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-bottom-left-radius: 4px;
  }

  .message.system {
    align-self: center;
    background: transparent;
    color: var(--fg-muted);
    font-size: 0.85em;
    text-align: center;
    padding: var(--spacing-xs) var(--spacing-sm);
  }

  .message.system.failed {
    padding: var(--spacing-xs) var(--spacing-md);
    border: 1px solid var(--intent-error);
    border-radius: 6px;
    color: var(--tx-error);
    font-size: 1em;
    font-weight: 600;
  }

  /* Inline, as wide as the message: a block would leave the space behind it a line of its own. */
  .message-content .files {
    display: inline-flex;
    width: 100%;
    vertical-align: bottom;
    flex-wrap: wrap;
    gap: 4px;
    margin: 0.4em 0 0;
    padding: 0;
    list-style: none;
    white-space: normal;
  }

  .message-content .files li {
    margin: 0;
    padding: 0 0.5em;
    border: 1px solid currentColor;
    border-radius: 4px;
    font-size: 0.85em;
  }

  .message-content .files li.picture {
    display: flex;
    flex-direction: column;
    max-width: 100%;
    padding: 4px;
    overflow-wrap: anywhere;
  }

  .message-header {
    display: flex;
    justify-content: space-between;
    gap: var(--spacing-sm);
    align-items: center;
    margin-bottom: var(--spacing-xs);
    font-size: 0.75em;
  }

  .message.user .message-header {
    color: inherit;
  }

  .message.assistant .message-header {
    color: var(--fg-muted);
  }

  .role {
    font-weight: 600;
  }

  .message-content {
    word-break: break-word;
    line-height: 1.5;
  }

  .message.user .message-content,
  .markdown-pending {
    white-space: pre-wrap;
  }

  .message-content :global(p) {
    margin: 0.4em 0;
  }

  .message-content :global(p:first-child) {
    margin-top: 0;
  }

  .message-content :global(p:last-child) {
    margin-bottom: 0;
  }

  .message-content :global(h1),
  .message-content :global(h2),
  .message-content :global(h3),
  .message-content :global(h4) {
    margin: 0.6em 0 0.3em;
    line-height: 1.3;
    color: var(--fg-primary);
  }

  .message-content :global(h1) { font-size: 1.3em; }
  .message-content :global(h2) { font-size: 1.15em; }
  .message-content :global(h3) { font-size: 1.05em; }

  .message-content :global(ul),
  .message-content :global(ol) {
    margin: 0.4em 0;
    padding-left: 1.5em;
  }

  .message-content :global(li) {
    margin: 0.15em 0;
  }

  .message-content :global(strong) {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .message-content :global(em) {
    font-style: italic;
  }

  .message-content :global(code) {
    background: var(--bg-tertiary);
    padding: 0.15em 0.4em;
    border-radius: 3px;
    font-family: var(--font-mono);
    font-size: 0.9em;
  }

  .message-content :global(blockquote) {
    border-left: 3px solid var(--provider-accent);
    margin: 0.4em 0;
    padding: 0.2em 0.8em;
    color: var(--fg-muted);
  }

  .message-content :global(hr) {
    border: none;
    border-top: 1px solid var(--border-color);
    margin: 0.6em 0;
  }

  .message-content :global(del) {
    text-decoration: line-through;
    color: var(--fg-muted);
  }

  .message-content :global(.task-list-item) {
    list-style: none;
    margin-left: -1.2em;
  }

  .message-content :global(.task-list-item input[type="checkbox"]) {
    margin-right: 0.4em;
    vertical-align: middle;
    accent-color: var(--provider-accent);
  }

  .message-content :global(.math-display) {
    margin: 0.6em 0;
    overflow-x: auto;
    text-align: center;
  }

  .message-content :global(.math-error) {
    color: var(--tx-error);
  }

  .message-content :global(table) {
    border-collapse: collapse;
    margin: 0.4em 0;
    font-size: 0.9em;
  }

  .message-content :global(th),
  .message-content :global(td) {
    border: 1px solid var(--border-color);
    padding: 0.3em 0.6em;
  }

  .message-content :global(th) {
    background: var(--bg-tertiary);
    font-weight: 600;
  }

  .message-content :global(.code-block) {
    position: relative;
    margin: 0.5em 0;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    overflow: hidden;
  }

  .message-content :global(.code-toolbar) {
    display: flex;
    justify-content: flex-end;
    align-items: center;
    gap: var(--spacing-xs);
    padding: 4px 8px;
    background: color-mix(in srgb, var(--bg-tertiary) 80%, black);
    border-bottom: 1px solid var(--border-color);
  }

  .message-content :global(.code-lang) {
    margin-right: auto;
    font-size: 0.75em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .message-content :global(.code-btn) {
    padding: 2px 8px;
    font-size: 0.75em;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    cursor: pointer;
    transition: all 0.15s;
  }

  .message-content :global(.code-btn:hover) {
    background: var(--bg-hover);
    color: var(--provider-accent);
    border-color: var(--provider-accent);
  }

  .message-content :global(.code-block pre) {
    margin: 0;
    padding: var(--spacing-sm) var(--spacing-md);
    overflow-x: auto;
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.9);
    line-height: 1.4;
  }

  .message-content :global(.code-block code) {
    background: transparent;
    padding: 0;
    border-radius: 0;
    color: var(--fg-primary);
  }

  .cursor {
    display: inline-block;
    animation: blink 1s step-end infinite;
    color: var(--provider-accent);
  }

  @keyframes blink {
    50% {
      opacity: 0;
    }
  }

  .message-usage {
    margin-top: var(--spacing-xs);
    font-size: 0.7em;
    color: var(--fg-muted);
    text-align: right;
    font-family: var(--font-mono);
  }
</style>
