/**
 * Every text colour an agent chat declares, read from its components' own styles, on the surfaces a chat draws on: 4.5:1 in every
 * built-in theme. A rule that sets a background is measured on that one. The agent's own colours are agent-accent.test.ts's.
 */
import { describe, expect, it } from 'vitest';
import { readdirSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';
import { classicDarkTheme } from './themes/classic-dark';
import { classicLightTheme } from './themes/classic-light';
import { over, ratio, resolver } from '../../test-setup/theme-colors';

const COMPONENTS = fileURLToPath(new URL('../components/', import.meta.url));
const FILES = [
  ...readdirSync(COMPONENTS + 'ai').filter((f) => f.endsWith('.svelte')).map((f) => 'ai/' + f),
  ...['AiChat', 'ClaudeChat', 'AcpChat', 'ClaudeSettingControls', 'AcpSettingControls', 'AcpPermissionControl', 'AcpPermissionCard',
    'AcpQuestionCard', 'QuestionDialog', 'PermissionDialog', 'ApprovalCard', 'ChatPlaceChip', 'AgentStatsStrip'].map((f) => f + '.svelte')
];
const SURFACES = ['--surface-base', '--surface-raised', '--surface-overlay'];

interface Rule { file: string; selector: string; get: (property: string) => string | undefined }

const rules: Rule[] = FILES.flatMap((file) => {
  const style = /<style>([\s\S]*)<\/style>/.exec(readFileSync(COMPONENTS + file, 'utf8'))?.[1].replace(/\/\*[\s\S]*?\*\//g, '') ?? '';
  return [...style.matchAll(/([^{}]+)\{([^{}]*)\}/g)].map(([, selector, body]) => ({
    file,
    selector: selector.trim().replace(/\s+/g, ' '),
    get: (property: string) => new RegExp(`(?:^|[\\s;])${property}:\\s*([^;]+)`).exec(body)?.[1].trim()
  }));
});

/** What cannot be used has no text to read, and a caret or a tick is no text. */
const NOT_TEXT = /disabled|::before|::after|\.cursor|\.glyph/;
/** Colours that are not the theme's: the agent's (agent-accent.test.ts), or whatever stands around. */
const NOT_OURS = /--provider-|^inherit$|^currentColor$|^unset$/i;

const texts = rules.filter((r) => { const c = r.get('color'); return c && !NOT_OURS.test(c) && !NOT_TEXT.test(r.selector); });

it('finds the chat\'s styles', () => {
  expect(texts.length).toBeGreaterThan(60);
});

it('dims no text by making it see-through', () => {
  const dimmed = rules.filter((r) => { const o = r.get('opacity'); return o && Number(o) > 0 && Number(o) < 1 && !NOT_TEXT.test(r.selector); });
  expect(dimmed.map((r) => `${r.file}: ${r.selector}`)).toEqual([]);
});

describe.each([darkTheme, lightTheme, classicDarkTheme, classicLightTheme])('a chat\'s text in the $label theme', (theme) => {
  it('reads at 4.5:1 or better', () => {
    const color = resolver(theme);
    const low: string[] = [];
    for (const r of texts) {
      const own = r.get('background-color') ?? r.get('background');
      const drawn = own && !NOT_OURS.test(own) && !/^(none|transparent)$|gradient/.test(own) ? own : null;
      if (own && !drawn && NOT_OURS.test(own)) continue;
      const surfaces = SURFACES.map((s) => (drawn ? over(color(drawn), color(s)) : color(s)));
      const worst = Math.min(...surfaces.map((s) => ratio(color(r.get('color')!), s)));
      if (worst < 4.5) low.push(`${worst.toFixed(2)} ${r.file}: ${r.selector} { color: ${r.get('color')}${drawn ? `; background: ${drawn}` : ''} }`);
    }
    expect(low).toEqual([]);
  });
});
