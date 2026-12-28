import { mount } from 'svelte';
import { themeStore } from '../src/lib/theme/theme.svelte';

const params = new URLSearchParams(location.search);
themeStore.init();
themeStore.setMode(params.get('theme') === 'light' ? 'light' : 'dark');
const root = document.getElementById('root')!;

async function desktop() {
  const { default: ExecutionBlock } = await import('../src/lib/components/ExecutionBlock.svelte');
  const { default: TileHeader } = await import('../src/lib/components/TileHeader.svelte');
  const { default: CommandInput } = await import('../src/lib/components/CommandInput.svelte');
  const { settingsStore } = await import('../src/lib/stores/settings.svelte');
  const { formatTileTitle } = await import('../src/lib/utils/tile-title');
  const { processStore } = await import('../src/lib/stores/process.svelte');
  processStore.initialize();
  const box = (cls: string, parent: Element) => parent.appendChild(Object.assign(document.createElement('div'), { className: cls }));
  const caseEl = box('case', root);
  caseEl.id = 'case';
  const frame = box('terminal', caseEl);
  const machine = { text: 'quarry', chip: false, title: 'quarry' };
  mount(TileHeader, { target: box('pane-title tile-row lone focused', frame), props: {
    title: formatTileTitle(settingsStore.tileTitleShell, { name: 'bash', host: machine }),
    headerState: { orb: 'shell', word: null, label: 'at its prompt', tone: null }, machine
  } as never });
  const out = box('output-container', frame);
  mount(ExecutionBlock, { target: box('', out), props: {
    execution: { id: 'x1', command: 'claude', sessionId: 'sm-1', sessionManagerId: 'sm-1', startTime: new Date(),
      outputs: [{ type: 'pty', command: 'claude', args: [], attachSessionId: 'p-1', sessionManagerId: 'sm-1' }] },
    isFullscreen: false, inShell: true, homeHost: 'This PC', liveSessionId: 'p-1', onToggleFullscreen: () => {}, onStop: () => {}, onDock: () => {}
  } as never });
  mount(CommandInput, { target: box('command-input-slot', frame), props: { desktopId: 'd1' } as never,
    context: new Map<unknown, unknown>([['overlay-manager', { activeOverlay: null }]]) });
}

/** The phone's own view over a transport that goes to the same terminal. */
async function phone() {
  await import('../src/mobile/mobile.css');
  const { default: TerminalView } = await import('../src/mobile/components/TerminalView.svelte');
  const { RpcError } = await import('../src/lib/stores/rpc');
  const daemon = (window as never as { daemon: Record<string, any> }).daemon;
  const links = new Set<(s: string, again: boolean) => void>();
  let screen: ((p: unknown) => void) | null = null;
  const show = () => screen?.({ watchId: 'w', event: { type: 'snapshot', seq: 1, cols: 44, rows: 18, state: 'working', cursor: { row: 5, col: 2 + daemon.box.length }, lines: daemon.lines() } });
  daemon.cols = 44;
  daemon.phoneLink = (up: boolean) => { daemon.up = up; for (const l of links) l(up ? 'connected' : 'disconnected', true); };
  const transport = {
    name: 'dev', start: async () => ({ kind: 'ready' }), saveFile: async () => ({ name: '', size: 0 }), scopes: async () => ['observe', 'respond'],
    async request(method: string, p: any) {
      if (!daemon.up) return { ok: false, error: new RpcError('disconnected', method, 'c', 'the link is away') };
      if (method === 'screen:watch') { setTimeout(show, 5); return { ok: true, value: { watchId: 'w' } }; }
      if (method !== 'screen:input') return { ok: true, value: {} };
      const { seq, run, place } = p.typed;
      if (run !== daemon.run) [daemon.run, daemon.through] = [run, 0];
      if (daemon.silent) return new Promise(() => {});
      if (seq > daemon.through) {
        if (place && place !== daemon.place) return { ok: false, error: new RpcError('backend', method, 'c', 'Not typed', { code: 'typed-elsewhere', typedThrough: daemon.through }) };
        daemon.got.push(atob(p.data));
        daemon.box += atob(p.data).replace(/[^ -~]/g, '');
        daemon.through = seq;
        show();
      }
      return { ok: true, value: { typed: { run, through: daemon.through, shows: 'box', place: daemon.place } } };
    },
    on: (type: string, h: (p: unknown) => void) => { if (type === 'screen:event') screen = h; return () => {}; },
    onLink: (h: (s: string, again: boolean) => void) => { links.add(h); return () => links.delete(h); },
    linkStatus: () => (daemon.up ? 'connected' : 'disconnected')
  };
  root.id = 'case';
  const { phoneTyping } = await import('../src/mobile/typed-keys.svelte');
  daemon.phoneType = (text: string) => phoneTyping(transport as never, 'p-1').type(text);
  mount(TerminalView, { target: root, props: {
    transport, target: { processId: 'p-1', sessionManagerId: null, agent: 'claude' }, name: 'claude: retry rule', scopes: ['observe', 'respond'], onclose: () => {}
  } as never });
}

await (params.has('phone') ? phone() : desktop());
document.body.dataset.ready = '1';
