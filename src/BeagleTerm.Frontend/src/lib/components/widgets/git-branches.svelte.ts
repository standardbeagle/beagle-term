import { tick } from 'svelte';
import type { GitClient } from '$lib/stores/git';
import type { GitBranchEntry } from './git-status';
import { refNameProblem } from './git-ops';

/** The branches a git status panel's Branches tab lists, and its form for a new one. Kept while another tab is open. */
export function createGitBranches(git: {
  readonly client: GitClient;
  showFeedback: (message: string, type: 'error') => void;
}) {
  let list = $state<GitBranchEntry[]>([]);
  let loading = $state(false);
  let showRemote = $state(false);

  // New-branch form (Branches tab). `newBase` empty means HEAD.
  let formOpen = $state(false);
  let newName = $state('');
  let newBase = $state('');
  const newProblem = $derived(newName ? refNameProblem(newName) : null);
  let nameInput = $state<HTMLInputElement | null>(null);
  const local = $derived(list.filter(b => !b.isRemote));
  const remote = $derived(list.filter(b => b.isRemote));

  async function load(all: boolean): Promise<void> {
    loading = true;
    const outcome = await git.client.call<{ branches?: GitBranchEntry[] }>('git:branches', { all });
    loading = false;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') git.showFeedback(outcome.error.message, 'error');
      return;
    }
    list = outcome.value.branches ?? [];
  }

  function refresh() {
    void load(showRemote);
  }

  async function openForm(base: string) {
    if (list.length === 0) void load(showRemote);
    formOpen = true;
    newBase = base;
    await tick();
    nameInput?.focus();
  }

  function closeForm() {
    newName = '';
    newBase = '';
    formOpen = false;
  }

  return {
    get list() { return list; },
    get local() { return local; },
    get remote() { return remote; },
    get loading() { return loading; },
    get showRemote() { return showRemote; },
    set showRemote(value) { showRemote = value; },
    get formOpen() { return formOpen; },
    set formOpen(value) { formOpen = value; },
    get newName() { return newName; },
    set newName(value) { newName = value; },
    get newBase() { return newBase; },
    set newBase(value) { newBase = value; },
    get newProblem() { return newProblem; },
    get nameInput() { return nameInput; },
    set nameInput(value) { nameInput = value; },
    load, refresh, openForm, closeForm
  };
}
