import { describe, it, expect } from 'vitest';
import {
  configureItemsFor, itemDisplay, itemsThatFit, meterFraction, segmentClick, newStatusCommandId, parseStatusCommands, parseStatusItem,
  parseStatusItems, validateStatusCommand, type HostedStatusItem, type StatusCommandSetting
} from './status-items';

function hosted(over: Partial<HostedStatusItem> = {}): HostedStatusItem {
  return {
    id: 'p:proc:usage', source: 'pushed', key: 'usage', label: null, text: '$3.20', title: null, tone: null, click: null,
    clickAction: 'focus', ownerProcessId: 'proc', running: false, uid: 'd1:p:proc:usage', sessionManagerId: 'sm',
    hostKey: 'local', hostLabel: 'This PC', ...over
  };
}

describe('status items: reading what a daemon sent', () => {
  it('keeps a well-formed item and reads unknown tones and clicks as none', () => {
    const item = parseStatusItem({ id: 'c:ai', source: 'configured', label: 'AI', text: '$1', tone: 'purple', clickAction: 'explode' });
    expect(item).toMatchObject({ id: 'c:ai', source: 'configured', label: 'AI', text: '$1', tone: null, clickAction: 'rerun' });
    expect(parseStatusItem({ id: 'p:x:k', source: 'pushed', text: 't', tone: 'bad', clickAction: 'run', click: 'htop' }))
      .toMatchObject({ tone: 'bad', clickAction: 'run', click: 'htop' });
  });

  it('drops what is not an item, and bounds a host\'s list', () => {
    expect(parseStatusItem({ source: 'pushed' })).toBeNull();
    expect(parseStatusItem({ id: 'x', source: 'other' })).toBeNull();
    expect(parseStatusItems('nope')).toEqual([]);
    const many = Array.from({ length: 500 }, (_, i) => ({ id: `p:x:${i}`, source: 'pushed', text: 't' }));
    expect(parseStatusItems(many)).toHaveLength(100);
  });
});

describe('status items: what the bar shows', () => {
  it('shows the label before the text, and the host only when there are several', () => {
    const item = hosted({ source: 'configured', label: 'AI', clickAction: 'rerun', hostLabel: 'devbox' });
    expect(itemDisplay(item, false).text).toBe('AI: $3.20');
    expect(itemDisplay(item, true).text).toBe('devbox · AI: $3.20');
  });

  it('puts the whole text, the detail and what a click does in the tooltip', () => {
    const run = itemDisplay(hosted({ title: 'by model', clickAction: 'run', click: 'ai-usage --detail' }), false).title;
    expect(run).toContain('$3.20');
    expect(run).toContain('by model');
    expect(run).toContain('ai-usage --detail');
    expect(itemDisplay(hosted(), false).title).toContain('show the terminal');
    expect(itemDisplay(hosted({ clickAction: 'rerun', running: true }), false).title).toMatch(/Running…[\s\S]*run it again/);
  });

  it('fits as many items as the width holds, leaving room for the +N button', () => {
    expect(itemsThatFit(3, 1000)).toBe(3);
    expect(itemsThatFit(10, 400)).toBe(4);
    expect(itemsThatFit(10, 50)).toBe(0);
    expect(itemsThatFit(0, 400)).toBe(0);
    expect(itemsThatFit(5, Number.POSITIVE_INFINITY)).toBe(5);
  });
});

describe('status items: configured commands', () => {
  const ok: StatusCommandSetting = { id: 'cmd-a', label: 'AI', command: 'ai-usage', host: 'local', intervalSeconds: 30 };

  it('says what is wrong in words for the form', () => {
    expect(validateStatusCommand(ok, [])).toBeNull();
    expect(validateStatusCommand({ ...ok, command: ' ' }, [])).toMatch(/command/);
    expect(validateStatusCommand({ ...ok, command: 'a\nb' }, [])).toMatch(/one line/);
    expect(validateStatusCommand({ ...ok, intervalSeconds: 1 }, [])).toMatch(/Refresh/);
    expect(validateStatusCommand({ ...ok, intervalSeconds: null }, [])).toBeNull();
    expect(validateStatusCommand({ ...ok, timeoutSeconds: 500 }, [])).toMatch(/Timeout/);
    expect(validateStatusCommand(ok, [ok])).toMatch(/taken/);
  });

  it('reads back only valid commands from what was stored', () => {
    const stored = JSON.stringify([ok, { ...ok, id: 'cmd-b', command: '' }, 'junk', { ...ok, id: 'cmd-c', host: '' }]);
    const list = parseStatusCommands(stored);
    expect(list.map((c) => c.id)).toEqual(['cmd-a', 'cmd-c']);
    expect(list[1].host).toBe('local');
    expect(parseStatusCommands('not json')).toEqual([]);
  });

  it('tells each host only the commands configured for it', () => {
    const list = [ok, { ...ok, id: 'cmd-b', host: 'wsl:Ubuntu', label: ' W ', command: ' uptime ', timeoutSeconds: 5 }];
    expect(configureItemsFor(list, 'local')).toEqual([{ id: 'cmd-a', label: 'AI', command: 'ai-usage', intervalSeconds: 30 }]);
    expect(configureItemsFor(list, 'wsl:Ubuntu')).toEqual([{ id: 'cmd-b', label: 'W', command: 'uptime', intervalSeconds: 30, timeoutSeconds: 5 }]);
    expect(configureItemsFor(list, 'elsewhere')).toEqual([]);
  });

  it('makes a fresh id that is not taken', () => {
    const ids = ['a1', 'a1', 'b2'];
    expect(newStatusCommandId([{ ...ok, id: 'cmd-a1' }], () => ids.shift()!)).toBe('cmd-b2');
  });
});

describe('status items: rich parts', () => {
  const wire = {
    id: 'p:x:usage', source: 'pushed', text: '✻ 0% ◎ 86%', clickAction: 'focus',
    icon: '✻', short: '0%', long: 'Claude 0% left · Codex 86% left', meter: { value: 3, max: 4 },
    segments: [
      { text: '✻ 0%', tone: 'bad', title: 'alice: out', click: 'ai-usage --open alice', meter: { value: 100, max: 100 } },
      { text: '◎ 86%', tone: 'purple', icon: '◎' },
      { tone: 'ok' }
    ],
    tooltip: [
      { heading: '10 accounts on 7 hosts', note: 'click for the full table' },
      { heading: '✻ Claude · alice', rows: [{ label: 'week', value: '0% left', tone: 'bad', meter: { value: 100, max: 100 } }, { value: 'no label' }] },
      { rows: [] }
    ]
  };

  it('reads every rich part, dropping what is malformed rather than the item', () => {
    const item = parseStatusItem(wire)!;
    expect(item.rich).toMatchObject({ icon: '✻', short: '0%', long: 'Claude 0% left · Codex 86% left', meter: { value: 3, max: 4 } });
    expect(item.rich?.segments).toHaveLength(2);
    expect(item.rich?.segments[0]).toMatchObject({ text: '✻ 0%', tone: 'bad', title: 'alice: out', click: 'ai-usage --open alice' });
    expect(item.rich?.segments[1]).toMatchObject({ text: '◎ 86%', tone: null, icon: '◎' });
    expect(item.rich?.tooltip).toHaveLength(2);
    expect(item.rich?.tooltip[1].rows).toEqual([{ label: 'week', value: '0% left', tone: 'bad', meter: { value: 100, max: 100 } }]);
  });

  it('reads a plain item as having no rich parts', () => {
    expect(parseStatusItem({ id: 'p:x:k', source: 'pushed', text: 't', segments: null, tooltip: null })!.rich).toBeUndefined();
  });

  it('a meter is a fraction in 0..1, whatever the daemon sent', () => {
    expect(meterFraction({ value: 3, max: 4 })).toBe(0.75);
    expect(meterFraction({ value: 9, max: 4 })).toBe(1);
    expect(meterFraction({ value: -1, max: 4 })).toBe(0);
    expect(meterFraction({ value: 1, max: 0 })).toBe(0);
  });

  it('chooses long when there is room, the normal text when that fits, short when tight', () => {
    const item = hosted({ text: 'Claude 0% · Codex 86%', rich: { short: '0%', long: 'Claude 0% left · Codex 86% left · agy 99% left', segments: [], tooltip: [] } });
    expect(itemDisplay(item, false, 1000).text).toBe('Claude 0% left · Codex 86% left · agy 99% left');
    expect(itemDisplay(item, false, 180).text).toBe('Claude 0% · Codex 86%');
    expect(itemDisplay(item, false, 60).text).toBe('0%');
    // With no room measured, the normal text: the bar clips, it never guesses.
    expect(itemDisplay(item, false).text).toBe('Claude 0% · Codex 86%');
    // A variant the item does not have falls back to the normal text.
    expect(itemDisplay(hosted({ text: 'only normal' }), false, 10).text).toBe('only normal');
  });

  it('with a structured tooltip, the native title is not used: the card carries it', () => {
    const item = hosted({ title: 'plain', rich: { segments: [], tooltip: [{ heading: 'h', rows: [], note: null }] } });
    const d = itemDisplay(item, false);
    expect(d.card?.sections[0].heading).toBe('h');
    expect(d.card?.click).toBe('Click to show the terminal that set it');
    expect(d.title).toBe('');
    expect(d.label).toContain('$3.20');
  });

  it('a segment\'s click runs its own command; without one it does what the item does', () => {
    const item = hosted({ clickAction: 'focus', rich: { segments: [{ text: 'a', tone: null, title: null, click: 'htop', icon: null, meter: null }, { text: 'b', tone: null, title: null, click: null, icon: null, meter: null }], tooltip: [] } });
    expect(segmentClick(item, item.rich!.segments[0])).toMatchObject({ clickAction: 'run', click: 'htop' });
    expect(segmentClick(item, item.rich!.segments[1])).toBe(item);
  });
});
