import { describe, expect, it } from 'vitest';
import {
  agentsWords, cardWords, limitName, nextWords, offerTerms, phaseOf, readState, resumeLabel, rowWords, settingOf, withSetting,
  type ClaudeAccountCard, type ClaudeAccountsState, type ClaudeSwitchTarget
} from './claude-accounts';

const row = (over: Partial<ClaudeSwitchTarget> = {}): ClaudeSwitchTarget => ({
  hostKey: 'local', host: 'this computer', dir: '/a', folder: '~/.claude', replaces: 'old@example.com', sessions: 2, required: true, stopped: [],
  newSessionsReady: false, status: 'offered', detail: null, ...over
});
const card = (targets: ClaudeSwitchTarget[], over: Partial<ClaudeAccountCard> = {}): ClaudeAccountCard => ({
  email: 'old@example.com', level: 'low', usedPct: 99.6, window: 'week', resetsAt: null,
  next: { email: 'ai@example.com', usedPct: 12, roomPct: 30, resetsAt: null, suggested: true }, targets, ...over
});
const state: ClaudeAccountsState = {
  settings: { accounts: [{ email: 'ai@example.com', browser: 'chrome', profile: 'Profile 1', threshold: 99, early: null }], openAt: null },
  usageAvailable: true, accounts: [], errors: {}, canOpenByItself: true, card: null,
  browsers: [{ id: 'chrome', label: 'Chrome', profiles: [{ dir: 'Profile 1', name: 'ai' }] }]
};
const words = (c: ClaudeAccountCard) => cardWords(c, state, 0);
const api = [{ processId: 't1', name: 'api' }];

describe('the Claude account card', () => {
  it('offers with one count of the agents, and never promises what has already failed', () => {
    expect(words(card([row()]))).toEqual({
      title: 'old@example.com is almost used up', lines: ['99% of its weekly limit used.', '2 agents are using it, still working.'] });
    expect(words(card([row({ stopped: api })], { level: 'out', usedPct: 100 }))).toEqual({
      title: 'old@example.com has reached a limit', lines: ['100% of its weekly limit used.', '“api” has stopped. 1 other agent is still working.'] });
    expect(words(card([row({ sessions: 1, stopped: api })])).title).toBe('old@example.com has reached a limit');
    expect(agentsWords([row({ sessions: 1, stopped: api })])).toBe('“api” has stopped.');
  });

  it('says all that the press does: the page, the user\'s part, what is replaced', () => {
    expect(offerTerms(card([row()]), state)).toEqual([
      'Claude’s sign-in page opens in Chrome profile “ai”. You press Authorize there.',
      'ai@example.com then replaces old@example.com in ~/.claude on this computer. Agents keep running.'
    ]);
    expect(offerTerms(card([row(), row({ dir: '/b' }), row({ dir: '/c', required: false })]), state)[0]).toMatch(/^2 sign-in pages of Claude’s open .* one after the other/);
  });

  it('is about one thing at a time', () => {
    const phase = (...s: string[]) => phaseOf(card(s.map((status, i) => row({ status, dir: `/${i}` }))));
    expect([phase('offered'), phase('starting'), phase('ready', 'next'), phase('waiting', 'next'), phase('verified', 'waiting'), phase('verified', 'verified')])
      .toEqual(['offer', 'starting', 'ready', 'waiting', 'waiting', 'done']);
    expect([phase('wrong-account', 'abandoned'), phase('verified', 'timed-out'), phase('verified', 'offered')]).toEqual(['wrong', 'failed', 'failed']);
    expect(words(card([row({ status: 'verified' }), row({ status: 'waiting', dir: '/b' })])).title).toBe('Press Authorize in Chrome, page 2 of 2');
    expect(words(card([row({ status: 'waiting' })])).lines).toEqual([
      'First check that the page in profile “ai” shows ai@example.com.', '~/.claude on this computer stays on old@example.com until you do.']);
  });

  it('says of a wrong account whose the profile is, and what the folder uses now', () => {
    expect(words(card([row({ status: 'wrong-account', detail: 'x@example.com' })]))).toEqual({
      title: 'Now on x@example.com, not ai@example.com',
      lines: ['Chrome profile “ai” is signed in to claude.ai as x@example.com.', '~/.claude on this computer uses that account now. Agents that are working carry on with it.'] });
  });

  it('names who is resumed, and what is typed', () => {
    expect(words(card([row({ status: 'verified', detail: 'ai@example.com', stopped: api })])).lines).toEqual([
      'Agents use it from their next request.', '“api” stopped on the old limit. Resuming types “continue” in its terminal.']);
    expect(resumeLabel([row({ status: 'verified', stopped: api }), row({ stopped: api })])).toBe('Resume “api”');
    expect(resumeLabel([row({ status: 'verified', stopped: [...api, ...api] })])).toBe('Resume 2 agents');
  });

  it('says of a failure what the place is still on', () => {
    expect(rowWords(row({ status: 'failed', detail: 'Chrome could not be opened' }), 'ai@example.com').text).toBe('Chrome could not be opened. Still on old@example.com.');
  });

  it('gives reasons and limits in plain words', () => {
    expect([limitName('week'), limitName('5h'), limitName('week opus'), limitName(null)]).toEqual(['weekly limit', '5-hour limit', 'weekly opus limit', 'limit']);
    expect(nextWords(card([]), 0)).toEqual({ used: '12% used', why: 'Suggested: of your other accounts, it resets first and has room.' });
    expect(nextWords(card([], { next: { email: 'x@example.com', usedPct: null, roomPct: null, resetsAt: null, suggested: false } }), 0).used).toBe('BeagleTerm does not know how much of it is used.');
  });

  it('keeps no setting that is only the defaults', () => {
    const s = { accounts: [], openAt: null };
    const chosen = withSetting(s, { ...settingOf(s, 'A@example.com'), browser: 'chrome', profile: 'Default' });
    expect(settingOf(chosen, 'a@example.com').profile).toBe('Default');
    expect(withSetting(chosen, { ...settingOf(chosen, 'a@example.com'), browser: null, profile: null }).accounts).toEqual([]);
  });

  it('reads what the backend leaves out as empty, never as set', () => {
    const got = readState({
      settings: { accounts: [{ email: 'ai@example.com', browser: 'chrome', profile: 'Default', threshold: 99 }] }, usageAvailable: true,
      accounts: [{ email: 'ai@example.com', places: [{ hostKey: 'local', host: 'this computer', folder: '~/.claude', sessions: 1 }] }],
      browsers: [], errors: {}, canOpenByItself: true,
      card: { email: 'old@example.com', level: 'low', usedPct: 99, targets: [{ hostKey: 'local', host: 'this computer', dir: '/a', folder: '~/.claude', replaces: 'old@example.com',
        sessions: 1, required: true, stopped: [{ processId: 't1' }], newSessionsReady: false, status: 'offered' }] }
    }, (key) => `name of ${key}`)!;
    expect(got.settings).toEqual({ accounts: [{ email: 'ai@example.com', browser: 'chrome', profile: 'Default', threshold: 99, early: null }], openAt: null, openOnWordOf: null });
    expect(got.accounts[0]).toMatchObject({ usedPct: null, window: null, resetsAt: null, places: [{ host: 'name of local' }] });
    expect(got.card).toMatchObject({ window: null, resetsAt: null, next: null, targets: [{ host: 'name of local', detail: null, stopped: [{ processId: 't1', name: null }] }] });
    expect(JSON.stringify([cardWords(got.card!, got, 0), agentsWords(got.card!.targets)])).not.toContain('undefined');
    expect([readState(null, String), readState({ accounts: [] }, String)]).toEqual([null, null]);
  });
});
