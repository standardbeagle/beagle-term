import { describe, expect, it } from 'vitest';
import { osc133Kind, pickPromptLine } from './shell-marks';

describe('shell marks', () => {
  it('reads the OSC 133 kind, ignoring options after it', () => {
    expect(osc133Kind('A')).toBe('A');
    expect(osc133Kind('D;0')).toBe('D');
    expect(osc133Kind('A;cl=m')).toBe('A');
    expect(osc133Kind('Z')).toBeUndefined();
    expect(osc133Kind('')).toBeUndefined();
  });
  it('jumps to the nearest prompt strictly above or below the viewport top', () => {
    const lines = [40, 5, 20];
    expect(pickPromptLine(lines, 20, 'up')).toBe(5);
    expect(pickPromptLine(lines, 20, 'down')).toBe(40);
    expect(pickPromptLine(lines, 21, 'up')).toBe(20);
  });
  it('is undefined when there is nothing further that way', () => {
    expect(pickPromptLine([5, 20], 5, 'up')).toBeUndefined();
    expect(pickPromptLine([5, 20], 20, 'down')).toBeUndefined();
    expect(pickPromptLine([], 0, 'down')).toBeUndefined();
  });
});
