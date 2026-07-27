import type { TokenMap } from './slots';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';

export type Appearance = 'dark' | 'light';

export interface Theme {
  id: string;
  label: string;
  appearance: Appearance;
  tokens: TokenMap;
}

export const THEMES: Theme[] = [darkTheme, lightTheme];

export function themeById(id: string): Theme | undefined {
  return THEMES.find((t) => t.id === id);
}

export function themeByAppearance(appearance: Appearance): Theme {
  return THEMES.find((t) => t.appearance === appearance) ?? darkTheme;
}
