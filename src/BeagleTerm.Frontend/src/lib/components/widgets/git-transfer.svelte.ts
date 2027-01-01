/**
 * The fetch, pull or push that a git panel is running, one at a time.
 *
 * It can go on for an hour, and the panel's components go whenever the user looks at another desktop or tab. So it
 * lives as long as the panel's client does: who comes back sees it still running, can cancel it, and is told how it
 * ended. Closing or freezing the panel ends no transfer; only Cancel does.
 */
import type { GitClient } from '$lib/stores/git';

export type TransferKind = 'fetch' | 'pull' | 'push';

export interface RunningTransfer {
  kind: TransferKind;
  startedAt: number;
  /** False while a pull merges: that is never stopped halfway. */
  cancellable: boolean;
}

export interface EndedTransfer {
  message: string;
  type: 'success' | 'error' | 'info';
}

const DONE: Record<TransferKind, string> = { fetch: 'Fetched', pull: 'Pulled', push: 'Pushed' };
const CANCELLED: Record<TransferKind, string> = {
  fetch: 'Fetch cancelled',
  pull: 'Pull cancelled',
  // Git may have been stopped between the remote's taking it and its saying so.
  push: 'Push cancelled. The remote may already have it.'
};

type Reply = { success?: boolean; error?: string };

export class GitTransfer {
  running = $state.raw<RunningTransfer | null>(null);
  /** How the last one ended, until a panel has shown it. */
  ended = $state.raw<EndedTransfer | null>(null);
  #abort: AbortController | null = null;
  readonly #client: GitClient;

  constructor(client: GitClient) {
    this.#client = client;
  }

  async start(kind: TransferKind): Promise<void> {
    if (this.running) return;
    const abort = (this.#abort = new AbortController());
    this.running = { kind, startedAt: Date.now(), cancellable: true };
    this.ended = null;
    let ended: EndedTransfer | null = null;
    try {
      ended = await this.#run(kind, abort.signal);
    } finally {
      this.running = null;
      this.ended = ended;
    }
  }

  cancel(): void {
    if (this.running?.cancellable) this.#abort?.abort();
  }

  /** The last one's end, once. */
  takeEnded(): EndedTransfer | null {
    const ended = this.ended;
    this.ended = null;
    return ended;
  }

  async #run(kind: TransferKind, signal: AbortSignal): Promise<EndedTransfer> {
    if (kind === 'push') return (await this.#call(kind, 'git:push', {}, signal)) ?? { message: 'Pushed successfully', type: 'success' };
    // A pull downloads first, on its own: that is the part that takes long, holds up no commit and can be cancelled.
    const failed = await this.#call(kind, 'git:fetch', kind === 'fetch' ? { prune: true } : {}, signal);
    if (failed) return failed;
    if (kind === 'pull') {
      if (signal.aborted) return { message: CANCELLED.pull, type: 'info' };
      this.running = this.running && { ...this.running, cancellable: false };
      // A signal nobody aborts: a pull is finished also when the panel was frozen or closed meanwhile.
      const merge = await this.#call(kind, 'git:pull', {}, new AbortController().signal);
      if (merge) return merge;
    }
    return { message: `${DONE[kind]} successfully`, type: 'success' };
  }

  /** Null when it went well. */
  async #call(kind: TransferKind, method: string, params: Record<string, unknown>, signal: AbortSignal): Promise<EndedTransfer | null> {
    const outcome = await this.#client.call<Reply>(method, params, { signal });
    if (!outcome.ok) {
      if (signal.aborted) return { message: CANCELLED[kind], type: 'info' };
      return { message: outcome.error.message, type: 'error' };
    }
    return outcome.value.success ? null : { message: outcome.value.error ?? `${kind[0].toUpperCase()}${kind.slice(1)} failed`, type: 'error' };
  }
}

const transfers = new WeakMap<GitClient, GitTransfer>();

/** The transfers of the panel that owns `client`. */
export function gitTransferOf(client: GitClient): GitTransfer {
  let transfer = transfers.get(client);
  if (!transfer) transfers.set(client, (transfer = new GitTransfer(client)));
  return transfer;
}
