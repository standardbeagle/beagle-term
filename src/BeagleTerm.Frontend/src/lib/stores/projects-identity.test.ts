import { describe, it, expect } from 'vitest';
import type { RepoIdentity } from '$lib/types';
import { identityOf } from './projects.svelte';

const repo = (root: string) => ({ state: 'repo', root, mainRoot: root }) as RepoIdentity;
const known = (...roots: string[]) => roots.map((root) => ({ root, repo: repo(root) }));

describe('the repository a path is in', () => {
  it('is the deepest known one around it, also where the host said an outer one before', () => {
    expect(identityOf('/home/me/app/src', known('/home/me', '/home/me/app'), repo('/home/me'))?.root).toBe('/home/me/app');
  });

  it('is the one a link leads to, not the one the link lies in', () => {
    expect(identityOf('/home/me/app', known('/home/me', '/disk/app'), repo('/disk/app'))?.root).toBe('/disk/app');
  });

  it('is what the host said where no known one is around it', () => {
    expect(identityOf('/w/x', known('/home/me'), { state: 'none' } as RepoIdentity)?.state).toBe('none');
  });
});
