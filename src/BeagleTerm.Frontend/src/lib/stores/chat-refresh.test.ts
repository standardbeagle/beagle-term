import { describe, expect, it } from 'vitest';
import { isBatteryLow, resolveChatRefresh } from './chat-refresh.svelte';

describe('resolveChatRefresh', () => {
  it('maps each preset to a paint interval', () => {
    expect(resolveChatRefresh('live', 8, false)).toEqual({ intervalMs: 0, lowPower: false });
    expect(resolveChatRefresh('normal', 8, false)).toEqual({ intervalMs: 125, lowPower: false });
    expect(resolveChatRefresh('low-power', 8, false)).toEqual({ intervalMs: 500, lowPower: true });
    expect(resolveChatRefresh('custom', 4, false)).toEqual({ intervalMs: 250, lowPower: false });
    expect(resolveChatRefresh('custom', 500, false).intervalMs).toBe(17);
  });

  it('Automatic is Normal, and Low-power on a low battery', () => {
    expect(resolveChatRefresh('auto', 8, false)).toEqual({ intervalMs: 125, lowPower: false });
    expect(resolveChatRefresh('auto', 8, true)).toEqual({ intervalMs: 500, lowPower: true });
  });

  it('a low battery is one discharging at 20% or less', () => {
    expect(isBatteryLow(null)).toBe(false);
    expect(isBatteryLow({ charging: false, level: 0.2 })).toBe(true);
    expect(isBatteryLow({ charging: true, level: 0.1 })).toBe(false);
    expect(isBatteryLow({ charging: false, level: 0.5 })).toBe(false);
  });
});
