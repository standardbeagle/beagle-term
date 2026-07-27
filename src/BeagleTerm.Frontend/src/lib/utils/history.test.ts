import { describe, it, expect } from 'vitest';
import { computeHistoryNavigation } from './history';
import type { HistoryEntry } from '$lib/types';

function makeHistory(...commands: string[]): HistoryEntry[] {
  return commands.map((command, i) => ({
    index: i,
    command,
    timestamp: new Date().toISOString(),
  }));
}

describe('computeHistoryNavigation', () => {
  const history = makeHistory('cmd-1', 'cmd-2', 'cmd-3');
  // historyIndex starts at history.length (3) = "blank" position

  describe('ArrowUp (direction=up)', () => {
    it('moves to last command from blank position', () => {
      const result = computeHistoryNavigation('up', 3, history);
      expect(result).toEqual({ newIndex: 2, newInput: 'cmd-3' });
    });

    it('moves back through history entries', () => {
      const result = computeHistoryNavigation('up', 2, history);
      expect(result).toEqual({ newIndex: 1, newInput: 'cmd-2' });
    });

    it('stops at oldest entry (index 0)', () => {
      const result = computeHistoryNavigation('up', 0, history);
      expect(result).toEqual({ newIndex: 0, newInput: 'cmd-1' });
    });

    it('does not go below index 0', () => {
      const result = computeHistoryNavigation('up', 0, history);
      expect(result.newIndex).toBeGreaterThanOrEqual(0);
    });
  });

  describe('ArrowDown (direction=down)', () => {
    it('moves forward from a middle entry', () => {
      const result = computeHistoryNavigation('down', 0, history);
      expect(result).toEqual({ newIndex: 1, newInput: 'cmd-2' });
    });

    it('moves forward to the second-to-last entry', () => {
      const result = computeHistoryNavigation('down', 1, history);
      expect(result).toEqual({ newIndex: 2, newInput: 'cmd-3' });
    });

    it('clears input when moving past the last entry', () => {
      const result = computeHistoryNavigation('down', 2, history);
      expect(result).toEqual({ newIndex: 3, newInput: '' });
    });

    it('stays at blank position when already past last entry', () => {
      const result = computeHistoryNavigation('down', 3, history);
      expect(result).toEqual({ newIndex: 3, newInput: '' });
    });
  });

  describe('round-trip navigation', () => {
    it('up then down returns to blank', () => {
      const after_up = computeHistoryNavigation('up', 3, history);
      expect(after_up.newIndex).toBe(2);

      const after_down = computeHistoryNavigation('down', after_up.newIndex, history);
      expect(after_down).toEqual({ newIndex: 3, newInput: '' });
    });

    it('up three times from blank reaches the oldest entry', () => {
      let idx = history.length;
      for (let i = 0; i < 3; i++) {
        ({ newIndex: idx } = computeHistoryNavigation('up', idx, history));
      }
      expect(idx).toBe(0);
    });
  });

  describe('edge cases', () => {
    it('single-entry history: up from blank shows that entry', () => {
      const single = makeHistory('only-cmd');
      const result = computeHistoryNavigation('up', 1, single);
      expect(result).toEqual({ newIndex: 0, newInput: 'only-cmd' });
    });

    it('single-entry history: down from entry clears input', () => {
      const single = makeHistory('only-cmd');
      const result = computeHistoryNavigation('down', 0, single);
      expect(result).toEqual({ newIndex: 1, newInput: '' });
    });

    it('handles empty command strings in history', () => {
      const withEmpty = makeHistory('', 'cmd-2');
      const result = computeHistoryNavigation('up', 2, withEmpty);
      expect(result).toEqual({ newIndex: 1, newInput: 'cmd-2' });
    });
  });
});
