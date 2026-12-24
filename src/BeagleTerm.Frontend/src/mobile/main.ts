/**
 * The phone's entry (`mobile.html`, served at `/m/`; DESIGN.md "Mobile UI"). A separate bundle from the
 * desktop window's `main.ts`: it shares the wire, the theme and a few presentational pieces, and never the
 * desktop's state (`mobile-import-boundary.test.ts`).
 */
import { mount } from 'svelte';
import '../styles/global.css';
import './mobile.css';
import MobileApp from './MobileApp.svelte';
import { themeStore } from '$lib/theme/theme.svelte';
import { followSystem } from '$lib/utils/formats.svelte';

themeStore.init(); // follow the phone's light/dark setting before first paint
followSystem(); // its dates and times too: a phone travels

const app = mount(MobileApp, { target: document.getElementById('app')! });

export default app;
