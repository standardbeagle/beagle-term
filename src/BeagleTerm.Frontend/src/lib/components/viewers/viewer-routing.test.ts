import { describe, it, expect } from 'vitest';
import {
  buildSessionFileUrl, resolveViewer, isMarkdownPath, resolveDocumentLink, resolveAgainstDocument,
  resolveDocumentImage, assetFileUrl,
} from './viewer-routing';

// The packaged app serves the page from beagle://app/ and answers /session-file through a custom
// scheme handler (PackagedResourceServer). That only works while the URL stays root-relative:
// an absolute http(s) URL would bypass the handler and hit a listener that does not exist.
describe('buildSessionFileUrl', () => {
  it('is root-relative so it resolves against whichever origin served the page', () => {
    const url = buildSessionFileUrl('/a b/c.png', 'sess-1');
    expect(url.startsWith('/session-file?')).toBe(true);
    expect(url).not.toMatch(/^[a-z]+:/i);
  });

  it('round-trips path and session through the query string', () => {
    const url = buildSessionFileUrl('/home/u/a&b=c.txt', 'sess-1');
    const params = new URL(url, 'beagle://app/').searchParams;
    expect(params.get('path')).toBe('/home/u/a&b=c.txt');
    expect(params.get('session')).toBe('sess-1');
  });

  it('omits session when there is none', () => {
    const params = new URL(buildSessionFileUrl('/x', null), 'beagle://app/').searchParams;
    expect(params.has('session')).toBe(false);
  });
});

describe('resolveViewer: Markdown', () => {
  it('opens .md and .markdown text in the Markdown viewer, case-insensitively', () => {
    expect(resolveViewer('text', 'text/plain', '/d/README.md')).toBe('markdown');
    expect(resolveViewer('text', 'text/plain', '/d/notes.MARKDOWN')).toBe('markdown');
    expect(resolveViewer('text', 'text/markdown', '/d/notes')).toBe('markdown');
    expect(isMarkdownPath('/d/a.md.txt')).toBe(false);
  });

  it('keeps plain text in the text viewer and structured data in the tree', () => {
    expect(resolveViewer('text', 'text/plain', '/d/notes.txt')).toBe('text');
    expect(resolveViewer('text', 'application/json', '/d/a.json')).toBe('tree');
  });
});

describe('resolveDocumentLink', () => {
  const doc = '/home/me/work/core/docs/README.md';

  it('sends http(s) out of the app window', () => {
    expect(resolveDocumentLink('https://example.com/x', doc)).toEqual({ kind: 'external', url: 'https://example.com/x' });
    expect(resolveDocumentLink('HTTP://example.com', doc).kind).toBe('external');
  });

  it('never follows another scheme or a protocol-relative URL', () => {
    for (const href of ['javascript:alert(1)', ' JavaScript:alert(1)', 'file:///etc/passwd', 'mailto:a@b', 'data:text/html,x', '//evil.example/x', '']) {
      expect(resolveDocumentLink(href, doc).kind, href).toBe('inert');
    }
  });

  it('scrolls for a fragment', () => {
    expect(resolveDocumentLink('#getting-started', doc)).toEqual({ kind: 'fragment', id: 'getting-started' });
  });

  it('resolves a relative file against the DOCUMENT, folding . and ..', () => {
    expect(resolveDocumentLink('../guide/./intro.md#setup', doc)).toEqual({
      kind: 'file', path: '/home/me/work/core/guide/intro.md', fragment: 'setup',
    });
    expect(resolveDocumentLink('img%20dir/a.png?raw=1', doc)).toEqual({
      kind: 'file', path: '/home/me/work/core/docs/img dir/a.png', fragment: null,
    });
    expect(resolveDocumentLink('/etc/hosts', doc)).toEqual({ kind: 'file', path: '/etc/hosts', fragment: null });
  });

  it('cannot climb above the root', () => {
    expect(resolveAgainstDocument('../../../../../../x.md', '/a/b.md')).toBe('/x.md');
  });

  it('keeps a Windows document in Windows paths, and treats a drive as absolute', () => {
    expect(resolveAgainstDocument('..\\img\\a.png', 'C:\\Users\\me\\docs\\README.md')).toBe('C:\\Users\\me\\img\\a.png');
    expect(resolveAgainstDocument('sub/b.md', 'C:\\Users\\me\\README.md')).toBe('C:\\Users\\me\\sub\\b.md');
    expect(resolveDocumentLink('D:\\x\\y.md', 'C:\\a.md')).toEqual({ kind: 'file', path: 'D:\\x\\y.md', fragment: null });
  });
});

describe('resolveDocumentImage', () => {
  const doc = '/srv/docs/README.md';
  const fileUrl = 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fdocs%2FREADME.md&session=sm-1';

  it('loads a relative image from the same server, swapping only the path', () => {
    const url = new URL(resolveDocumentImage('img/a.png', doc, 'sm-1', fileUrl)!);
    expect(url.origin + url.pathname).toBe('http://127.0.0.1:5555/m/tok/session-file');
    expect(url.searchParams.get('path')).toBe('/srv/docs/img/a.png');
    expect(url.searchParams.get('session')).toBe('sm-1');
  });

  it('falls back to the page route without a backend URL', () => {
    expect(resolveDocumentImage('a.png', doc, 'sm-1', null)).toBe(buildSessionFileUrl('/srv/docs/a.png', 'sm-1'));
    expect(assetFileUrl('/x.png', null, 'not a url')).toBe(buildSessionFileUrl('/x.png', null));
  });

  it('keeps data: images and loads nothing remote or scripted', () => {
    expect(resolveDocumentImage('data:image/png;base64,AAAA', doc, 'sm-1')).toBe('data:image/png;base64,AAAA');
    expect(resolveDocumentImage('https://tracker.example/p.gif', doc, 'sm-1')).toBeNull();
    expect(resolveDocumentImage('javascript:alert(1)', doc, 'sm-1')).toBeNull();
    expect(resolveDocumentImage('data:text/html,<script>', doc, 'sm-1')).toBeNull();
  });
});
