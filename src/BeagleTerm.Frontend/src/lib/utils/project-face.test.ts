import { describe, expect, it } from 'vitest';
import { projectFace, PROJECT_HUES } from './project-face';

describe('projectFace', () => {
  it('is the same for a project wherever it is drawn', () => {
    expect(projectFace('storefront')).toEqual(projectFace(' Storefront '));
    expect(projectFace('storefront').mark).toMatch(/^[A-Z][a-z0-9]?$/);
  });

  it('never gives two projects the same letters, and each keeps its own', () => {
    const first = projectFace('harbour').mark;
    const second = projectFace('hazelnut').mark;
    expect(first).toBe('Ha');
    expect(second).toBe('Hz');
    expect(projectFace('harbour').mark).toBe(first);
    expect(projectFace('hazelnut').mark).toBe(second);
  });

  it('spreads projects over the hues', () => {
    const names = ['ledger', 'storefront', 'mapkit', 'dev-setup', 'storyteller', 'proj-manage', 'atlas', 'web-api', 'agnt', 'track'];
    expect(new Set(names.map((n) => projectFace(n).color)).size).toBeGreaterThanOrEqual(5);
  });

  it('never takes a colour that means a state: amber, green or red', () => {
    for (const h of PROJECT_HUES) expect(h >= 170 && h <= 335).toBe(true);
  });
});
