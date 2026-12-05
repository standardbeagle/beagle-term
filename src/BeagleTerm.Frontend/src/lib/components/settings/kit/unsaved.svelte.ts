/**
 * Unsaved edits on the Settings screen. Scalar settings apply as you change them, so the only
 * thing that can be lost is a half-filled item editor (a new secret with its value typed in).
 * Each open editor registers here; the screen asks before anything would throw that away —
 * closing, Escape outside the editor, switching category. (A backdrop click does not close the
 * screen at all.)
 */
import { SvelteMap } from 'svelte/reactivity';

export interface UnsavedSource {
  /** What is being edited, for the prompt: "the new secret", "OPENAI_API_KEY". */
  label: () => string;
  dirty: () => boolean;
  discard: () => void;
}

const sources = new SvelteMap<symbol, UnsavedSource>();

export const unsaved = {
  /** Register an editor; returns the function that unregisters it. */
  register(source: UnsavedSource): () => void {
    const key = Symbol('unsaved');
    sources.set(key, source);
    return () => sources.delete(key);
  },

  /** The label of the first editor holding changes, or null when nothing would be lost. */
  get pending(): string | null {
    for (const s of sources.values()) if (s.dirty()) return s.label();
    return null;
  },

  discardAll(): void {
    for (const s of [...sources.values()]) s.discard();
  },
};
