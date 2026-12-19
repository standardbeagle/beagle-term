import { describe, it, expect } from 'vitest';
import {
  configureItemsFor, itemDisplay, itemsThatFit, newStatusCommandId, parseStatusCommands, parseStatusItem,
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
