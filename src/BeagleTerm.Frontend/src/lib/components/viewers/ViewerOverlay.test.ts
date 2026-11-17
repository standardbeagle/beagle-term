import { describe, it, expect } from 'vitest';
import { resolveViewer, buildSessionFileUrl, iframeSandbox } from './viewer-routing';

/**
 * Unit tests for ViewerOverlay viewer routing logic.
 *
 * Tests the resolveViewer function which maps backend viewerType + mimeType + filePath
 * to the viewer approach: 'tree' for structured data, 'iframe' for browser-native
 * rendering, or 'external' for OS shell fallback.
 */

describe('resolveViewer', () => {
  // --- text viewerType: tree for structured data ---

  it('routes .json files to tree viewer', () => {
    expect(resolveViewer('text', 'application/json', 'data.json')).toBe('tree');
  });

  it('routes .yaml files to tree viewer', () => {
    expect(resolveViewer('text', 'text/yaml', 'config.yaml')).toBe('tree');
  });

  it('routes .yml files to tree viewer', () => {
    expect(resolveViewer('text', 'text/yaml', 'docker-compose.yml')).toBe('tree');
  });

  it('routes .xml files to tree viewer', () => {
    expect(resolveViewer('text', 'application/xml', 'page.xml')).toBe('tree');
  });

  it('routes .jsonl to tree viewer', () => {
    expect(resolveViewer('text', 'application/json', 'events.jsonl')).toBe('tree');
  });

  it('routes .xsd to tree viewer', () => {
    expect(resolveViewer('text', 'application/xml', 'schema.xsd')).toBe('tree');
  });

  // --- text viewerType: iframe for plain text ---

  it('routes plain text files to iframe', () => {
    expect(resolveViewer('text', 'text/plain', 'readme.txt')).toBe('iframe');
  });

  it('routes .ts files to iframe', () => {
    expect(resolveViewer('text', 'application/typescript', 'index.ts')).toBe('iframe');
  });

  it('routes .md files to the Markdown viewer (rendered, with a raw toggle)', () => {
    expect(resolveViewer('text', 'text/markdown', 'README.md')).toBe('markdown');
  });

  it('routes .cs files to iframe', () => {
    expect(resolveViewer('text', 'text/x-csharp', 'Program.cs')).toBe('iframe');
  });

  // --- image viewerType ---

  it('routes image files to iframe', () => {
    expect(resolveViewer('image', 'image/png', 'photo.png')).toBe('iframe');
  });

  it('routes svg to iframe', () => {
    expect(resolveViewer('image', 'image/svg+xml', 'icon.svg')).toBe('iframe');
  });

  // --- media viewerType ---

  it('routes video mime to iframe', () => {
    expect(resolveViewer('media', 'video/mp4', 'clip.mp4')).toBe('iframe');
  });

  it('routes audio mime to iframe', () => {
    expect(resolveViewer('media', 'audio/mpeg', 'song.mp3')).toBe('iframe');
  });

  it('routes webm video to iframe', () => {
    expect(resolveViewer('media', 'video/webm', 'movie.webm')).toBe('iframe');
  });

  it('routes ogg audio to iframe', () => {
    expect(resolveViewer('media', 'audio/ogg', 'sound.ogg')).toBe('iframe');
  });

  it('routes unknown media mime to external', () => {
    expect(resolveViewer('media', 'application/octet-stream', 'unknown.bin')).toBe('external');
  });

  // --- pdf viewerType ---

  it('routes pdf to iframe', () => {
    expect(resolveViewer('pdf', 'application/pdf', 'doc.pdf')).toBe('iframe');
  });

  // --- binary / unknown viewerType ---

  it('routes binary files to external', () => {
    expect(resolveViewer('binary', 'application/octet-stream', 'app.exe')).toBe('external');
  });

  it('routes unknown viewerType to external', () => {
    expect(resolveViewer('unknown', 'application/x-custom', 'file.dat')).toBe('external');
  });
});

describe('iframeSandbox', () => {
  it('is the empty sandbox for HTML/SVG/text: never scripts, never same-origin', () => {
    for (const p of ['page.html', 'logo.svg', 'a.txt', 'x.htm']) {
      expect(iframeSandbox(p)).toBe('');
    }
  });

  it('never combines allow-scripts with allow-same-origin', () => {
    for (const p of ['page.html', 'logo.svg', 'doc.pdf', 'a.txt']) {
      const s = iframeSandbox(p) ?? '';
      expect(s.includes('allow-scripts') && s.includes('allow-same-origin')).toBe(false);
    }
  });
});

describe('buildSessionFileUrl', () => {
  it('builds URL with path parameter', () => {
    const url = buildSessionFileUrl('/home/user/file.txt', null);
    expect(url).toBe('/session-file?path=%2Fhome%2Fuser%2Ffile.txt');
  });

  it('includes session parameter when provided', () => {
    const url = buildSessionFileUrl('/home/user/file.txt', 'sess-123');
    expect(url).toBe('/session-file?path=%2Fhome%2Fuser%2Ffile.txt&session=sess-123');
  });

  it('omits session parameter when undefined', () => {
    const url = buildSessionFileUrl('C:\\data\\report.pdf', undefined);
    expect(url).toContain('path=');
    expect(url).not.toContain('session=');
  });

  it('encodes special characters in file path', () => {
    const url = buildSessionFileUrl('/home/user/my file (1).txt', 'abc');
    expect(url).toContain('path=%2Fhome%2Fuser%2Fmy+file+%281%29.txt');
    expect(url).toContain('session=abc');
  });
});
