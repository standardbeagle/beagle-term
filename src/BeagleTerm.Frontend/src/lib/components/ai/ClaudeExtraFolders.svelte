<!-- The folders beside its own that Claude may work in (`--add-dir`), on a chat nobody has written in. A change starts Claude again. -->
<script lang="ts">
  import { resolveAgentStartDir } from '$lib/stores/agent-start-dir';

  interface Props {
    folders: string[];
    sessionManagerId?: string;
    /** What a relative path is relative to: the chat's folder. */
    from: string | null | undefined;
    /** @param from Where the keyboard was when the user asked. */
    onChange: (folders: string[], from: Element | null) => void;
  }
  let { folders, sessionManagerId, from, onChange }: Props = $props();

  let typed = $state('');
  let error = $state<string | null>(null);
  let asking = $state(false);

  async function add(e: SubmitEvent) {
    e.preventDefault();
    const path = typed.trim();
    if (!path || asking) return;
    asking = true;
    const at = document.activeElement;
    const dir = await resolveAgentStartDir(sessionManagerId, path, from);
    asking = false;
    if (!dir.ok) { error = dir.error; return; }
    error = null;
    typed = '';
    if (!folders.includes(dir.cwd)) onChange([...folders, dir.cwd], at);
  }
</script>

<form class="extra-folders" data-testid="claude-extra-folders" onsubmit={add}>
  {#each folders as folder (folder)}
    <span class="folder">{folder}
      <button type="button" aria-label={`Remove ${folder}`} title="Remove. Claude starts again without it."
        onclick={() => onChange(folders.filter((f) => f !== folder), document.activeElement)}>✕</button>
    </span>
  {/each}
  <input type="text" bind:value={typed} oninput={() => { error = null; }} aria-label="Another folder for Claude to work in"
    aria-describedby={error ? 'extra-folder-error' : undefined} aria-invalid={error !== null}
    placeholder="Another folder for Claude to work in" spellcheck="false" autocomplete="off" />
  <button type="submit" disabled={asking || !typed.trim()} title="Claude starts again with this folder. What you have typed stays.">Add folder</button>
  {#if error}<span class="error" id="extra-folder-error" role="alert">{error}</span>{/if}
</form>

<style>
  .extra-folders {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: center;
    gap: 0.4rem;
    margin-top: 0.75rem;
    font-size: 0.75rem;
  }

  .folder {
    max-width: 100%;
    overflow-wrap: anywhere;
    color: var(--text-primary);
  }

  input,
  button {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.4rem;
    font-size: 0.75rem;
  }

  input { width: 18rem; max-width: 100%; }
  button { cursor: pointer; }
  button:disabled { cursor: default; }

  .error {
    flex-basis: 100%;
    color: var(--tx-error);
  }
</style>
