import { describe, it, expect } from 'vitest';
import { healthItems, type HealthHost } from './status-health';

const host = (label: string, state: HealthHost['state'], acts: HealthHost['acts'] = []): HealthHost =>
  ({ key: label, label, state, acts });

describe('the status bar says what is wrong, and nothing when nothing is', () => {
  it('is empty when every host is connected (or idle)', () => {
    expect(healthItems([host('devbox', 'connected'), { ...host('old', 'disconnected'), idle: true }]).items).toEqual([]);
  });
  it('names a down host with its Reconnect, a returning one with its Cancel', () => {
    const { items } = healthItems([
      host('stage1', 'disconnected', [{ act: 'reconnect', label: 'Reconnect' }]),
      host('stage3', 'reconnecting', [{ act: 'cancel', label: 'Cancel' }])
    ]);
    expect(items).toEqual([
      { key: 'stage1', glyph: '⊘', text: 'stage1 disconnected', act: { act: 'reconnect', label: 'Reconnect', disabled: undefined } },
      { key: 'stage3', glyph: '◌', text: 'stage3 reconnecting…', act: { act: 'cancel', label: 'Cancel', disabled: undefined } }
    ]);
  });
  it('calls a long absent host away, and offers to try it now', () => {
    const acts: HealthHost['acts'] = [{ act: 'reconnect-now', label: 'Reconnect now' }, { act: 'cancel', label: 'Stop trying' }];
    const { items } = healthItems([{ ...host('stage3', 'reconnecting', acts), away: true }]);
    expect(items[0]).toMatchObject({ glyph: '◌', text: 'stage3 away', act: { act: 'reconnect-now' } });
  });
  it('folds several down hosts into one count with a menu', () => {
    const r = healthItems([host('a', 'failed'), host('b', 'disconnected')]);
    expect(r.items.map((i) => i.text)).toEqual(['2 hosts down']);
    expect(r.folded?.map((h) => h.label)).toEqual(['a', 'b']);
  });
});
