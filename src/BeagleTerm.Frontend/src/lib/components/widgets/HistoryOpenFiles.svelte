<script lang="ts">
  /** The changed files that are not committed, and the commit each goes into. Only the draft changes here. */
  import type { GitClient } from '$lib/stores/git';
  import { count, fileStatus, type OpenFile } from './git-history';
  import type { Chosen } from './history-edit';
  import HistoryOpenChanges from './HistoryOpenChanges.svelte';

  interface Props {
    client: GitClient;
    files: OpenFile[];
    /** How many there are; the host does not send them all. */
    total: number;
    /** The selected commit, or null without one that can take a file. */
    target: string | null;
    /** What a commit is called; null when it is dropped. */
    subject: (hash: string) => string | null;
    disabled: boolean;
    /** The host can take some of a file's changes. */
    canChoose: boolean;
    /** Without `chosen` the whole file. */
    onPut: (path: string, into: string | null, chosen?: Chosen | null) => void;
  }

  let { client, files, total, target, subject, disabled, canChoose, onPut }: Props = $props();
  const id = `open-files-${crypto.randomUUID()}`;
  const SHOWN = 6;
  let all = $state(false);
  /** The file whose changes are being chosen. */
  let open = $state<string | null>(null);
  let list = $state<HTMLElement>();

  const PROBLEMS: Record<string, string> = {
    'staged-in-part': 'staged in part: stage all of it or none first',
    conflict: 'in conflict',
    submodule: 'a submodule, or a repository of its own',
    'file-and-folder': 'a file where a folder was, or the reverse: commit it with git first',
    'outside-sparse': 'outside your sparse checkout, or git is older than 2.41 and cannot tell',
    unreadable: 'git cannot read it',
  };

  /** The button that opened it has the focus again. */
  function close(path: string): void {
    open = null;
    [...(list?.querySelectorAll<HTMLElement>('[aria-expanded]') ?? [])].find((b) => b.getAttribute('aria-label') === `Choose changes of ${path}`)?.focus();
  }
</script>

<section aria-labelledby={id}>
  <h4 {id}>Not committed</h4>
  <p class="why">{target ? `Put a changed file into “${subject(target)}”, as if you had changed it there.` : 'Choose a commit to put a changed file into it.'}</p>
  <ul bind:this={list}>
    {#each all ? files : files.slice(0, SHOWN) as file (file.path)}
      {@const into = file.into && subject(file.into)}
      <li>
        <span class="status">{file.status === '?' ? 'new' : fileStatus(file.status)}</span> <code>{file.path}</code>
        {#if file.problem && file.problem !== 'saved-again'}
          <span class="why">{PROBLEMS[file.problem] ?? 'cannot go into a commit here'}</span>
        {:else}
          {#if file.problem}
            <span role="alert">was saved again, or committed in part, since you chose {count(file.parts?.length ?? 0, 'of its changes', 'of its changes')}. None of it goes in until you choose again.</span>
          {:else if file.into}
            <span>{!into ? 'stays uncommitted, because its commit is dropped' : file.parts && !file.all ? `${count(file.parts.length, 'change goes', 'changes go')} into “${into}”, the rest stays uncommitted` : `goes into “${into}”`}</span>
          {/if}
          {#if canChoose && file.status === 'M'}
            <button type="button" {disabled} aria-expanded={open === file.path} aria-label="Choose changes of {file.path}" onclick={() => (open = open === file.path ? null : file.path)}>Choose changes…</button>
          {/if}
          {#if target && (target !== file.into || (file.parts && !file.all))}
            <button type="button" class="put" class:next={!file.into} {disabled} aria-label="Put {file.parts ? 'all of ' : ''}{file.path} into {subject(target)}" title="U goes to the first file" onclick={() => onPut(file.path, target)}>{file.parts ? 'Put all of it into this commit' : 'Put into this commit'}</button>
          {/if}
          {#if file.into}
            <button type="button" {disabled} aria-label="Leave {file.path} uncommitted" onclick={() => onPut(file.path, null)}>Leave uncommitted</button>
          {/if}
          {#if open === file.path && canChoose && file.status === 'M'}
            <HistoryOpenChanges
              {client}
              {file}
              target={target && subject(target)}
              {disabled}
              onPut={(chosen) => { close(file.path); onPut(file.path, target, chosen); }}
              onClose={() => close(file.path)}
            />
          {/if}
        {/if}
      </li>
    {/each}
    {#if (all || files.length <= SHOWN) && total > files.length}<li>and {total - files.length} more</li>{/if}
  </ul>
  {#if files.length > SHOWN}
    <button type="button" aria-expanded={all} onclick={() => (all = !all)}>{all ? 'Show fewer' : `Show all ${files.length}`}</button>
  {/if}
</section>

<style>
  section { margin: 0 0 10px; }
  h4 { margin: 0 0 4px; font-size: inherit; }
  p { margin: 0 0 4px; }
  ul { margin: 0; padding: 0; list-style: none; }
  li { display: flex; flex-wrap: wrap; gap: 4px 8px; align-items: baseline; padding: 2px 0; }
  code { overflow-wrap: anywhere; }
  .why, .status { color: var(--text-muted); }
  button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
