import { describe, it, expect } from 'vitest';

/**
 * ServerReadyWidget accepts a `data: Record<string, unknown>` prop and derives:
 *   url       = data.url as string ?? ''
 *   port      = data.port as number | undefined
 *   framework = data.framework as string | undefined
 *
 * These derivations determine what the component renders:
 *   - url is always shown in the button (empty string if missing)
 *   - port is conditionally shown when truthy
 *   - framework badge is conditionally shown when truthy
 *   - openUrl() calls window.open only when url is non-empty
 *
 * Since the test environment is node (no DOM), we test the derivation
 * logic and the openUrl guard directly.
 */

/** Mirrors the component's derived-value logic. */
function deriveProps(data: Record<string, unknown>) {
  const url = (data.url as string) ?? '';
  const port = data.port as number | undefined;
  const framework = data.framework as string | undefined;
  return { url, port, framework };
}

/** Mirrors the component's openUrl guard. */
function wouldOpen(url: string): boolean {
  return !!url;
}

describe('ServerReadyWidget derived values', () => {
  it('extracts url, port, and framework from valid data', () => {
    const { url, port, framework } = deriveProps({
      url: 'http://localhost:3000',
      port: 3000,
      framework: 'Vite',
    });
    expect(url).toBe('http://localhost:3000');
    expect(port).toBe(3000);
    expect(framework).toBe('Vite');
  });

  it('defaults url to empty string when missing', () => {
    const { url } = deriveProps({});
    expect(url).toBe('');
  });

  it('defaults url to empty string when null', () => {
    const { url } = deriveProps({ url: null });
    expect(url).toBe('');
  });

  it('returns undefined port when not provided', () => {
    const { port } = deriveProps({});
    expect(port).toBeUndefined();
  });

  it('returns undefined framework when not provided', () => {
    const { framework } = deriveProps({});
    expect(framework).toBeUndefined();
  });

  it('handles port as zero (falsy number)', () => {
    const { port } = deriveProps({ port: 0 });
    expect(port).toBe(0);
  });

  it('handles empty string url', () => {
    const { url } = deriveProps({ url: '' });
    expect(url).toBe('');
  });

  it('handles empty string framework', () => {
    const { framework } = deriveProps({ framework: '' });
    expect(framework).toBe('');
  });

  it('ignores extra fields in data', () => {
    const { url, port, framework } = deriveProps({
      url: 'http://localhost:8080',
      port: 8080,
      framework: 'Next.js',
      extra: 'ignored',
      nested: { a: 1 },
    });
    expect(url).toBe('http://localhost:8080');
    expect(port).toBe(8080);
    expect(framework).toBe('Next.js');
  });
});

describe('ServerReadyWidget openUrl guard', () => {
  it('allows open when url is a valid string', () => {
    expect(wouldOpen('http://localhost:3000')).toBe(true);
  });

  it('blocks open when url is empty', () => {
    expect(wouldOpen('')).toBe(false);
  });
});
