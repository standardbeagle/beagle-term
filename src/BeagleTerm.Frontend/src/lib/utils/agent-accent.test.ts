import { describe, it, expect } from 'vitest';
import { agentAccent, contrast, HEADER_TINT, mix, parseColor } from './agent-accent';
import { agentFace, KNOWN_AGENTS } from './dock-identity';
import { darkTheme } from '$lib/theme/themes/dark';
import { lightTheme } from '$lib/theme/themes/light';
import { classicDarkTheme } from '$lib/theme/themes/classic-dark';
import { classicLightTheme } from '$lib/theme/themes/classic-light';

const agents = [...KNOWN_AGENTS, 'frobnicator', 'zork', 'my-agent'];

describe.each([darkTheme, lightTheme, classicDarkTheme, classicLightTheme])('a chat in the $label theme', ({ tokens }) => {
  it.each(agents)('%s reads at 4.5:1 or better', (agent) => {
    const color = agentFace(agent).color;
    const a = agentAccent(color, tokens);
    const ink = parseColor(a.ink);
    for (const slot of ['surface-base', 'surface-raised', 'surface-overlay', 'surface-hover'] as const)
      expect(contrast(ink, parseColor(tokens[slot])), `text on ${slot}`).toBeGreaterThanOrEqual(4.5);
    const header = mix(ink, parseColor(tokens['surface-overlay']), HEADER_TINT);
    expect(contrast(ink, header), 'title on the header').toBeGreaterThanOrEqual(4.5);
    expect(contrast(parseColor(a.onFill), parseColor(a.fill)), 'text on a button').toBeGreaterThanOrEqual(4.5);
    expect(contrast(parseColor(a.onFill), parseColor(a.fillHover)), 'text on a button under the pointer').toBeGreaterThanOrEqual(4.5);
    const tile = mix(parseColor(color), parseColor(tokens['surface-overlay']), 0.22);
    expect(contrast(parseColor(tokens['text-primary']), tile), 'letters on the tile').toBeGreaterThanOrEqual(4.5);
  });
});

it('fills with the agent\'s own colour, and leaves a hue that already reads alone', () => {
  expect(agentAccent('#d97757', darkTheme.tokens).fill).toBe('#d97757');
  expect(agentAccent('#ffffff', darkTheme.tokens).ink).toBe('#ffffff');
});

it('reads the made-up faces\' hsl()', () => {
  expect(parseColor('hsl(0 100% 50%)')).toEqual([255, 0, 0]);
  expect(parseColor('hsl(210 55% 50%)')).toEqual([57, 128, 198]);
});
