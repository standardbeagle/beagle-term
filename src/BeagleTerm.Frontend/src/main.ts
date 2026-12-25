import { mount } from 'svelte';
import AppRoot from './AppRoot.svelte';
import { installClientDiagnostics, setDiagnosticSink } from '$lib/utils/client-diagnostics';
import { themeStore } from '$lib/theme/theme.svelte';
import { pageUse } from '$lib/stores/page-use';
import { pageVisibility } from '$lib/stores/page-visibility.svelte';
import { startAnimationBudget } from '$lib/utils/animation-budget';
import { applyMotionEngine } from '$lib/utils/motion-engine';
import { motion } from '$lib/stores/motion.svelte';
import { viewerFormatsStore } from '$lib/stores/viewer-formats.svelte';
import { on, send } from '$lib/stores/messages';

installClientDiagnostics();
// Uncaught and render failures reach the GUI's debug log as `[ClientError]` (client-diagnostics.ts).
setDiagnosticSink((d) => send('diag:clientError', d));
themeStore.init(); // apply OS-derived theme to :root before first paint
// A turning ring runs at 30 fps on Chromium and smoothly elsewhere (motion-engine.ts): decided once, here.
applyMotionEngine();
// How much the window may move — full / calm / static — is the host's to decide (MotionTierDecider.cs); the page tells
// it the user's setting and prefers-reduced-motion and applies the answer as data-motion.
motion.start();
// How the user reads dates and times: the page formats by it, and each host is told for the text it writes itself.
viewerFormatsStore.start();
// Periodic work and animations pause while nobody can see the page. The host reports minimize and
// restore itself: WebView2 does not mark the document hidden when its window is minimized.
pageVisibility.start();
pageUse.start();
// No CSS loop runs forever (animation-budget.ts); in the full motion tier the working ring and orb are exempt.
startAnimationBudget(() => motion.tier);
on<{ minimized?: boolean }>('window:state', (payload) => pageVisibility.setMinimized(payload?.minimized === true));

const app = mount(AppRoot, {
  target: document.getElementById('app')!
});

export default app;
