/**
 * What another part of the app adds under a post's body: a component, shown in the one post card (PostCard), for the
 * posts it says it is for. A feature registers its own when it loads; the card asks here and never names one — the
 * in-process form of a plugin's UI contribution point (docs/design/plugin-architecture.md), like `review-homes`.
 *
 * A contribution only renders and acts through its own feature's stores; it decides nothing about the post itself.
 */
import type { Component } from 'svelte';
import type { Post } from '$lib/stores/post-model';

export interface PostExtra {
  /** Whether this post is one it adds to (by its key, category, …). */
  matches: (post: Post) => boolean;
  component: Component<{ post: Post }>;
}

const extras = new Map<string, PostExtra>();

/** Registers a contribution under `id` (a second one under the same id replaces it); the returned function removes it. */
export function registerPostExtra(id: string, extra: PostExtra): () => void {
  extras.set(id, extra);
  return () => {
    if (extras.get(id) === extra) extras.delete(id);
  };
}

/** The contributions for a post, in registration order. */
export function postExtrasFor(post: Post): Component<{ post: Post }>[] {
  const out: Component<{ post: Post }>[] = [];
  for (const e of extras.values()) {
    try {
      if (e.matches(post)) out.push(e.component);
    } catch {
      // A contribution that cannot judge a post adds nothing to it.
    }
  }
  return out;
}
