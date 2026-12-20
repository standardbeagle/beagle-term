// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';
import { applyMotionEngine, detectMotionEngine } from './motion-engine';

describe('detectMotionEngine', () => {
  it('reads WebView2 / Edge as Chromium', () => {
    expect(detectMotionEngine('Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0')).toBe('chromium');
  });

  it('reads headless Chromium as Chromium', () => {
    expect(detectMotionEngine('Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/133.0.0.0 Safari/537.36')).toBe('chromium');
  });

  it('reads WebKitGTK and WKWebView as WebKit, which keeps the smooth turn', () => {
    expect(detectMotionEngine('Mozilla/5.0 (X11; Ubuntu; Linux x86_64) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15')).toBe('webkit');
    expect(detectMotionEngine('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko)')).toBe('webkit');
  });

  it('marks the root', () => {
    expect(applyMotionEngine(document, 'Chrome/120.0')).toBe('chromium');
    expect(document.documentElement.dataset.engine).toBe('chromium');
  });
});
