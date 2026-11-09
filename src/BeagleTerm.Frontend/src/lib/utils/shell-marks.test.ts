import { describe, expect, it } from 'vitest';
import { osc133ExitCode, osc133Kind, pickPromptLine } from './shell-marks';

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

describe('osc133ExitCode', () => {
  it('reads the status of a finished command', () => {
    expect(osc133ExitCode('D;0')).toBe(0);
    expect(osc133ExitCode('D;127')).toBe(127);
    expect(osc133ExitCode('D;2;aid=1')).toBe(2);
  });
  it('accepts the statuses the emulator accepts: above 255, negative, NTSTATUS-sized', () => {
    expect(osc133ExitCode('D;300')).toBe(300);
    expect(osc133ExitCode('D;-1')).toBe(-1);
    expect(osc133ExitCode('D;3221225786')).toBe(3221225786);
  });
  it('gives nothing for D without a status or for other kinds and junk', () => {
    expect(osc133ExitCode('D')).toBeUndefined();
    expect(osc133ExitCode('A;0')).toBeUndefined();
    expect(osc133ExitCode('D;x')).toBeUndefined();
    expect(osc133ExitCode('D; 1')).toBeUndefined();
    expect(osc133ExitCode('D;+1')).toBeUndefined();
    expect(osc133ExitCode('D;99999999999')).toBeUndefined();
  });
});
