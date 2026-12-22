import { beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('./rpc', () => ({ tryRequest: vi.fn() }));
import { tryRequest } from './rpc';
import { fetchEnhancedPreview, hasOneRule, nextRuleId, withChoice, withEnter, withRule, withoutRule } from './enhanced-commands';

const parse = (text: string | null) => (text ? JSON.parse(text) : null);
const builtIn = { id: 'git-status', builtIn: true };
const own = { id: 'my-1', builtIn: false };

describe('the stored rules', () => {
  it('keep only what differs from the built-ins', () => {
    expect(withEnter(null, 'enhanced')).toBeNull();
    const standard = withEnter(null, 'standard');
    expect(parse(standard)).toEqual({ version: 1, enter: 'standard' });
    expect(withEnter(standard, 'enhanced')).toBeNull();
    const off = withChoice(standard, builtIn, 'off');
    expect(parse(off)).toEqual({ version: 1, enter: 'standard', choices: { 'git-status': 'off' } });
    expect(withChoice(off, builtIn, null)).toBe(standard);
  });

  it('adds, replaces, sets and removes a rule of the user, leaving the others alone', () => {
    const broken = JSON.stringify({ version: 1, rules: ['not a rule', { id: 'other', match: 'a', run: 'b' }] });
    const added = withRule(broken, { id: 'my-1', match: 'git diff ...', standard: true });
    expect(parse(added).rules).toEqual(['not a rule', { id: 'other', match: 'a', run: 'b' }, { id: 'my-1', match: 'git diff ...', standard: true }]);
    const chosen = withChoice(added, own, 'off');
    expect(parse(chosen).rules[2].choice).toBe('off');
    expect(withChoice(chosen, own, null)).toBe(added);
    expect(parse(withRule(chosen, { id: 'my-1', match: 'x', run: 'y' })).rules[2]).toEqual({ id: 'my-1', match: 'x', run: 'y' });
    expect(withoutRule(added, 'my-1')).toBe(broken);
  });

  it('are removed by id only where the id names one rule', () => {
    const twice = JSON.stringify({ version: 1, rules: [{ id: 'a' }, { id: 'a' }, { id: 'b' }] });
    expect([hasOneRule(twice, 'a'), hasOneRule(twice, 'b'), hasOneRule(twice, '#1'), hasOneRule('{oops', 'b')]).toEqual([false, true, false, false]);
    expect(nextRuleId(['my-1', 'my-3', 'git-log'])).toBe('my-2');
  });
});

describe('fetchEnhancedPreview', () => {
  beforeEach(() => { vi.mocked(tryRequest).mockReset(); });

  it('asks the session, and never about a slash command or an empty line', async () => {
    const match = { ruleId: 'git-status', title: 'Git status view', view: true, enter: 'enhanced', other: 'standard' };
    vi.mocked(tryRequest).mockResolvedValue({ ok: true, value: { match } } as never);
    expect(await fetchEnhancedPreview('sm-1', 'git status', true)).toEqual(match);
    expect(tryRequest).toHaveBeenCalledWith('sm:enhance-preview', { sessionManagerId: 'sm-1', command: 'git status', bashMode: true }, expect.anything());
    vi.mocked(tryRequest).mockClear();
    expect(await fetchEnhancedPreview('sm-1', '/claude', true)).toBeNull();
    expect(await fetchEnhancedPreview('sm-1', '  ', true)).toBeNull();
    expect(await fetchEnhancedPreview(undefined, 'git status', true)).toBeNull();
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('reads no answer, and no rule, as the standard command', async () => {
    vi.mocked(tryRequest).mockResolvedValueOnce({ ok: false, error: { message: 'unknown method' } } as never);
    expect(await fetchEnhancedPreview('sm-1', 'git status', true)).toBeNull();
    vi.mocked(tryRequest).mockResolvedValueOnce({ ok: true, value: {} } as never);
    expect(await fetchEnhancedPreview('sm-1', 'git push', true)).toBeNull();
  });
});
