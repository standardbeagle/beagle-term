import type { TokenMap } from './slots';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';
import { classicDarkTheme } from './themes/classic-dark';
import { classicLightTheme } from './themes/classic-light';

export type Appearance = 'dark' | 'light';

export interface Theme {
  id: string;
  label: string;
  appearance: Appearance;
  tokens: TokenMap;
}

// The defaults first: `system` resolves to the first theme of each appearance (themeByAppearance).
export const THEMES: Theme[] = [darkTheme, lightTheme, classicDarkTheme, classicLightTheme];

export function themeById(id: string): Theme | undefined {
  return THEMES.find((t) => t.id === id);
}

export function themeByAppearance(appearance: Appearance): Theme {
  return THEMES.find((t) => t.appearance === appearance) ?? darkTheme;
}
