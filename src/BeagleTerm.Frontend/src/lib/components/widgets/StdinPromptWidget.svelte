<script lang="ts">
  import { send } from '$lib/stores/messages';
  import { neverSent } from '$lib/stores/late-delivery';
  import { extractPromptData, canSubmit, buildInputPayload, getDisplayPrompt } from '$lib/utils/stdin-prompt';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const promptData = $derived(extractPromptData(data));
  const processId = $derived(promptData.processId);
  const displayPrompt = $derived(getDisplayPrompt(promptData.promptText));

  let inputValue = $state('');

  function handleSubmit() {
    if (!canSubmit(processId, inputValue)) return;
    // Not sent (the page's link is down): what was typed stays in the box.
    if (neverSent(send('pty:input', buildInputPayload(processId, inputValue)))) return;
    inputValue = '';
  }
</script>

<div class="widget stdin-prompt">
  <div class="prompt-header">
    <span class="prompt-icon">&#x270E;</span>
    <span class="prompt-text">{displayPrompt}</span>
  </div>
  <form class="input-form" onsubmit={(e) => { e.preventDefault(); handleSubmit(); }}>
    <input
      type="text"
      class="prompt-input"
      bind:value={inputValue}
      aria-label={displayPrompt}
      placeholder="Type your response..."
    />
    <button type="submit" class="send-btn">Send</button>
  </form>
</div>

<style>
  .stdin-prompt {
    border: 1px solid var(--obj-process);
    border-radius: 6px;
    padding: 8px 12px;
    background-color: color-mix(in srgb, var(--obj-process) 5%, var(--bg-primary));
  }

  .prompt-header {
    display: flex;
    align-items: center;
    gap: 6px;
    margin-bottom: 6px;
  }

  .prompt-icon {
    color: var(--obj-process);
  }

  .prompt-text {
    font-size: 0.85em;
    color: var(--fg-primary);
    font-weight: 500;
  }

  .input-form {
    display: flex;
    gap: 6px;
  }

  .prompt-input {
    flex: 1;
    padding: 4px 8px;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 0.85em;
  }

  .prompt-input:focus {
    outline: none;
    border-color: var(--obj-process);
  }

  .send-btn {
    padding: 4px 12px;
    background-color: var(--obj-process);
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.8em;
    cursor: pointer;
    font-weight: 500;
  }

  .send-btn:hover {
    opacity: 0.9;
  }
</style>
