import { describe, it, expect } from 'vitest';
import { entrySelection, moveSelection, selectionAfterRemoval } from './dock-nav';

const ids = ['a', 'b', 'c'];

describe('entrySelection — the card Ctrl+Shift+F lands on', () => {
  it('is the most recently docked card while it is still docked', () => {
    expect(entrySelection(ids, 'b')).toBe('b');
  });

  it('falls back to the last card when the most recent one left the dock', () => {
    expect(entrySelection(ids, 'gone')).toBe('c');
    expect(entrySelection(ids, null)).toBe('c');
  });

  it('is nothing on an empty dock', () => {
    expect(entrySelection([], 'a')).toBeNull();
  });
});

describe('moveSelection — the dock context\'s navigation keys', () => {
  it('walks next and previous, stopping at the ends', () => {
    expect(moveSelection(ids, 'a', 'dock:next')).toBe('b');
    expect(moveSelection(ids, 'c', 'dock:next')).toBe('c');
    expect(moveSelection(ids, 'b', 'dock:prev')).toBe('a');
    expect(moveSelection(ids, 'a', 'dock:prev')).toBe('a');
  });

  it('jumps to the first and last card', () => {
    expect(moveSelection(ids, 'b', 'dock:first')).toBe('a');
    expect(moveSelection(ids, 'b', 'dock:last')).toBe('c');
  });

  it('starts from an end when the selection is no longer docked', () => {
    expect(moveSelection(ids, 'gone', 'dock:next')).toBe('a');
    expect(moveSelection(ids, null, 'dock:prev')).toBe('c');
  });

  it('is nothing on an empty dock', () => {
    expect(moveSelection([], 'a', 'dock:next')).toBeNull();
  });
});

describe('selectionAfterRemoval — where Delete leaves the keyboard', () => {
  it('moves to the next card, else the previous, else nothing', () => {
    expect(selectionAfterRemoval(ids, 'a')).toBe('b');
    expect(selectionAfterRemoval(ids, 'c')).toBe('b');
    expect(selectionAfterRemoval(['a'], 'a')).toBeNull();
  });
});
