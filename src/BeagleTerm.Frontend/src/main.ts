import { mount } from 'svelte';
import App from './App.svelte';
import { themeStore } from '$lib/theme/theme.svelte';

themeStore.init(); // apply OS-derived theme to :root before first paint

const app = mount(App, {
  target: document.getElementById('app')!
});

export default app;
