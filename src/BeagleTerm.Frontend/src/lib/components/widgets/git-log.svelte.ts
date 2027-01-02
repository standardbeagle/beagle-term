import type { GitClient } from '$lib/stores/git';
import type { GitLogEntry, GitCommitDetail } from './git-status';

/** The commits a git status panel's Log tab lists, and the one unfolded there. Kept while another tab is open. */
export function createGitLog(git: {
  readonly client: GitClient;
  showFeedback: (message: string, type: 'error') => void;
}) {
  let entries = $state<GitLogEntry[]>([]);
  let loading = $state(false);
  let expanded = $state<string | null>(null);
  let details = $state<Map<string, GitCommitDetail>>(new Map());
  let detailLoading = $state<string | null>(null);

  async function load(): Promise<void> {
    loading = true;
    const outcome = await git.client.call<{ commits?: GitLogEntry[] }>('git:log', { count: 15 });
    loading = false;
    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') git.showFeedback(outcome.error.message, 'error');
      return;
    }
    entries = outcome.value.commits ?? [];
  }

  function refresh() {
    expanded = null;
    void load();
  }

  async function toggle(hash: string) {
    if (expanded === hash) {
      expanded = null;
      return;
    }
    expanded = hash;
    if (details.has(hash)) return;

    detailLoading = hash;
    const outcome = await git.client.call<GitCommitDetail>('git:commitDetail', { hash });
    detailLoading = null;
    if (!outcome.ok || !outcome.value.hash) return;
    details = new Map(details).set(outcome.value.hash, outcome.value);
  }

  return {
    get entries() { return entries; },
    get loading() { return loading; },
    get expanded() { return expanded; },
    get details() { return details; },
    get detailLoading() { return detailLoading; },
    load, refresh, toggle
  };
}
