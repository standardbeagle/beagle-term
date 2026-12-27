<script lang="ts">
  /** The changed files that are not committed, and the commit each goes into. Only the draft changes here. */
  import { fileStatus, type OpenFile } from './git-history';

  interface Props {
    files: OpenFile[];
    /** How many there are; the host does not send them all. */
    total: number;
    /** The selected commit, or null without one that can take a file. */
    target: string | null;
    /** What a commit is called; null when it is dropped. */
    subject: (hash: string) => string | null;
    disabled: boolean;
    onPut: (path: string, into: string | null) => void;
  }

  let { files, total, target, subject, disabled, onPut }: Props = $props();
  const id = `open-files-${crypto.randomUUID()}`;
  const SHOWN = 6;
  let all = $state(false);

  const PROBLEMS: Record<string, string> = {
    'staged-in-part': 'staged in part: stage all of it or none first',
    conflict: 'in conflict',
    submodule: 'a submodule, or a repository of its own',
    'file-and-folder': 'a file where a folder was, or the reverse: commit it with git first',
    'outside-sparse': 'outside your sparse checkout, or git is older than 2.41 and cannot tell',
    unreadable: 'git cannot read it',
  };
</script>

<section aria-labelledby={id}>
  <h4 {id}>Not committed</h4>
  <p class="why">{target ? `Put a changed file into “${subject(target)}”, as if you had changed it there.` : 'Choose a commit to put a changed file into it.'}</p>
  <ul>
    {#each all ? files : files.slice(0, SHOWN) as file (file.path)}
      {@const into = file.into && subject(file.into)}
      <li>
        <span class="status">{file.status === '?' ? 'new' : fileStatus(file.status)}</span> <code>{file.path}</code>
        {#if file.problem}
          <span class="why">{PROBLEMS[file.problem] ?? 'cannot go into a commit here'}</span>
        {:else}
          {#if file.into}<span>{into ? `goes into “${into}”` : 'stays uncommitted, because its commit is dropped'}</span>{/if}
          {#if target && target !== file.into}
            <button type="button" class="put" class:next={!file.into} {disabled} aria-label="Put {file.path} into {subject(target)}" title="U goes to the first file" onclick={() => onPut(file.path, target)}>Put into this commit</button>
          {/if}
          {#if file.into}
            <button type="button" {disabled} aria-label="Leave {file.path} uncommitted" onclick={() => onPut(file.path, null)}>Leave uncommitted</button>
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
