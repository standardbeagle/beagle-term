<script lang="ts">
  /** The changes of one commit, to choose what becomes a commit of its own. Only the draft changes here. */
  import { onMount } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { count, extractChanges, fileStatus } from './git-history';
  import type { Plan } from './history-edit';
  import { changesIn, commitOf, idOf, idsOf, type ChangedFile } from './history-split';

  interface Props {
    client: GitClient;
    plan: Plan;
    /** The commit or piece to take apart. */
    name: string;
    /** What it is called, in quotes. */
    subject: string;
    disabled: boolean;
    /** Kept by the view, which can take this panel away for a while. */
    chosen: ReadonlySet<string>;
    message: string;
    onSplit: (files: ChangedFile[], chosen: ReadonlySet<string>, message: string) => void;
    /** The commit to move them into is chosen in the view. */
    onMove: (files: ChangedFile[], chosen: ReadonlySet<string>) => void;
    onClose: () => void;
  }

  let { client, plan, name, subject, disabled, chosen = $bindable(), message = $bindable(), onSplit, onMove, onClose }: Props = $props();
  const id = `split-${crypto.randomUUID()}`;
  /** With more changes than this the files are closed at first. */
  const MANY = 60;

  let files = $state.raw<ChangedFile[] | null>(null);
  let problem = $state<string | null>(null);
  /** Files opened or closed by hand. */
  let toggled = $state.raw<ReadonlySet<number>>(new Set());

  const mine = $derived(files ? changesIn(plan, name, files) : []);
  const taken = $derived(mine.filter((c) => chosen.has(c)));
  const shown = $derived.by(() => {
    const here = new Set(mine);
    return (files ?? []).flatMap((file, at) => {
      const ids = idsOf(files!, at).filter((c) => here.has(c));
      return ids.length ? [{ file, at, ids }] : [];
    });
  });
  const isOpen = (at: number): boolean => toggled.has(at) !== mine.length <= MANY;

  onMount(() => {
    let gone = false;
    void client.call('git:historyChanges', { hash: commitOf(name) }).then((outcome) => {
      if (gone) return;
      const read = outcome.ok ? extractChanges(outcome.value) : null;
      if (read) files = read;
      else problem = outcome.ok ? 'This commit cannot be split here: it is too large, a file name in it is not UTF-8, or git could not read it.' : outcome.error.message;
    });
    return () => { gone = true; };
  });

  function choose(ids: string[], on: boolean): void {
    chosen = new Set(on ? [...chosen, ...ids] : [...chosen].filter((c) => !ids.includes(c)));
  }

  function toggle(at: number): void {
    toggled = new Set(toggled.has(at) ? [...toggled].filter((t) => t !== at) : [...toggled, at]);
  }

  const canSplit = $derived(!disabled && taken.length > 0 && taken.length < mine.length);
  function split(): void {
    if (files && canSplit) onSplit(files, new Set(taken), message);
  }

  /** The commit they go into keeps its own message, so one written here would be lost. */
  const canMove = $derived(canSplit && !message.trim());
  function move(): void {
    if (files && canMove) onMove(files, new Set(taken));
  }

  function onkeydown(event: KeyboardEvent): void {
    const plain = !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey;
    if (event.key === 'Escape') onClose();
    else if (plain && event.key.toLowerCase() === 'm' && !(event.target as Element).matches('textarea')) move();
    else if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) split();
    else return;
    event.preventDefault();
    event.stopPropagation();
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<section class="split" tabindex="-1" aria-labelledby={id} {onkeydown}>
  <h4 {id}>Split {subject}</h4>
  {#if problem}
    <p role="alert">{problem}</p>
  {:else if !files}
    <p class="muted" role="status">Reading its changes…</p>
  {:else if mine.length < 2}
    <p>It has only one change, so there is nothing to split. To move it, fold the whole commit into another one (Shift+F).</p>
  {:else}
    <p class="muted">Choose what goes into a new commit, right before this one, or into another commit. The rest stays here.</p>
    <ul>
      {#each shown as { file, at, ids } (file.path)}
        {@const on = ids.filter((c) => chosen.has(c)).length}
        <li>
          <div class="file">
            <label>
              <input
                type="checkbox"
                {disabled}
                checked={on === ids.length}
                indeterminate={on > 0 && on < ids.length}
                onchange={(e) => choose(ids, e.currentTarget.checked)}
              />
              <code>{file.path}</code>
            </label>
            <span class="muted">{file.parts.length ? count(ids.length, 'change') : `${fileStatus(file.status)}${file.binary ? ', not text' : 'AD'.includes(file.status) ? '' : ', also its type or mode'}: only as a whole`}</span>
            {#if file.parts.length}
              <button type="button" aria-expanded={isOpen(at)} aria-label="{isOpen(at) ? 'Hide' : 'Show'} the changes in {file.path}" onclick={() => toggle(at)}>{isOpen(at) ? 'Hide' : 'Show'}</button>
            {/if}
          </div>
          {#if file.parts.length && isOpen(at)}
            {#each file.parts as part, i}
              {@const change = idOf(at, i)}
              {#if ids.includes(change)}
                <label class="part">
                  <input
                    type="checkbox"
                    {disabled}
                    aria-label="{file.path}, line {part.line}"
                    checked={chosen.has(change)}
                    onchange={(e) => choose([change], e.currentTarget.checked)}
                  />
                  <span class="muted">{part.line}</span>
                  {#if part.text === null}
                    <span class="muted">{count(part.removed, 'line')} removed, {part.added} added: too much to show</span>
                  {:else}
                    <pre>{#each part.text.replace(/\n$/, '').split('\n') as line}<span class={line.startsWith('+') ? 'added' : line.startsWith('-') ? 'removed' : 'muted'}>{line}{'\n'}</span>{/each}</pre>
                  {/if}
                </label>
              {/if}
            {/each}
          {/if}
        </li>
      {/each}
    </ul>
    <label class="message">
      Message of the new commit
      <textarea bind:value={message} rows="2" maxlength="65536" spellcheck="true" placeholder="Empty: the same message" {disabled}></textarea>
    </label>
  {/if}
  <div class="actions">
    {#if mine.length > 1}
      <button type="button" title="Split (Ctrl+Enter)" disabled={!canSplit} onclick={split}>Split</button>
      <button type="button" title="Move to another commit… (M)" disabled={!canMove} onclick={move}>Move to another commit…</button>
      <span class="muted" aria-live="polite">{taken.length === mine.length ? 'Leave at least one change in this commit, or fold all of it into another one (Shift+F).' : `${taken.length} of ${mine.length} changes chosen${canSplit && !canMove ? '. The message is for a new commit: clear it to move them into another one.' : ''}`}</span>
    {/if}
    <button type="button" title="Cancel (Escape)" onclick={onClose}>Cancel</button>
  </div>
</section>

<style>
  .split { display: grid; gap: 4px; margin-bottom: 10px; padding: 6px 8px; background: var(--surface-raised); border-radius: 4px; }
  .split:focus { outline: none; }
  h4, p { margin: 0; font-size: inherit; }
  ul { display: grid; gap: 6px; max-height: 420px; margin: 0; padding: 0; overflow: auto; list-style: none; }
  code { overflow-wrap: anywhere; }
  .muted { color: var(--text-muted); }
  .file { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 8px; }
  .file label { display: inline-flex; align-items: center; gap: 6px; min-width: 0; }
  .part { display: flex; align-items: flex-start; gap: 8px; margin: 2px 0 2px 20px; }
  input { flex: none; margin: 2px 0; }
  .part > .muted:first-of-type { flex: none; min-width: 36px; text-align: right; }
  pre {
    flex: 1;
    min-width: 0;
    max-height: 240px;
    margin: 0;
    overflow: auto;
    background: var(--surface-base);
    border-radius: 4px;
    font-family: var(--font-mono);
  }
  pre span { display: block; width: max-content; min-width: 100%; }
  .added { background: var(--diff-added-bg); }
  .removed { background: var(--diff-removed-bg); }
  .message { display: grid; gap: 2px; }
  textarea {
    box-sizing: border-box;
    width: 100%;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    font-family: var(--font-mono);
    padding: 4px 6px;
    resize: vertical;
  }
  .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  button {
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible, input:focus-visible, textarea:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
