import { mount } from 'svelte';
import AppRoot from './AppRoot.svelte';
import { installClientDiagnostics, setDiagnosticSink } from '$lib/utils/client-diagnostics';
import { themeStore } from '$lib/theme/theme.svelte';
import { pageVisibility } from '$lib/stores/page-visibility.svelte';
import { on, send } from '$lib/stores/messages';

installClientDiagnostics();
// Uncaught and render failures reach the GUI's debug log as `[ClientError]` (client-diagnostics.ts).
setDiagnosticSink((d) => send('diag:clientError', d));
themeStore.init(); // apply OS-derived theme to :root before first paint
// Periodic work and animations pause while nobody can see the page. The host reports minimize and
// restore itself: WebView2 does not mark the document hidden when its window is minimized.
pageVisibility.start();
on<{ minimized?: boolean }>('window:state', (payload) => pageVisibility.setMinimized(payload?.minimized === true));

const app = mount(AppRoot, {
  target: document.getElementById('app')!
});

export default app;
