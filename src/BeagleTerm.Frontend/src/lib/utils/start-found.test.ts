import { describe, it, expect } from 'vitest';
import { detailOf, lineFor, markOf, noteFor, type StartEntry, type StartSource } from './start-found';

const entry = (over: Partial<StartEntry>): StartEntry => ({ id: 'x', source: 'ssh', name: 'n', ...over });
const source = (over: Partial<StartSource>): StartSource => ({ id: 'wsl', state: 'found', ...over });

describe('what a source says for itself', () => {
  it('never says nothing was found when it could not look', () => {
    expect(noteFor(source({ state: 'timedOut' }))).toEqual({ source: 'wsl', text: 'Checking WSL took too long.', retry: true });
    expect(noteFor(source({ id: 'agents', state: 'failed' }))).toEqual({ source: 'agents', text: 'Could not check coding agents.', retry: true });
  });

  it('says it is looking, that there is no WSL distro, and that there are no agents', () => {
    expect(noteFor(source({ state: 'pending' }))?.text).toBe('Checking WSL...');
    expect(noteFor(source({ state: 'nothing', reason: 'no-distro' }))?.text)
      .toBe('No WSL distro is installed. You can use Windows folders now, and distros appear here once you install them.');
    expect(noteFor(source({ id: 'agents', state: 'nothing' }))?.text)
      .toBe('No coding agents found. BeagleTerm works with claude, codex, gemini, and others once you install them. It does not install any itself.');
  });

  it('is silent where the rows say it all, and where there is nothing worth a line', () => {
    expect(noteFor(source({}))).toBeNull();
    expect(noteFor(source({ state: 'nothing' }))).toBeNull();
    expect(noteFor(source({ id: 'ssh', state: 'nothing' }))).toBeNull();
    expect(noteFor(source({ id: 'ssh', truncated: true }))?.text).toBe('More results were found for SSH hosts than are listed here.');
  });
});

describe('a row', () => {
  it('starts with the line a person would type', () => {
    expect(lineFor(entry({ command: 'claude' }))).toBe('claude');
    expect(lineFor(entry({ uri: 'wsl://Ubuntu-24.04' }))).toBe('/wsl Ubuntu-24.04');
    expect(lineFor(entry({ uri: 'workspace://build' }))).toBe('/workspace build');
  });

  it('shows its fact and its mark', () => {
    expect(detailOf(entry({ address: '192.0.2.7' }))).toBe('SSH · 192.0.2.7');
    expect(detailOf(entry({}))).toBe('SSH');
    expect(detailOf(entry({ source: 'powershell', version: '7.5.4' }))).toBe('7.5.4');
    expect(['powershell', 'wsl', 'ssh', 'agents'].map((s) => markOf(entry({ source: s })))).toEqual(['PS', 'WSL', 'SSH', 'AI']);
  });
});
