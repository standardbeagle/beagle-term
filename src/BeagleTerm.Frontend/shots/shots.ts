import { mount } from 'svelte';
import DesktopRow from '../src/lib/components/rail/DesktopRow.svelte';
import { themeStore } from '../src/lib/theme/theme.svelte';
import { liveUpgradeStore } from '../src/lib/stores/live-upgrade.svelte';

themeStore.init();
const which = new URLSearchParams(location.search).get('case') ?? 'after';
const remote = { label: 'devbox', title: 'ssh devbox', state: 'connected', color: undefined };
let host: Record<string, unknown> = { ...remote };
if (which === 'after') {
  liveUpgradeStore.apply({ connectionKey: 'me@devbox:22', phase: 'pending', fromVersion: '1.4.0', toVersion: '1.5.0', detail: 'waiting for 1 chat' } as never);
  host = { ...remote, upgrade: liveUpgradeStore.statusOf('me@devbox:22') };
}
const root = document.getElementById('root')!;
const box = document.createElement('div'); box.className = 'case'; box.id = 'case'; root.appendChild(box);
mount(DesktopRow, { target: box, props: {
  desktop: { id: 'd1', name: 'claude: refactor', processes: [{ id: 'p1' }] },
  isActive: true, canClose: true, collapsed: false, executing: true,
  onActivate: () => {}, onClose: () => {}, onRename: () => {}, host
} as never });
