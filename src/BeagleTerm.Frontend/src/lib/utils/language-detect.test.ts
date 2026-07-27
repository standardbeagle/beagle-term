import { describe, it, expect } from 'vitest';
import { getLanguageName } from './language-detect';

describe('getLanguageName', () => {
  it('identifies JavaScript files', () => {
    expect(getLanguageName('app.js')).toBe('JavaScript');
    expect(getLanguageName('module.mjs')).toBe('JavaScript');
    expect(getLanguageName('module.cjs')).toBe('JavaScript');
  });

  it('identifies TypeScript files', () => {
    expect(getLanguageName('main.ts')).toBe('TypeScript');
    expect(getLanguageName('module.mts')).toBe('TypeScript');
  });

  it('identifies JSX and TSX', () => {
    expect(getLanguageName('App.jsx')).toBe('JSX');
    expect(getLanguageName('App.tsx')).toBe('TSX');
  });

  it('identifies Python files', () => {
    expect(getLanguageName('script.py')).toBe('Python');
  });

  it('identifies web files', () => {
    expect(getLanguageName('index.html')).toBe('HTML');
    expect(getLanguageName('style.css')).toBe('CSS');
    expect(getLanguageName('data.json')).toBe('JSON');
  });

  it('identifies Svelte files', () => {
    expect(getLanguageName('App.svelte')).toBe('Svelte');
  });

  it('identifies systems languages', () => {
    expect(getLanguageName('main.rs')).toBe('Rust');
    expect(getLanguageName('main.go')).toBe('Go');
    expect(getLanguageName('main.c')).toBe('C');
    expect(getLanguageName('main.cpp')).toBe('C++');
    expect(getLanguageName('Program.cs')).toBe('C#');
    expect(getLanguageName('App.java')).toBe('Java');
  });

  it('identifies config files', () => {
    expect(getLanguageName('config.yaml')).toBe('YAML');
    expect(getLanguageName('config.yml')).toBe('YAML');
    expect(getLanguageName('config.toml')).toBe('TOML');
    expect(getLanguageName('settings.ini')).toBe('Config');
  });

  it('identifies shell scripts', () => {
    expect(getLanguageName('setup.sh')).toBe('Bash');
    expect(getLanguageName('profile.zsh')).toBe('Zsh');
    expect(getLanguageName('script.ps1')).toBe('PowerShell');
  });

  it('identifies markdown', () => {
    expect(getLanguageName('README.md')).toBe('Markdown');
    expect(getLanguageName('guide.markdown')).toBe('Markdown');
  });

  it('identifies special files by base name', () => {
    expect(getLanguageName('/path/to/Dockerfile')).toBe('Dockerfile');
    expect(getLanguageName('/path/to/Makefile')).toBe('Makefile');
  });

  it('returns Text for unknown extensions', () => {
    expect(getLanguageName('file.xyz')).toBe('Text');
    expect(getLanguageName('unknown')).toBe('Text');
  });
});
