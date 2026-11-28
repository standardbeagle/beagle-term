import { describe, it, expect } from 'vitest';
import { REPORT_ONLY_WINDOW_OPTIONS } from './window-options';

describe('window options', () => {
  it('enables exactly the three size reports xterm.js implements', () => {
    expect(Object.keys(REPORT_ONLY_WINDOW_OPTIONS).sort()).toEqual(
      ['getCellSizePixels', 'getWinSizeChars', 'getWinSizePixels']
    );
    expect(Object.values(REPORT_ONLY_WINDOW_OPTIONS).every((v) => v === true)).toBe(true);
  });

  it('never enables an option that moves, resizes or reads back the title', () => {
    const acting = ['restoreWin', 'minimizeWin', 'setWinPosition', 'setWinSizePixels', 'raiseWin', 'lowerWin',
      'refreshWin', 'setWinSizeChars', 'maximizeWin', 'fullscreenWin', 'setWinLines', 'getWinTitle',
      'getIconTitle', 'pushTitle', 'popTitle', 'getWinState', 'getWinPosition'];
    for (const key of acting) expect(key in REPORT_ONLY_WINDOW_OPTIONS).toBe(false);
  });

  it('cannot be changed at runtime', () => {
    expect(Object.isFrozen(REPORT_ONLY_WINDOW_OPTIONS)).toBe(true);
  });
});
