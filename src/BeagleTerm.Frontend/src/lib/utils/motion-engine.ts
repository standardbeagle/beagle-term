/**
 * Which engine draws the page, for the one place motion depends on it: a turning ring's timing.
 *
 * On Chromium (WebView2 on Windows, the dev browser) a compositor transform animation with `steps(48)` over its 1.6 s
 * turn makes Chromium produce exactly 30 frames a second instead of 60, and the arc's soft tail hides the step:
 * measured, 20 rings 15% → 9% of a core. On WebKit (WebKitGTK on Linux, WKWebView on macOS) a STEPPED transform is
 * repainted on every step and costs more than the smooth turn, which it hands to the compositor — so everything that
 * is not Chromium keeps the smooth turn.
 *
 * Detected once at startup and written to the root (`data-engine`); CSS reads `--ring-turn-timing` (global.css).
 */
export type MotionEngine = 'chromium' | 'webkit' | 'other';

export function detectMotionEngine(userAgent: string): MotionEngine {
  // WebView2 and Edge say "Edg/…" beside "Chrome/…"; every Chromium says "Chrome/" or "Chromium/". WebKit's
  // Safari-compatible UA says "AppleWebKit" and never "Chrome".
  if (/\b(?:Chrome|Chromium|HeadlessChrome)\/\d/.test(userAgent)) return 'chromium';
  if (/AppleWebKit\//.test(userAgent)) return 'webkit';
  return 'other';
}

/** Marks the root once. Returns what it found. */
export function applyMotionEngine(doc: Document = document, userAgent: string = navigator.userAgent): MotionEngine {
  const engine = detectMotionEngine(userAgent);
  doc.documentElement.dataset.engine = engine;
  return engine;
}
