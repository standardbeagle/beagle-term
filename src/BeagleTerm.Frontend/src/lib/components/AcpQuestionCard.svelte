<script lang="ts">
  /**
   * An ACP agent's question in the middle of a turn (`elicitation/create`): a form built from the
   * agent's schema, or a link it asks the user to open. Shown where the chat's permission card
   * is, because it blocks the turn the same way; the answer goes back on the same path
   * (`acp:permissionResponse` with `answer`).
   *
   * Three ways out, as the protocol has them: Submit (accept, with the form's values), Decline
   * (the user will not answer) and Cancel (dismissed; the agent goes on without an answer).
   *
   * `/claude` shows its questions with this card too, inside QuestionDialog, with its own wording.
   */
  import type { Snippet } from 'svelte';
  import {
    fieldsOf, ownWords, initialValues, firstProblem, elicitationContent,
    type AcpElicitation, type ElicitationValue
  } from '$lib/utils/acp-elicitation';
  import { openLink } from '$lib/stores/link-open.svelte';
  import { notDeliveredWord } from '$lib/stores/given-list.svelte';

  interface Props {
    elicitation: AcpElicitation;
    /** Stands above the buttons: what answering costs. */
    cost?: Snippet;
    /** Set when the last answer was not delivered. */
    failure?: string;
    /** What the user had filled in, when that answer was not delivered. */
    draft?: Record<string, unknown>;
    onAnswer: (action: 'accept' | 'decline', content?: Record<string, unknown>) => void;
    onCancel: () => void;
    onDismiss?: () => void;
    /** What the form is called, and its sending button. */
    label?: string;
    submitLabel?: string;
    /** False for an asker that knows one way out only: then there is Cancel, and no Decline. */
    canDecline?: boolean;
    /** Enter in a text field sends the answer (Shift+Enter is a new line). */
    enterSends?: boolean;
    /** The sentence for {@link failure}. */
    failureText?: (why: string) => string;
  }

  let { elicitation, cost, failure, draft, onAnswer, onCancel, onDismiss, label = 'The agent is asking', submitLabel = 'Answer',
    canDecline = true, enterSends = false, failureText = notDeliveredWord }: Props = $props();

  const fields = $derived(elicitation.mode === 'form' ? fieldsOf(elicitation) : []);
  // The card is keyed by its request in the parent, so the values start once per question.
  // svelte-ignore state_referenced_locally
  let values = $state<Record<string, ElicitationValue>>({
    ...initialValues(fieldsOf(elicitation)),
    ...(draft as Record<string, ElicitationValue> | undefined)
  });
  let triedSubmit = $state(false);
  const problem = $derived(firstProblem(fields, values));

  function submit(event: Event) {
    event.preventDefault();
    triedSubmit = true;
    if (problem) return;
    onAnswer('accept', elicitationContent(fields, values));
  }

  function toggle(key: string, value: string, on: boolean) {
    const current = Array.isArray(values[key]) ? (values[key] as string[]) : [];
    values[key] = on ? [...current, value] : current.filter((v) => v !== value);
  }

  function handleTextKey(event: KeyboardEvent) {
    if (enterSends && event.key === 'Enter' && !event.shiftKey && !event.isComposing) submit(event);
  }

  function openUrl() {
    if (elicitation.url) void openLink(elicitation.url, {}, 'system');
  }

  /** agy names the field for one's own words "Other" after every question: only its description tells them apart. */
  function nameOf(field: { title: string; description?: string | null }): string {
    return field.description && field.description !== field.title ? `${field.title}. ${field.description}` : field.title;
  }
</script>

<form class="acp-question" data-testid="acp-question" onsubmit={submit} aria-label={label}>
  {#if elicitation.message}<div class="acp-question-title">{elicitation.message}</div>{/if}
  {#if failure}
    <div class="acp-question-failure" role="alert">{failureText(failure)}</div>
  {/if}

  {#if elicitation.mode === 'url'}
    <div class="acp-question-url">
      <span>The agent asks you to open a page on <strong>{elicitation.site}</strong>:</span>
      <code class="acp-question-link" title={elicitation.url}>{elicitation.url}</code>
    </div>
    {@render cost?.()}
    <div class="acp-question-actions">
      <button type="button" class="acp-q-btn primary" onclick={openUrl}>Open page</button>
      <button type="button" class="acp-q-btn" data-testid="acp-question-done" onclick={() => onAnswer('accept')}>Done</button>
      <button type="button" class="acp-q-btn quiet" onclick={() => onAnswer('decline')}>Decline</button>
      <button type="button" class="acp-q-btn quiet" onclick={onCancel}>Cancel</button>
    </div>
  {:else}
    {#each fields as field (field.key)}
      <fieldset class="acp-q-field" data-field={field.key}>
        <legend>{field.title}{#if field.required}<span class="req" aria-hidden="true">{' '}*</span>{/if}</legend>
        {#if field.description && field.description !== field.title}
          <div class="acp-q-desc">{field.description}</div>
        {/if}

        {#if field.kind === 'choice'}
          <div class="acp-q-choices" role="radiogroup" aria-label={field.title}>
            {#each field.choices as choice (choice.value)}
              <label class="acp-q-choice" class:selected={values[field.key] === choice.value} title={choice.description}>
                <input type="radio" name={field.key} value={choice.value}
                  checked={values[field.key] === choice.value}
                  onchange={() => (values[field.key] = choice.value)} />
                <span>{choice.label}</span>
                {#if choice.description}<span class="acp-q-choice-desc">{choice.description}</span>{/if}
              </label>
            {/each}
          </div>
        {:else if field.kind === 'multi'}
          <div class="acp-q-choices">
            {#each field.choices as choice (choice.value)}
              <label class="acp-q-choice" title={choice.description}>
                <input type="checkbox" value={choice.value}
                  checked={Array.isArray(values[field.key]) && (values[field.key] as string[]).includes(choice.value)}
                  onchange={(e) => toggle(field.key, choice.value, (e.currentTarget as HTMLInputElement).checked)} />
                <span>{choice.label}</span>
                {#if choice.description}<span class="acp-q-choice-desc">{choice.description}</span>{/if}
              </label>
            {/each}
          </div>
        {:else if field.kind === 'boolean'}
          <label class="acp-q-choice">
            <input type="checkbox" checked={values[field.key] === true}
              onchange={(e) => (values[field.key] = (e.currentTarget as HTMLInputElement).checked)} />
            <span>Yes</span>
          </label>
        {:else if field.kind === 'number'}
          <input class="acp-q-input" type="number" aria-label={field.title} step={field.integer ? 1 : 'any'} min={field.minimum} max={field.maximum}
            value={values[field.key] ?? ''}
            oninput={(e) => { const raw = (e.currentTarget as HTMLInputElement).value; values[field.key] = raw === '' ? undefined : Number(raw); }} />
        {:else if field.secret}
          <input class="acp-q-input" type="password" aria-label={nameOf(field)} autocomplete="off" value={values[field.key] ?? ''}
            oninput={(e) => (values[field.key] = (e.currentTarget as HTMLInputElement).value)} />
        {:else if field.multiline}
          <textarea class="acp-q-input" rows="2" aria-label={nameOf(field)} value={String(values[field.key] ?? '')} onkeydown={handleTextKey}
            oninput={(e) => (values[field.key] = (e.currentTarget as HTMLTextAreaElement).value)}></textarea>
        {:else}
          <input class="acp-q-input" type="text" aria-label={nameOf(field)} value={values[field.key] ?? ''}
            oninput={(e) => (values[field.key] = (e.currentTarget as HTMLInputElement).value)} />
        {/if}
        {#if 'ownWordsKey' in field && field.ownWordsKey}
          {@const ownKey = field.ownWordsKey}
          <textarea class="acp-q-input" rows="1" aria-label={`${field.title}: your own answer`} placeholder="Or type your own answer..."
            value={String(values[ownKey] ?? '')} onkeydown={handleTextKey}
            oninput={(e) => (values[ownKey] = (e.currentTarget as HTMLTextAreaElement).value)}></textarea>
          {#if field.kind === 'choice' && values[field.key] && ownWords(field, values)}
            <div class="acp-q-desc">Your own answer is sent, not the option.</div>
          {/if}
        {/if}
      </fieldset>
    {/each}

    {@render cost?.()}
    <div class="acp-question-actions">
      {#if triedSubmit && problem}
        <div class="acp-question-failure problem" role="alert" data-testid="acp-question-problem">{problem.message}</div>
      {/if}
      <button type="submit" class="acp-q-btn primary" data-testid="acp-question-submit">{submitLabel}</button>
      {#if canDecline}
        <button type="button" class="acp-q-btn quiet" data-testid="acp-question-decline" onclick={() => onAnswer('decline')}>Decline</button>
      {/if}
      <button type="button" class="acp-q-btn quiet" onclick={onCancel}>Cancel</button>
      {#if failure && onDismiss}
        <button data-panel-close type="button" class="acp-q-btn quiet" title="Close this question without answering" onclick={onDismiss}>Dismiss</button>
      {/if}
    </div>
  {/if}
</form>

<style>
  .acp-question { display: flex; flex-direction: column; gap: var(--spacing-sm); width: 100%; max-height: 50vh; overflow-y: auto; }
  .acp-question-title { font-size: 0.9em; font-weight: 600; color: var(--text-primary); white-space: pre-wrap; }
  .acp-question-failure { font-size: 0.8em; color: var(--tx-error); }
  .acp-question-url { display: flex; flex-direction: column; gap: 4px; font-size: 0.85em; color: var(--fg-secondary); }
  .acp-question-link { font-size: 0.8em; word-break: break-all; color: var(--text-muted); }
  .acp-question-failure.problem { flex-basis: 100%; }
  .acp-q-field { border: none; margin: 0; padding: 0; min-width: 0; display: flex; flex-direction: column; gap: 4px; }
  .acp-q-field legend { font-size: 0.85em; color: var(--fg-secondary); padding: 0; margin-bottom: 2px; }
  .req { color: var(--tx-warn); }
  .acp-q-desc { font-size: 0.75em; color: var(--text-muted); }
  .acp-q-choices { display: flex; flex-wrap: wrap; gap: 6px; }
  .acp-q-choice {
    display: inline-flex; align-items: center; gap: 6px; padding: 4px 10px; cursor: pointer;
    border: 1px solid var(--border-color); border-radius: 4px; background: var(--bg-tertiary);
    font-size: 0.85em; color: var(--text-primary);
  }
  .acp-q-choice.selected { border-color: var(--intent-success, var(--accent-green)); }
  .acp-q-choice-desc { font-size: 0.8em; color: var(--text-muted); }
  .acp-q-input {
    background: var(--bg-tertiary); color: var(--text-primary); border: 1px solid var(--border-color);
    border-radius: 4px; padding: 4px 6px; font: inherit; font-size: 0.85em;
  }
  /* A form taller than its place scrolls under its buttons: how to answer is never out of sight. */
  .acp-question-actions {
    position: sticky; bottom: 0; display: flex; flex-wrap: wrap; gap: var(--spacing-sm); padding-top: var(--spacing-sm);
    background: var(--question-surface, var(--surface-raised));
  }
  .acp-q-btn {
    padding: 6px 14px; border: none; border-radius: 4px; font-size: 0.85em; font-weight: 500; cursor: pointer;
    background-color: var(--bg-tertiary); color: var(--fg-secondary);
  }
  .acp-q-btn.primary { background-color: var(--intent-success, var(--accent-green)); color: var(--bg-primary); }
  .acp-q-btn:hover { filter: brightness(1.1); }
</style>
