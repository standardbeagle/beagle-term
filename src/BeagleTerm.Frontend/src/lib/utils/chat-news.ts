import type { ActivityState } from './activity-state';

export interface ChatNow {
  state: ActivityState;
  agent: string;
  /** What the agent asks of the user, or null. */
  asks: string | null;
  /** The last turn failed, or the next one would be refused. */
  failed: boolean;
}

/**
 * What to say about a chat as it changes. Empty while the agent works, so that the same news later is news again, and empty for a
 * chat that was only opened: a turn it did not see run has not ended.
 */
export function chatNews(): (now: ChatNow) => string {
  let ran = false;
  let live = false;
  return ({ state, agent, asks, failed }) => {
    const wasLive = live;
    live = state !== 'disconnected';
    switch (state) {
      case 'working': ran = true; return '';
      case 'needs-input': ran = true; return `${agent} ${asks ?? 'needs you'}`;
      case 'stalled': ran = true; return `${agent} has gone quiet`;
      case 'ready':
        if (!ran) return '';
        return failed ? `${agent}'s turn failed` : `${agent} has finished`;
      case 'disconnected': ran = false; return wasLive ? `${agent} is disconnected` : '';
    }
  };
}
