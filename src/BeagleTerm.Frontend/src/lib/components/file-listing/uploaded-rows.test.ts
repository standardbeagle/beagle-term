import { describe, expect, it } from 'vitest';
import type { ObjectData } from '$lib/types';
import { rowsNamed } from './uploaded-rows.svelte';

const at = (path: string) => ({ id: path, path, displayName: path, kind: 'fileInfo', properties: {} }) as unknown as ObjectData;
const paths = (rows: ObjectData[]) => rows.map((r) => r.path);

describe('rowsNamed', () => {
  it('takes the exact name first, and another case only when there is no exact one', () => {
    const both = [at('/d/readme.md'), at('/d/README.md')];
    expect(paths(rowsNamed(both, ['README.md']))).toEqual(['/d/README.md']);
    expect(paths(rowsNamed([at('C:\\d\\README.md')], ['readme.md']))).toEqual(['C:\\d\\README.md']);
  });

  it('names each row once, and leaves out what is not there', () => {
    expect(paths(rowsNamed([at('/d/a b.txt')], ['a b.txt', 'A B.txt', 'gone.txt']))).toEqual(['/d/a b.txt']);
  });
});
