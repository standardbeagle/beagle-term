import { describe, it, expect } from 'vitest';
import { fileTreeReveal, isAncestorOrSelf, revealKey } from './file-tree-reveal.svelte';

describe('reveal in file tree', () => {
  it('opens only the directories on the way to the file', () => {
    expect(isAncestorOrSelf('/w/proj', '/w/proj/src/a.ts')).toBe(true);
    expect(isAncestorOrSelf('/w/proj/src', '/w/proj/src/a.ts')).toBe(true);
    expect(isAncestorOrSelf('/w/proj/src/a.ts', '/w/proj/src/a.ts')).toBe(true);
    expect(isAncestorOrSelf('/w/pro', '/w/proj/src/a.ts')).toBe(false);
    expect(isAncestorOrSelf('/w/proj/lib', '/w/proj/src/a.ts')).toBe(false);
    expect(isAncestorOrSelf('/', '/etc/hosts')).toBe(true);
    expect(isAncestorOrSelf('C:\\w\\proj', 'C:/w/proj/a.ts')).toBe(true);
    expect(revealKey('/w/proj/')).toBe('/w/proj');
  });

  it('one request at a time; settling an older one leaves the newer', () => {
    const first = fileTreeReveal.reveal('sm-1', '/w/a.ts');
    const second = fileTreeReveal.reveal('sm-1', '/w/b.ts');
    fileTreeReveal.settle(first);
    expect(fileTreeReveal.current?.path).toBe('/w/b.ts');
    fileTreeReveal.settle(second);
    expect(fileTreeReveal.current).toBeNull();
  });
});
