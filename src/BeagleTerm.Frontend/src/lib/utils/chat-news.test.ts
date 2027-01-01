import { describe, expect, it } from 'vitest';
import { chatNews, type ChatNow } from './chat-news';

const now = (state: ChatNow['state'], more: Partial<ChatNow> = {}): ChatNow => ({ state, agent: 'Claude', asks: null, failed: false, ...more });

describe('what a screen reader hears of a chat', () => {
  it('nothing for a chat that is only opened', () => {
    const news = chatNews();
    expect([now('disconnected'), now('ready')].map(news)).toEqual(['', '']);
  });

  it('that a turn ended, each time, and nothing while it runs', () => {
    const news = chatNews();
    expect([now('working'), now('ready'), now('working'), now('working'), now('ready')].map(news))
      .toEqual(['', 'Claude has finished', '', '', 'Claude has finished']);
  });

  it('what the agent asks', () => {
    const news = chatNews();
    expect(news(now('needs-input', { asks: 'asks for your approval: Bash' }))).toBe('Claude asks for your approval: Bash');
    expect(news(now('needs-input', { asks: 'asks: Which branch?' }))).toBe('Claude asks: Which branch?');
    expect(news(now('needs-input'))).toBe('Claude needs you');
  });

  it('that a turn failed, and that the connection is lost and not that a turn ended when it is back', () => {
    const news = chatNews();
    news(now('working'));
    expect(news(now('ready', { failed: true }))).toBe("Claude's turn failed");
    expect([now('disconnected'), now('ready')].map(news)).toEqual(['Claude is disconnected', '']);
  });
});
