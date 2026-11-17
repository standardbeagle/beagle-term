import { mount } from 'svelte';
import App from './App.svelte';
import { installClientDiagnostics } from '$lib/utils/client-diagnostics';
import { themeStore } from '$lib/theme/theme.svelte';
import { pageVisibility } from '$lib/stores/page-visibility.svelte';
import { on } from '$lib/stores/messages';

installClientDiagnostics();
themeStore.init(); // apply OS-derived theme to :root before first paint
// Periodic work and animations pause while nobody can see the page. The host reports minimize and
// restore itself: WebView2 does not mark the document hidden when its window is minimized.
pageVisibility.start();
on<{ minimized?: boolean }>('window:state', (payload) => pageVisibility.setMinimized(payload?.minimized === true));

const app = mount(App, {
  target: document.getElementById('app')!
});

export default app;
