/**
 * The edited plan of one view: shown at once, saved on the host one edit after another, and answered
 * by the next preview. The host refuses an edit made on an older state than its own, so two windows on
 * one branch never overwrite each other silently.
 */
import type { GitClient } from '$lib/stores/git';
import { extractDraft, type HistoryDraft, type HistoryPreview } from './git-history';
import type { Edit, Plan } from './history-edit';

type Job = { edit: Edit } | { by: number } | { to: number };

/** What is shown until a preview knows it. `version` is null while it is being saved. */
interface Ahead { branch: string | null; plan: Plan; names: string[]; at: number; version: number | null; plannable: boolean }

export interface Refusal { mine: Edit | null }

export class DraftEditor {
  #ahead = $state.raw<Ahead | null>(null);
  #queue: Job[] = [];
  #running = false;
  #last: { branch: string | null; version: number } | null = null;
  /** The draft changed elsewhere first; `mine` is what this view had wanted. */
  refused = $state.raw<Refusal | null>(null);
  error = $state<string | null>(null);
  /** The latest edit that `error` kept from being saved: a written message must not be lost with it. */
  unsaved = $state.raw<Edit | null>(null);

  private readonly client: () => GitClient;
  private readonly preview: () => HistoryPreview | null;
  private readonly reload: () => void;
  private readonly outdate: () => void;

  /** The local state, while the preview does not have it yet. */
  readonly #shown = $derived.by(() => {
    const p = this.#now();
    const a = this.#ahead;
    if (!a || !p?.draft || a.branch !== p.branch) return null;
    return a.version === null || p.draft.version < a.version ? a : null;
  });

  readonly plan = $derived<Plan>(this.#shown?.plan ?? this.#now()?.plan ?? { steps: [], dropped: [], messages: {} });
  readonly names = $derived<string[]>(this.#shown?.names ?? this.#now()?.draft?.names ?? []);
  readonly at = $derived<number>(this.#shown?.at ?? this.#now()?.draft?.at ?? 0);
  readonly updating = $derived(this.#shown !== null);
  /** Not while going back or forward: the plan to edit is the host's to say. */
  readonly editable = $derived(!!this.#now()?.draft && (this.#shown?.plannable ?? true));

  /**
   * `reload`: something was saved, ask for the result. `outdate`: a result asked for before now no longer fits.
   */
  constructor(client: () => GitClient, preview: () => HistoryPreview | null, reload: () => void, outdate: () => void) {
    this.client = client;
    this.preview = preview;
    this.reload = reload;
    this.outdate = outdate;
  }

  #now(): HistoryPreview | null { return this.preview(); }

  /** Whether a preview that arrived by itself is not older than what was saved here. */
  accepts(next: HistoryPreview | null): boolean {
    if (this.#running) return false;
    return !next?.draft || !this.#last || next.branch !== this.#last.branch || next.draft.version >= this.#last.version;
  }

  edit(edit: Edit): void {
    if (!this.editable) return;
    const names = [...this.names.slice(0, this.at), edit.name];
    this.#start({ edit }, { plan: edit.plan, names, at: names.length, plannable: true });
  }

  /** One step back (-1) or forward (1) through the edits. */
  go(by: 1 | -1): void {
    const at = this.at + by;
    if (this.preview()?.draft && at >= 0 && at <= this.names.length) this.#leave({ by }, at);
  }

  goTo(at: number): void {
    if (this.preview()?.draft && at !== this.at) this.#leave({ to: at }, at);
  }

  #leave(job: Job, at: number): void {
    this.#start(job, { plan: this.plan, names: this.names, at, plannable: false });
  }

  #start(job: Job, next: Omit<Ahead, 'branch' | 'version'>): void {
    const p = this.preview()!;
    const from: HistoryDraft = { version: this.#shown?.version ?? p.draft!.version, at: this.at, names: this.names, gone: 0 };
    this.refused = null;
    this.error = null;
    this.unsaved = null;
    this.outdate();
    this.#ahead = { ...next, branch: p.branch, version: null };
    this.#queue.push(job);
    if (!this.#running) void this.#save(p.branch, from);
  }

  async #save(branch: string | null, draft: HistoryDraft): Promise<void> {
    this.#running = true;
    try {
      for (let job = this.#queue.shift(); job; job = this.#queue.shift()) {
        const at = 'edit' in job ? 0 : 'by' in job ? draft.at + job.by : job.to;
        const [method, params] = 'edit' in job
          ? ['git:historyEdit', {
            name: job.edit.name, steps: job.edit.plan.steps, dropped: job.edit.plan.dropped,
            messages: Object.entries(job.edit.plan.messages).map(([hash, text]) => ({ hash, text })),
            // Also when there are none: a host keeps the ones it has when a window does not know about them.
            answers: job.edit.plan.answers ?? [],
            // Without `whole` such a host takes it that this window does not know about chosen changes, and keeps those it has.
            uncommitted: (job.edit.plan.uncommitted ?? []).map((u) => (u.parts || !this.preview()?.canPutParts ? u : { ...u, whole: true })),
            splits: job.edit.plan.splits ?? [],
          }]
          : ['git:historyGoTo', { at }];
        const outcome = await this.client().call<{ accepted?: boolean; draft?: unknown }>(
          method as string, { ...(params as object), version: draft.version, ...(branch === null ? {} : { branch }) });
        const reply = outcome.ok ? extractDraft(outcome.value.draft) : null;
        // Every later edit was made on top of this one, so the latest is the whole of what was wanted.
        const mine = [job, ...this.#queue].filter((j) => 'edit' in j).at(-1)?.edit ?? null;
        if (!reply) {
          this.unsaved = mine;
          this.#queue = [];
          this.#ahead = null;
          this.error = outcome.ok ? 'The host did not keep this edit.' : outcome.error.message;
          return;
        }
        draft = reply;
        this.#last = { branch, version: draft.version };
        if (outcome.ok && outcome.value.accepted !== true) {
          this.refused = { mine };
          this.#queue = [];
          this.#ahead = null;
          return;
        }
      }
      if (this.#ahead) this.#ahead = { ...this.#ahead, names: draft.names, at: draft.at, version: draft.version };
    } finally {
      this.#running = false;
      this.reload();
    }
  }
}
