/**
 * Where a project's info lines come from (spec v11 §6.6): a registry of run-line sources the Projects
 * store reads. Core registers the check runs (`utils/check-run-lines.ts`); a feature that is not core
 * registers its own from its own code. The store and the lens never name a source: each line carries
 * its own `open()`, label and hint.
 *
 * Keyed by id, so registering again (a hot reload) replaces rather than duplicates.
 */
import type { RunLine } from '$lib/utils/project-runs';

/** What a source may ask of the Projects store while it lists its lines. */
export interface RunLineContext {
  /**
   * The project key a path on a host is in, by the lens's own rules — undefined while the host has
   * not said (it is asked; the lines are listed again when it answers), null when it is in none.
   */
  projectKeyOf(hostKey: string | null, path: string): string | null | undefined;
}

export interface RunLineSource {
  /** Unique; also each line's `source`. */
  id: string;
  /**
   * The runs to show, each with its project key or repository name. Read inside the Projects store's
   * derivation, so whatever reactive state it reads re-lists it.
   */
  lines(ctx: RunLineContext): RunLine[];
  /** Called while a Projects lens is shown; returns its release. For a source that must be fed. */
  start?(): () => void;
}

let sources = $state<RunLineSource[]>([]);

export const runLineSources = {
  get all(): readonly RunLineSource[] {
    return sources;
  },
  /** Adds (or replaces) a source; returns its removal. */
  register(source: RunLineSource): () => void {
    sources = [...sources.filter((s) => s.id !== source.id), source];
    return () => {
      sources = sources.filter((s) => s !== source);
    };
  }
};
