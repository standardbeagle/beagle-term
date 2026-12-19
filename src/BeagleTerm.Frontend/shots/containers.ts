import { mount } from 'svelte';
import ExecutionBlock from '../src/lib/components/ExecutionBlock.svelte';
import TileHeader from '../src/lib/components/TileHeader.svelte';
import CommandInput from '../src/lib/components/CommandInput.svelte';
import { themeStore } from '../src/lib/theme/theme.svelte';
import { settingsStore } from '../src/lib/stores/settings.svelte';
import { formatTileTitle } from '../src/lib/utils/tile-title';

const params = new URLSearchParams(location.search);
themeStore.init();
themeStore.setMode(params.get('theme') === 'light' ? 'light' : 'dark');
const which = params.get('case') ?? 'shell';
const width = Number(params.get('w') ?? 760);
const top = params.get('input') === 'top';
if (top) settingsStore.setInputPosition('top');

const t = (content: string) => ({ type: 'text', block: { content, stream: 'stdout', timestamp: new Date().toISOString() } });
const done = (id: string, command: string, out: string) => ({
  id, command, sessionId: 'sm-1', sessionManagerId: 'sm-1', startTime: new Date(), endTime: new Date(), exitCode: 0, outputs: [t(out)]
});
const xterm = {
  id: 'x1', command: 'claude', sessionId: 'sm-1', sessionManagerId: 'sm-1', startTime: new Date(),
  outputs: [{ type: 'pty', command: 'claude', args: [], attachSessionId: 'p-1', sessionManagerId: 'sm-1' }]
};

const root = document.getElementById('root')!;
const caseEl = document.createElement('div'); caseEl.className = 'case'; caseEl.id = 'case'; root.appendChild(caseEl);
const frame = document.createElement('div'); frame.className = top ? 'terminal input-top' : 'terminal'; frame.style.width = `${width}px`;
frame.style.height = which === 'shell' ? '330px' : '460px';
caseEl.appendChild(frame);

const title = document.createElement('div'); title.className = 'pane-title tile-row lone focused'; frame.appendChild(title);
const machine = { text: 'devbox', chip: false, title: 'devbox' };
mount(TileHeader, { target: title, props: {
  title: formatTileTitle(settingsStore.tileTitleShell, { name: 'pwsh', host: machine }),
  headerState: { orb: 'shell', word: null, label: 'at its prompt', tone: null }, machine
} as never });

const out = document.createElement('div'); out.className = 'output-container'; frame.appendChild(out);
const block = (execution: unknown, extra: Record<string, unknown> = {}) => {
  const slot = document.createElement('div'); out.appendChild(slot);
  mount(ExecutionBlock, { target: slot, props: { execution, isFullscreen: false, inShell: true, homeHost: 'devbox', ...extra } as never });
};
block(done('e1', 'git status', 'On branch main\nnothing to commit, working tree clean'));
block(done('e2', 'ls', 'README.md  docs  src  tests'));
if (which !== 'shell') block(xterm, { liveSessionId: 'p-1', isFullscreen: which === 'fullscreen', onToggleFullscreen: () => {}, onStop: () => {}, onDock: () => {} });

const slot = document.createElement('div'); slot.className = 'command-input-slot'; frame.appendChild(slot);
const context = new Map<unknown, unknown>([['overlay-manager', { activeOverlay: null }]]);
mount(CommandInput, { target: slot, props: { desktopId: 'd1' } as never, context });
document.body.dataset.ready = '1';
