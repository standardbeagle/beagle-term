/**
 * Push in the rebase preview: its words, and what became of the last one. That is kept apart from the component, which
 * goes when a draft gets an edit or a proposal is looked at, also while a push runs.
 */
import type { GitClient } from '$lib/stores/git';
import { count, type HistoryPreview, type RemoteCopy } from './git-history';

export interface PushOutcome {
  branch: string;
  head: string;
  name: string;
  remote: string;
  /** Null when it was pushed. */
  problem: string | null;
  gitSaid: string | null;
  fetch: boolean;
}

export class Pusher {
  working = $state(false);
  private last = $state.raw<PushOutcome | null>(null);

  /** What became of the last push of this branch: a problem until it is closed, a success while nothing has changed since. */
  outcomeFor(p: HistoryPreview): PushOutcome | null {
    if (this.last?.branch !== p.branch) return null;
    return this.last.problem !== null || (this.last.head === p.head && !p.remoteCopy) ? this.last : null;
  }

  close(): void { this.last = null; }

  async push(client: GitClient, p: HistoryPreview, copy: RemoteCopy): Promise<void> {
    if (this.working || !p.branch || !p.head) return;
    // Taken now: when the answer comes, the view can show something else.
    const sent = { branch: p.branch, head: p.head, name: copy.name, tip: copy.tip };
    const about = { branch: p.branch, head: p.head, name: copy.name, remote: copy.remote };
    this.working = true;
    this.last = null;
    const outcome = await client.call<Record<string, unknown>>('git:historyPush', sent);
    this.working = false;
    if (!outcome.ok) {
      this.last = { ...about, problem: `${outcome.error.message} It is not certain whether it was pushed. Fetch to see.`, gitSaid: null, fetch: true };
      return;
    }
    const refusal = typeof outcome.value.refusal === 'string' ? outcome.value.refusal : '';
    this.last = {
      ...about, problem: refusal ? pushRefusalText(refusal, about.name) : null,
      gitSaid: (typeof outcome.value.message === 'string' && outcome.value.message) || null,
      fetch: ['remote-moved', 'outcome-unknown', 'pushed-with-problem', 'not-there'].includes(refusal),
    };
  }

  async fetch(client: GitClient, about: PushOutcome): Promise<void> {
    if (this.working) return;
    this.working = true;
    const outcome = await client.call('git:fetch', { remote: about.remote });
    this.working = false;
    this.last = outcome.ok ? null : { ...about, problem: 'The fetch failed.', gitSaid: outcome.error.message, fetch: true };
  }
}

export function pushText(c: RemoteCopy): string {
  const here = c.adds ? `Your branch has ${count(c.adds, 'commit')} that ${c.name} does not have.` : '';
  const there = c.replaces ? `${c.name} still has ${c.isShallow ? 'at least ' : ''}${count(c.replaces, 'commit')} that your branch does not have now.` : '';
  return [here, there].filter(Boolean).join(' ');
}

/** A push that takes commits off the remote branch says so on the button. */
export const pushLabel = (c: RemoteCopy): string =>
  c.replaces ? `Push, and replace ${c.isShallow ? 'at least ' : ''}${count(c.replaces, 'commit')} on ${c.name}` : `Push to ${c.name}`;

/** What has to be answered before the push, or null when the commits it replaces are only the user's earlier ones. */
export function pushConfirm(c: RemoteCopy): string | null {
  if (!c.replaces) return null;
  const them = c.unseen === 1 ? 'it' : 'them';
  return [
    c.unseen ? `BeagleTerm does not know ${c.unseen} of the commits from your branch here. Someone else may have pushed ${them}, and the push takes ${them} off ${c.name}.` : '',
    c.isShallow ? `This clone does not have the whole history, so ${c.name} can have more commits than you see here. The push takes those off too.` : '',
    c.isDefault ? `${c.name} is the main branch of this project. Everyone who has its commits will have to sort out their copy.` : '',
  ].filter(Boolean).join(' ') || null;
}

export function pushRefusalText(refusal: string, name: string): string {
  switch (refusal) {
    case 'branch-moved': return 'Nothing was pushed: your branch has changed since. Look at it again.';
    case 'remote-moved': return `Nothing was pushed: ${name} is not where you saw it. Fetch to see what is new there. If the branch was deleted there, run git fetch --prune.`;
    case 'pushed-with-problem': return `It was pushed to ${name}, but then something went wrong. Fetch to see it here.`;
    case 'git-refused': return 'Nothing was pushed.';
    case 'not-there': return `git failed, and ${name} was still where you saw it right afterwards.`;
    // Also a word this window does not know.
    default: return 'It is not certain whether it was pushed. Fetch to see.';
  }
}
