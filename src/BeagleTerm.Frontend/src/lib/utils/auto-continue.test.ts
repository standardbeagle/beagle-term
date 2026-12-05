import { describe, expect, it } from 'vitest';
import {
  autoContinueAsk, cleanText, DEFAULT_AUTO_CONTINUE, MAX_OFF_PANES, MAX_TEXT_CHARS, parseAutoContinue,
  RESTART_CUT, withPane
} from './auto-continue';

describe('auto-continue settings', () => {
  it('is on, with "continue", when nothing is stored or the value is unreadable', () => {
    expect(parseAutoContinue(null)).toEqual({ enabled: true, text: 'continue', kinds: {}, offPanes: [] });
    expect(parseAutoContinue('{not json')).toEqual({ enabled: true, text: 'continue', kinds: {}, offPanes: [] });
    expect(parseAutoContinue('{"enabled":"yes","text":7,"kinds":{"acp":"no","bogus":false},"offPanes":[1,"p"]}'))
      .toEqual({ enabled: true, text: 'continue', kinds: {}, offPanes: ['p'] });
  });

  it('reads back what it stored', () => {
    const s = { enabled: false, text: 'go on', kinds: { copilot: false }, offPanes: ['p1'] };
    expect(parseAutoContinue(JSON.stringify(s))).toEqual(s);
  });

  it('sends one clean line within the daemon cap', () => {
    expect(cleanText('  keep\ngoing\u0007 ')).toBe('keep going');
    expect(cleanText('\n\t')).toBe('continue');
    expect(cleanText('x'.repeat(500))).toHaveLength(MAX_TEXT_CHARS);
  });

  it('asks unless turned off globally, for the kind, or for the pane', () => {
    const s = { ...DEFAULT_AUTO_CONTINUE, kinds: {}, offPanes: [] };
    expect(autoContinueAsk(s, 'terminal', 'p1', 'daemon-a')).toEqual({ text: 'continue', cut: 'daemon-a' });
    expect(autoContinueAsk({ ...s, enabled: false }, 'terminal', 'p1', 'daemon-a')).toBeUndefined();
    expect(autoContinueAsk({ ...s, kinds: { acp: false } }, 'acp', 'p1')).toBeUndefined();
    expect(autoContinueAsk({ ...s, kinds: { acp: false } }, 'copilot', 'p1')).toBeDefined();
    expect(autoContinueAsk(withPane(s, 'p1', false), 'claude', 'p1')).toBeUndefined();
    expect(autoContinueAsk(withPane(s, 'p1', false), 'claude', 'p2')).toBeDefined();
  });

  it('names the restart when the recorded daemon is unknown or unusable', () => {
    const s = { ...DEFAULT_AUTO_CONTINUE, kinds: {}, offPanes: [] };
    expect(autoContinueAsk(s, 'acp', undefined, undefined)?.cut).toBe(RESTART_CUT);
    expect(autoContinueAsk(s, 'acp', undefined, 'a\nb')?.cut).toBe(RESTART_CUT);
    expect(autoContinueAsk(s, 'acp', undefined, 'x'.repeat(200))?.cut).toBe(RESTART_CUT);
  });

  it('keeps the off list bounded and lets a pane back on', () => {
    let s = { ...DEFAULT_AUTO_CONTINUE, kinds: {}, offPanes: [] as string[] };
    for (let i = 0; i < MAX_OFF_PANES + 5; i++) s = withPane(s, `p${i}`, false);
    expect(s.offPanes).toHaveLength(MAX_OFF_PANES);
    expect(s.offPanes[0]).toBe('p5');
    s = withPane(s, 'p10', true);
    expect(s.offPanes).not.toContain('p10');
  });
});

describe('auto-continue messages', () => {
  it('names what was sent and how to turn it off', async () => {
    const { autoContinuedMessage } = await import('./auto-continue');
    expect(autoContinuedMessage('go on')).toContain('“go on”');
    expect(autoContinuedMessage(undefined)).toContain('“continue”');
    expect(autoContinuedMessage('x')).toContain('Settings');
  });
});
