// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach } from 'vitest';

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));

import type { ObjectData } from '$lib/types';
import {
  checkStylesheet, initialView, parseTypeViews, pickedView, plainTextTable, rememberView, renderStyled,
  sanitizeStyledHtml, serializeTypeViews
} from './styled-view';

const columns = [{ name: 'Name', label: 'Name' }, { name: 'Status', label: 'Status' }];
const row = (name: string, status: string, typeName = 'System.ServiceProcess.ServiceController') =>
  ({ id: name, typeName, displayName: name, kind: 'generic', properties: {}, columns, columnValues: [name, status] }) as unknown as ObjectData;

beforeEach(() => tryRequest.mockReset());

describe('result views', () => {
  it('opens a result in the user\'s pick, else its type\'s view, else the default', () => {
    const rows = [row('a', 'Running')];
    const types = { 'System.ServiceProcess.ServiceController': 'styled' as const };
    expect(initialView(rows, types, 'grid')).toBe('styled');
    expect(initialView(rows, {}, 'text')).toBe('text');
    expect(initialView(rows, types, 'grid', 'grid')).toBe('grid');
  });

  it('reads stored per-type views defensively', () => {
    expect(parseTypeViews('{"A":"styled","B":"bogus","":"grid"}')).toEqual({ A: 'styled' });
    expect(parseTypeViews('not json')).toEqual({});
    expect(parseTypeViews('[1]')).toEqual({});
    expect(serializeTypeViews({ b: 'text', a: 'grid' })).toBe('{"a":"grid","b":"text"}');
  });

  it('remembers a pick per result', () => {
    rememberView('e1:o', 'text');
    expect(pickedView('e1:o')).toBe('text');
    expect(pickedView('other')).toBeUndefined();
    expect(pickedView(undefined)).toBeUndefined();
  });

  it('draws plain text as aligned columns under a header', () => {
    expect(plainTextTable([row('Spooler', 'Running'), row('Audio', 'Stopped')], columns)).toBe(
      ['Name     Status', '-------  -------', 'Spooler  Running', 'Audio    Stopped'].join('\n'));
  });

  it('asks the session\'s daemon for a styled render with the stylesheet, and normalizes the reply', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { html: '<table></table>', rows: 1, missing: ['x'], diagnostics: [] } });
    const out = await renderStyled('sm-1', ['a'], ['Name'], 'Svc { color: red }');
    expect(tryRequest).toHaveBeenCalledWith('sm:grid-styled',
      { sessionManagerId: 'sm-1', rowIds: ['a'], columns: ['Name'], stylesheet: 'Svc { color: red }' }, { signal: undefined });
    expect(out).toEqual({ ok: true, value: { html: '<table></table>', rows: 1, truncated: false, missing: ['x'], diagnostics: [] } });
  });

  it('says so when there is no session or the request fails', async () => {
    expect(await renderStyled(undefined, [], [], '')).toEqual({ ok: false, error: 'This result has no session to draw it' });
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'The session is busy running a command' } });
    expect(await renderStyled('sm', [], [], '')).toEqual({ ok: false, error: 'The session is busy running a command' });
  });

  it('checks a stylesheet without a session', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { diagnostics: [{ line: 2, column: 5, severity: 'error', message: "Unknown property 'colr'" }] } });
    expect(await checkStylesheet('x')).toHaveLength(1);
    expect(tryRequest).toHaveBeenCalledWith('objects:style-check', { stylesheet: 'x' }, { signal: undefined });
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'x' } });
    expect(await checkStylesheet('x')).toBeNull();
  });
});

describe('styled html sanitizing', () => {
  it('keeps table markup and inline styles, drops anything that loads or runs', async () => {
    const clean = await sanitizeStyledHtml(
      '<table class="strata-result"><tbody><tr style="color:red"><td hidden onclick="x()">a<img src=x onerror=alert(1)><script>1</script></td></tr></tbody></table>');
    expect(clean).toContain('<tr style="color:red">');
    expect(clean).toContain('<td hidden="">a</td>');
    expect(clean).not.toContain('onclick');
    expect(clean).not.toContain('<img');
    expect(clean).not.toContain('script');
  });
});
