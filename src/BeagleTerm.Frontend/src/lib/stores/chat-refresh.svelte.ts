/**
 * How often an agent chat panel (/acp, /claude, Copilot — the shared AiChat shell) repaints a streaming answer, as
 * the user set it: Settings → Agent chats → "Refresh rate". The panel coalesces a stream's chunks and paints at most
 * this often (paced-value.ts); a change that is not more of the stream (a new message, the end of a turn) is never
 * held back, and a hidden, off-screen or minimized panel paints nothing until it can be seen.
 *
 * Presets: Live (every chunk), Normal (8 a second), Low-power (2 a second, and no decorative animation in the
 * panel), Custom (a number), and Automatic — Normal, or Low-power while the computer runs on a battery at 20% or
 * less (where Windows turns battery saver on by default; the page reads the battery, the host is not asked).
 */
import { contributePreference } from '$lib/stores/preferences.svelte';

export type ChatRefreshMode = 'auto' | 'live' | 'normal' | 'low-power' | 'custom';

const section = 'Agent chats';

export const chatRefreshMode = contributePreference({
  id: 'agentChat.refresh', section, order: 0, title: 'Refresh rate',
  description: 'How often an agent chat repaints while an answer streams in. Lower uses less CPU and battery; the ' +
    'answer is the same, it arrives in fewer, larger steps. A chat nobody can see repaints nothing.',
  type: 'enum', default: 'auto',
  values: [
    { value: 'auto', label: 'Automatic', description: 'Normal, or Low-power on a battery at 20% or less.' },
    { value: 'live', label: 'Live', description: 'Every chunk as it arrives.' },
    { value: 'normal', label: 'Normal', description: '8 times a second.' },
    { value: 'low-power', label: 'Low-power', description: '2 times a second, and no decorative animation in the chat.' },
    { value: 'custom', label: 'Custom', description: 'The number of times a second set below.' },
  ],
});

export const chatRefreshPerSecond = contributePreference({
  id: 'agentChat.refreshPerSecond', section, order: 1, title: 'Custom refresh rate (per second)',
  description: 'Used when the refresh rate is Custom.',
  type: 'number', default: 8, min: 1, max: 60, step: 1, integer: true,
});

export interface ChatRefresh {
  /** Minimum time between paints of a streaming answer; 0 is every chunk. */
  intervalMs: number;
  /** Decorative animation off in the chat. */
  lowPower: boolean;
}

export const NORMAL_PER_SECOND = 8;
export const LOW_POWER_PER_SECOND = 2;

/** Pure: the mode, the custom rate and whether the battery is low → what the panel does. */
export function resolveChatRefresh(mode: string, perSecond: number, batteryLow: boolean): ChatRefresh {
  const every = (n: number) => Math.round(1000 / Math.min(60, Math.max(1, n)));
  switch (mode) {
    case 'live': return { intervalMs: 0, lowPower: false };
    case 'low-power': return { intervalMs: every(LOW_POWER_PER_SECOND), lowPower: true };
    case 'custom': return { intervalMs: every(perSecond), lowPower: false };
    case 'normal': return { intervalMs: every(NORMAL_PER_SECOND), lowPower: false };
    default: return batteryLow ? { intervalMs: every(LOW_POWER_PER_SECOND), lowPower: true } : { intervalMs: every(NORMAL_PER_SECOND), lowPower: false };
  }
}

/** On a battery at 20% or less: the level Windows turns battery saver on at by default. */
export function isBatteryLow(b: { charging: boolean; level: number } | null): boolean {
  return !!b && !b.charging && b.level <= 0.2;
}

function createChatRefresh() {
  let batteryLow = $state(false);
  let watching = false;
  function watchBattery() {
    if (watching || typeof navigator === 'undefined') return;
    watching = true;
    const nav = navigator as Navigator & { getBattery?: () => Promise<EventTarget & { charging: boolean; level: number }> };
    nav.getBattery?.().then((b) => {
      const read = () => { batteryLow = isBatteryLow(b); };
      read();
      b.addEventListener('chargingchange', read);
      b.addEventListener('levelchange', read);
    }).catch(() => { /* no battery API: Automatic is Normal */ });
  }
  return {
    /** Reactive. */
    get current(): ChatRefresh {
      if (chatRefreshMode.value === 'auto') watchBattery();
      return resolveChatRefresh(String(chatRefreshMode.value), Number(chatRefreshPerSecond.value), batteryLow);
    },
  };
}

export const chatRefresh = createChatRefresh();
