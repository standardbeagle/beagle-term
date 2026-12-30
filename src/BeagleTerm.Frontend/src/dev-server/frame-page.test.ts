import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { ON_THE_WAY_MS } from '../lib/components/surfaces/frame-focus';
import { FRAME_PAGE } from '../lib/components/surfaces/SurfaceFrame.svelte';
import { FRAME_PAGE_PATH, framePageHeaders, framePolicy, isFramePage } from './frame-page';

const html = readFileSync(resolve(__dirname, '../../public/frame.html'), 'utf8');
const policy = framePolicy(html);

describe('the empty page a program\'s page is drawn in', () => {
  it('has its policy before anything that runs', () => {
    expect(html.indexOf('<meta http-equiv')).toBeLessThan(html.indexOf('<script>'));
    expect(html.match(/<script/g)).toHaveLength(1);
  });

  it('runs its own script in strict mode', () => {
    expect(html).toMatch(/\(\(\) => \{\s*'use strict';/);
  });

  it('waits for the focus as long as the window does', () => {
    expect(html).toContain(`const ON_THE_WAY_MS = ${ON_THE_WAY_MS};`);
  });

  it('tells of a key only when the user pressed it: the window types it into their terminal', () => {
    expect(html.match(/type: 'dropped'/g)).toHaveLength(1);
    const block = html.slice(html.indexOf('const block = '), html.indexOf("type: 'dropped'"));
    expect(block).toMatch(/^const block = \(e\) => \{\s*if \(keys \|\| !e\.isTrusted/);
  });

  it('reads a message only by what it kept from before the page: the page can put its own in the place of `data`', () => {
    expect(html).not.toMatch(/= e\.data\b/);
  });

  it('allows no network, no frames, no forms and no other base', () => {
    for (const none of ['default-src', 'connect-src', 'frame-src', 'form-action', 'base-uri']) expect(policy).toContain(`${none} 'none'`);
    expect(policy).not.toMatch(/https?:|\*|'self'|'unsafe-eval'/);
  });

  it('is served closed: scripts and nothing else, framed by the app only', () => {
    const csp = framePageHeaders(html)['Content-Security-Policy'];
    expect(csp.split('; ')[0]).toBe('sandbox allow-scripts');
    expect(csp).toMatch(/frame-ancestors 'self'$/);
  });

  it('is known in every spelling of its address', () => {
    for (const url of ['/frame.html', '/frame.html?x=1', '/%66rame.html', '//frame.html', '/./frame.html', '/FRAME.html']) expect(isFramePage(url), url).toBe(true);
    for (const url of ['/', '/index.html', '/frame.html/x', '/a/frame.html', '/%']) expect(isFramePage(url), url).toBe(false);
  });

  it('is served by the web host with the same policy, at the address the frame asks for', () => {
    const host = readFileSync(resolve(__dirname, '../../../BeagleTerm.Web/WebRequestPolicy.cs'), 'utf8');
    expect(host).toContain(`"${framePageHeaders(html)['Content-Security-Policy']}"`);
    expect(host).toContain(`"${FRAME_PAGE}"`);
    expect(FRAME_PAGE_PATH).toBe(FRAME_PAGE);
  });
});
