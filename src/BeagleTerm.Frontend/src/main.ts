import { mount } from 'svelte';
import App from './App.svelte';
import { installClientDiagnostics } from '$lib/utils/client-diagnostics';
import { themeStore } from '$lib/theme/theme.svelte';

installClientDiagnostics();
themeStore.init(); // apply OS-derived theme to :root before first paint

const app = mount(App, {
  target: document.getElementById('app')!
});

export default app;
