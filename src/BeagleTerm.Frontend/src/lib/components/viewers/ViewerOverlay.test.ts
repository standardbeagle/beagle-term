import { describe, it, expect } from 'vitest';
import { resolveViewer, buildSessionFileUrl, iframeSandbox } from './viewer-routing';

/**
 * Unit tests for ViewerOverlay viewer routing logic.
 *
 * Tests the resolveViewer function which maps backend viewerType + mimeType + filePath
 * to the viewer approach: 'tree' for structured data, 'text' for any other text (drawn by the
 * app — never the frame, which downloads types Chromium will not render and so showed an empty
 * pane), the app's own media elements, the frame only for HTML and PDF, and 'binary' for the
 * no-preview panel.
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

  it('routes .jsonl / .ndjson to the text viewer (one document per line is not one tree)', () => {
    expect(resolveViewer('text', 'application/x-ndjson', 'events.jsonl')).toBe('text');
    expect(resolveViewer('text', 'application/x-ndjson', 'events.ndjson')).toBe('text');
  });

  it('routes .xsd to tree viewer', () => {
    expect(resolveViewer('text', 'application/xml', 'schema.xsd')).toBe('tree');
  });

  // --- text viewerType: the in-app text viewer ---

  it('routes plain text files to the text viewer', () => {
    expect(resolveViewer('text', 'text/plain', 'readme.txt')).toBe('text');
  });

  it('routes .ts files to the text viewer (application/typescript is a download in a frame)', () => {
    expect(resolveViewer('text', 'application/typescript', 'index.ts')).toBe('text');
  });

  it('routes CSV, logs and extensionless files the host sniffed as text to the text viewer', () => {
    expect(resolveViewer('text', 'text/csv', 'b.csv')).toBe('text');
    expect(resolveViewer('text', 'text/plain', 'g.log')).toBe('text');
    expect(resolveViewer('text', 'text/plain', 'Makefile')).toBe('text');
    expect(resolveViewer('text', 'text/plain', '.gitignore')).toBe('text');
  });

  it('routes HTML to the sandboxed frame (rendered inert, with a source toggle)', () => {
    expect(resolveViewer('text', 'text/html', 'h.html')).toBe('html');
  });

  it('routes .md files to the Markdown viewer (rendered, with a raw toggle)', () => {
    expect(resolveViewer('text', 'text/markdown', 'README.md')).toBe('markdown');
  });

  it('routes .cs files to the text viewer', () => {
    expect(resolveViewer('text', 'text/x-csharp', 'Program.cs')).toBe('text');
  });

  // --- image viewerType ---

  it('routes image files to the image viewer', () => {
    expect(resolveViewer('image', 'image/png', 'photo.png')).toBe('image');
  });

  it('routes svg to the image viewer (an <img> never runs its script)', () => {
    expect(resolveViewer('image', 'image/svg+xml', 'icon.svg')).toBe('image');
  });

  // --- media viewerType ---

  it('routes video mime to the video viewer', () => {
    expect(resolveViewer('media', 'video/mp4', 'clip.mp4')).toBe('video');
    expect(resolveViewer('media', 'video/webm', 'movie.webm')).toBe('video');
  });

  it('routes audio mime to the audio viewer', () => {
    expect(resolveViewer('media', 'audio/mpeg', 'song.mp3')).toBe('audio');
    expect(resolveViewer('media', 'audio/ogg', 'sound.ogg')).toBe('audio');
  });

  it('routes unknown media mime to the no-preview panel', () => {
    expect(resolveViewer('media', 'application/octet-stream', 'unknown.bin')).toBe('binary');
  });

  // --- pdf viewerType ---

  it('routes pdf to the frame', () => {
    expect(resolveViewer('pdf', 'application/pdf', 'doc.pdf')).toBe('pdf');
  });

  // --- binary / unknown viewerType ---

  it('routes binary files to the no-preview panel (it no longer closes itself)', () => {
    expect(resolveViewer('binary', 'application/octet-stream', 'app.exe')).toBe('binary');
  });

  it('routes unknown viewerType to the no-preview panel', () => {
    expect(resolveViewer('unknown', 'application/x-custom', 'file.dat')).toBe('binary');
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
