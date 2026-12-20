import { describe, expect, it } from 'vitest';
import type { Component } from 'svelte';
import { postExtrasFor, registerPostExtra } from './post-extras';
import type { Post } from '$lib/stores/post-model';

const post = (key: string | null) => ({ key }) as unknown as Post;
const A = (() => {}) as unknown as Component<{ post: Post }>;
const B = (() => {}) as unknown as Component<{ post: Post }>;

describe('post extras', () => {
  it('gives a post the contributions that match it, and none once removed', () => {
    const offA = registerPostExtra('a', { matches: (p) => p.key === 'x', component: A });
    const offB = registerPostExtra('b', { matches: () => { throw new Error('bad'); }, component: B });
    expect(postExtrasFor(post('x'))).toEqual([A]);
    expect(postExtrasFor(post('y'))).toEqual([]);
    offA();
    offB();
    expect(postExtrasFor(post('x'))).toEqual([]);
  });
});
