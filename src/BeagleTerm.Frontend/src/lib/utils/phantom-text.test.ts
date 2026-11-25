import { describe, it, expect } from 'vitest';
import { computePhantomSuffix } from './phantom-text';

describe('computePhantomSuffix', () => {
  it('continues a typed command name', () => {
    expect(computePhantomSuffix('Get-Chi', 7, 0, 7, 'Get-ChildItem')).toBe('ldItem');
  });

  it('continues regardless of the typed case', () => {
    expect(computePhantomSuffix('get-chi', 7, 0, 7, 'Get-ChildItem')).toBe('ldItem');
  });

  it('continues an argument after earlier words', () => {
    expect(computePhantomSuffix('Get-ChildItem -Rec', 18, 14, 4, '-Recurse')).toBe('urse');
  });

  it('draws nothing for a completion that rewrites the typed token', () => {
    // The offset bug: the old slice-at-caret rule drew "BeagleTerm\" after "cd src/Be".
    expect(computePhantomSuffix('cd src/Be', 9, 3, 6, '.\\src\\BeagleTerm\\')).toBe('');
    expect(computePhantomSuffix('cd my doc', 9, 3, 6, "'My Documents'")).toBe('');
  });

  it('draws nothing when the caret is not at the end', () => {
    expect(computePhantomSuffix('Get-Chi | x', 7, 0, 7, 'Get-ChildItem')).toBe('');
    expect(computePhantomSuffix('Get-Chi', 3, 0, 7, 'Get-ChildItem')).toBe('');
  });

  it('draws nothing when the replaced range stops short of the end', () => {
    expect(computePhantomSuffix('Get-Chi x', 9, 0, 7, 'Get-ChildItem')).toBe('');
  });

  it('draws nothing when the completion adds nothing', () => {
    expect(computePhantomSuffix('ls', 2, 0, 2, 'ls')).toBe('');
    expect(computePhantomSuffix('ls', 2, 0, 2, 'l')).toBe('');
  });

  it('continues an empty token (completion after a space)', () => {
    expect(computePhantomSuffix('Get-ChildItem ', 14, 14, 0, '-Path')).toBe('-Path');
  });

  it('rejects nonsense ranges', () => {
    expect(computePhantomSuffix('abc', 3, -1, 3, 'abcd')).toBe('');
    expect(computePhantomSuffix('abc', 3, 0, 9, 'abcd')).toBe('');
  });
});
