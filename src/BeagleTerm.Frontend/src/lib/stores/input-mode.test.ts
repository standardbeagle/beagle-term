import { describe, it, expect } from 'vitest';
import { modeFor } from './input-mode.svelte';

describe('input mode follows the last input, not the hardware', () => {
  it('a touch switches to touch; a mouse or pen switches back; anything else keeps it', () => {
    expect(modeFor('touch', 'pointer')).toBe('touch');
    expect(modeFor('mouse', 'touch')).toBe('pointer');
    expect(modeFor('pen', 'touch')).toBe('pointer');
    expect(modeFor('', 'touch')).toBe('touch');
  });
});
