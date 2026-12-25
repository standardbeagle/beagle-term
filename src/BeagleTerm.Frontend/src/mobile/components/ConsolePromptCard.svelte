<script lang="ts">
  /**
   * A PowerShell console command's prompt, answered from the phone (`console-prompt.ts`): its message, a field per
   * value it asks (a masked one is a password input), or a button per choice. Drawn in the inbox row of the host
   * notice that names it and above the terminals; the first answer from any client wins, and the notice leaving the
   * feed takes this card away everywhere.
   *
   * A masked value lives in this component only until it is sent (cleared on send, success or not), and goes only to
   * `/api/prompt/answer` beside a fresh Face ID / fingerprint assertion — never over the socket, never into a post.
   */
  import type { Post } from '$lib/stores/post-model';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import { choiceLabel, endedWords, initialValues, type ConsolePromptEnded, type ConsolePromptWire } from '../console-prompt';

  interface Props {
    store: MobileInboxStore;
    post: Post;
  }

  let { store, post }: Props = $props();

  let prompt = $state<ConsolePromptWire | null>(null);
  let ended = $state<ConsolePromptEnded | null>(null);
  let loadError = $state<string | null>(null);
  let values = $state<Record<string, string>>({});
  let picked = $state<number[]>([]);
  let canType = $state<boolean | null>(null);
  let loaded = $state(false);

  const status = $derived(store.rowStatus(`post:${post.id}`));
  const busy = $derived(status?.busy === true);

  let loadedFor = '';
  $effect(() => {
    const key = `${post.id}|${post.updatedAt}`;
    if (loadedFor === key) return;
    loadedFor = key;
    void load();
  });

  $effect(() => {
    void store.deviceScopes().then((s) => (canType = s.includes('terminal'))).catch(() => (canType = false));
  });

  async function load(): Promise<void> {
    const r = await store.promptGet(post);
    loadError = r.error;
    ended = r.ended;
    if (r.prompt && r.prompt.promptId !== prompt?.promptId) {
      values = initialValues(r.prompt);
      picked = r.prompt.defaultChoices?.slice() ?? [];
    }
    prompt = r.prompt;
    loaded = true;
  }

  async function submit(): Promise<void> {
    if (!prompt) return;
    const answer = prompt.kind === 'choice' ? { choices: picked.slice() } : { values: { ...values } };
    // Nothing typed stays here once it is on its way: a masked value is gone from this page whatever happens next.
    if (prompt.kind !== 'choice') values = Object.fromEntries(prompt.fields.map((f) => [f.name, f.secure ? '' : values[f.name] ?? '']));
    const error = await store.answerPrompt(post, prompt, answer);
    if (error === null) await load();
  }

  async function choose(i: number): Promise<void> {
    if (!prompt) return;
    if (prompt.multipleChoice) {
      picked = picked.includes(i) ? picked.filter((x) => x !== i) : [...picked, i];
      return;
    }
    picked = [i];
    await submit();
  }

  async function cancel(): Promise<void> {
    if (!prompt) return;
    await store.answerPrompt(post, prompt, 'cancel');
    await load();
  }

  // An empty answer is an answer (Read-Host takes Enter): only a choice prompt needs something picked.
  const filled = $derived(!!prompt && prompt.kind !== 'choice');
</script>

<div class="console-prompt" data-testid="mobile-console-prompt" data-prompt-id={prompt?.promptId}>
  {#if status?.settled}
    <p class="settled" data-testid="mobile-console-prompt-settled">{status.settled}</p>
  {:else if !prompt}
    <!-- Not open and no ending on record: the daemon that asked it is gone (its command with it). -->
    <p class="note">{loadError ?? (ended ? endedWords(ended) : loaded ? 'This prompt is no longer waiting for an answer.' : 'Loading…')}</p>
  {:else}
    {#if prompt.caption}<p class="caption">{prompt.caption}</p>{/if}
    {#if prompt.message}<p class="message">{prompt.message}</p>{/if}

    {#if canType === false}
      <p class="note" data-testid="mobile-console-prompt-scope">Answering a shell’s prompt needs Full terminal for this phone. Turn it on in Settings › Remote access on your computer, or answer it there.</p>
    {:else if prompt.kind === 'choice'}
      <div class="choices" role={prompt.multipleChoice ? 'group' : 'radiogroup'} aria-label="Choices">
        {#each prompt.choices ?? [] as c, i (i)}
          <button type="button" class="act" role={prompt.multipleChoice ? 'checkbox' : 'radio'} aria-checked={picked.includes(i)}
            data-style={prompt.defaultChoices?.includes(i) ? 'primary' : undefined} disabled={busy}
            title={c.helpMessage ?? undefined} onclick={() => void choose(i)} data-testid="mobile-console-prompt-choice">{choiceLabel(c.label)}</button>
        {/each}
      </div>
      {#if prompt.multipleChoice}
        <div class="actions">
          <button type="button" class="act" data-style="primary" disabled={busy || !picked.length} onclick={() => void submit()}>Send</button>
        </div>
      {/if}
    {:else}
      <form class="fields" onsubmit={(e) => { e.preventDefault(); void submit(); }}>
        {#each prompt.fields as f (f.name)}
          <label class="field">
            <span class="label">{f.label || f.name}{#if f.secure}<span class="secure">{' '}(hidden)</span>{/if}</span>
            {#if f.secure}
              <input type="password" autocomplete="off" autocapitalize="off" spellcheck="false" disabled={busy}
                bind:value={values[f.name]} data-testid="mobile-console-prompt-secret" />
            {:else if f.isList}
              <textarea rows="3" disabled={busy} bind:value={values[f.name]} placeholder="One per line" data-testid="mobile-console-prompt-field"></textarea>
            {:else}
              <input type="text" autocomplete="off" autocapitalize="off" disabled={busy} bind:value={values[f.name]}
                data-testid="mobile-console-prompt-field" />
            {/if}
            {#if f.helpMessage}<span class="help">{f.helpMessage}</span>{/if}
          </label>
        {/each}
        <div class="actions">
          <button type="submit" class="act" data-style="primary" disabled={busy || !filled} data-testid="mobile-console-prompt-send">
            {prompt.sensitive ? 'Send (Face ID)' : 'Send'}
          </button>
        </div>
      </form>
    {/if}
    {#if canType !== false}
      <div class="actions">
        <button type="button" class="act" disabled={busy} onclick={() => void cancel()} data-testid="mobile-console-prompt-cancel">Cancel the command</button>
      </div>
    {/if}
    {#if prompt.sensitive && canType !== false}
      <p class="note">A secret: sent only after Face ID or your fingerprint, and never shown or kept.</p>
    {/if}
  {/if}
</div>

<style>
  .console-prompt {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .caption {
    margin: 0;
    font-weight: 600;
  }

  .message {
    margin: 0;
    white-space: pre-wrap;
  }

  .fields {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .field {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  .field input,
  .field textarea {
    font: inherit;
    font-size: 16px;
    padding: 10px 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--text-primary);
  }

  .label {
    font-size: 14px;
  }

  .secure,
  .help,
  .note {
    color: var(--text-muted);
    font-size: 13px;
  }

  .note,
  .settled {
    margin: 0;
  }

  .choices,
  .actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .act {
    min-height: 44px;
    padding: 0 14px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
  }

  .act[data-style='primary'] {
    background: var(--accent, var(--intent-info));
    border-color: transparent;
    color: var(--text-on-accent, #fff);
  }

  .act:disabled {
    opacity: 0.5;
  }
</style>
