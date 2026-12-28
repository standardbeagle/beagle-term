<script lang="ts">
  /**
   * Settings → Remote access (docs/design/web-client/W3-contract.md §4): use BeagleTerm's inbox from a phone
   * over your tailnet. Nothing here happens on its own — detecting tailscale only reads its status, and the web
   * host is started and published (`tailscale serve`) only when you press the button for it. A device joins by
   * scanning the QR code and being allowed on this computer; Revoke cuts it off at once.
   *
   * A web host on another computer — a server with no desktop window, reached over SSH — is paired from here too
   * (DESIGN.md, "Pairing from another computer"): it registers with that computer's session server, this window asks
   * it for a code through that session server, and its "Allow this device?" card appears in this window.
   */
  import { full } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import { request } from '$lib/stores/rpc';
  import { encodeQr, qrSvgPath } from '$lib/utils/qr-code';
  import { hostLabelOf } from '$lib/utils/host-name';
  import SettingGroup from './kit/SettingGroup.svelte';

  interface Status {
    tailscale: {
      state: 'missing' | 'stopped' | 'running';
      dnsName: string | null;
      serving: boolean;
      /** Published, but no web host runs. */
      unanswered?: boolean;
      url: string | null;
    };
    host: {
      running: boolean;
      port: number | null;
      url: string | null;
      /** Why the host ended by itself and what was done about it. */
      note?: string | null;
      noteAt?: string | null;
    };
    /** Localhost pages on paired phones: `closed` is off because the web host could not use the port, `broken` is shared but not served, `taken` when something else uses every port. Null while the web host is not published. */
    pages?: {
      state: 'on' | 'off' | 'closed' | 'broken' | 'taken' | 'unknown';
      serving: boolean;
      port: number;
      /** The HTTPS ports pages have now, and those the button would add. */
      open: number[];
      more: number[];
      /** Something else uses them now, and turning it on leaves them out. */
      lost: number[];
    } | null;
  }
  interface Device {
    id: string;
    label: string;
    fingerprint: string;
    scopes: string[];
    createdAt: string;
    lastSeenAt: string;
    connected: number;
    /** W6: whether the device gets notifications — `failing` when the last one did not land. */
    push?: 'subscribed' | 'failing' | 'none';
    pushLastOkAt?: string | null;
    /** Approvals: whether the phone registered its Face ID / fingerprint for consent cards. */
    webauthn?: boolean;
  }
  interface PairCode {
    code: string;
    url: string;
    expiresAt: string;
  }
  /** A web host another computer's session server knows about. */
  interface OtherWebHost {
    id: string;
    origin: string;
  }
  interface OtherComputer {
    connectionKey: string;
    hostLabel: string;
    webHosts: OtherWebHost[];
  }

  let status = $state<Status | null>(null);
  /** The web host: a local process this computer runs, not a connection's host. */
  const webHost = $derived(status?.host ?? null);
  let devices = $state<Device[]>([]);
  let pair = $state<PairCode | null>(null);
  let busy = $state<string | null>(null);
  let problem = $state<string | null>(null);
  let now = $state(Date.now());

  const qr = $derived.by(() => {
    if (!pair) return null;
    try {
      return qrSvgPath(encodeQr(pair.url, 'M'));
    } catch {
      return null;
    }
  });
  const pairSecondsLeft = $derived(pair ? Math.max(0, Math.ceil((Date.parse(pair.expiresAt) - now) / 1000)) : 0);

  /** Web hosts on the other computers this window is attached to. */
  let others = $state<OtherComputer[]>([]);
  /** The pairing code shown for one of them (`key` names which), and that web host's devices by key. */
  let otherPair = $state<(PairCode & { key: string }) | null>(null);
  let otherDevices = $state<Record<string, Device[]>>({});
  const otherKey = (h: OtherComputer, w: OtherWebHost) => `${h.connectionKey}|${w.id}`;
  const otherQr = $derived.by(() => {
    if (!otherPair) return null;
    try {
      return qrSvgPath(encodeQr(otherPair.url, 'M'));
    } catch {
      return null;
    }
  });
  const otherSecondsLeft = $derived(otherPair ? Math.max(0, Math.ceil((Date.parse(otherPair.expiresAt) - now) / 1000)) : 0);
  const mmss = (s: number) => `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;

  function messageOf(err: unknown): string {
    return err instanceof Error && err.message ? err.message : 'Remote access is not available right now.';
  }

  async function run(what: string, body: () => Promise<void>) {
    busy = what;
    problem = null;
    try {
      await body();
    } catch (err) {
      problem = messageOf(err);
    } finally {
      busy = null;
    }
  }

  const refresh = () =>
    run('refresh', async () => {
      status = await request<Status>('remote:status');
      devices = (await request<{ devices: Device[] }>('remote:devices')).devices ?? [];
      await findOthers();
    });

  /** Asks every attached computer for its web hosts; one that cannot say is simply not listed. */
  async function findOthers() {
    try {
      others = (await request<{ hosts: OtherComputer[] }>('remote:hostWebHosts', {}, { timeoutMs: 20_000 })).hosts ?? [];
    } catch {
      others = [];
    }
    for (const h of others) for (const w of h.webHosts) void loadOtherDevices(h, w);
  }

  async function loadOtherDevices(h: OtherComputer, w: OtherWebHost) {
    try {
      const r = await request<{ devices: Device[] }>('remote:hostDevices', { connectionKey: h.connectionKey, webHostId: w.id }, { timeoutMs: 15_000 });
      otherDevices = { ...otherDevices, [otherKey(h, w)]: r.devices ?? [] };
    } catch {
      // The web host stopped or did not answer: its row stays, without devices.
    }
  }

  const makeOtherCode = (h: OtherComputer, w: OtherWebHost) =>
    run(`pair:${otherKey(h, w)}`, async () => {
      const code = await request<PairCode>('remote:hostPairCode', { connectionKey: h.connectionKey, webHostId: w.id }, { timeoutMs: 15_000 });
      otherPair = { ...code, key: otherKey(h, w) };
    });

  async function revokeOther(h: OtherComputer, w: OtherWebHost, d: Device) {
    await run(`revoke:${otherKey(h, w)}:${d.id}`, async () => {
      const r = await request<{ devices?: Device[] }>('remote:hostRevoke', { connectionKey: h.connectionKey, webHostId: w.id, deviceId: d.id }, { timeoutMs: 15_000 });
      // A revoke the web host confirmed comes without a list when the list could not be read after it.
      const key = otherKey(h, w);
      otherDevices = { ...otherDevices, [key]: r.devices ?? (otherDevices[key] ?? []).filter((x) => x.id !== d.id) };
    });
    // Not confirmed: show what the web host lists now.
    if (problem) await loadOtherDevices(h, w);
  }

  /** Full terminal, Start agents, Transfer files or Approve for a device paired with a web host on another computer. */
  async function setOtherScope(h: OtherComputer, w: OtherWebHost, d: Device, scope: 'terminal' | 'agents' | 'files' | 'chats' | 'approve', box: HTMLInputElement) {
    const enabled = box.checked;
    await run(`scope:${otherKey(h, w)}:${d.id}`, async () => {
      const r = await request<{ devices: Device[] }>(
        'remote:hostSetScope',
        { connectionKey: h.connectionKey, webHostId: w.id, deviceId: d.id, scope, enabled },
        { timeoutMs: 15_000 }
      );
      otherDevices = { ...otherDevices, [otherKey(h, w)]: r.devices ?? [] };
    });
    if (problem) await loadOtherDevices(h, w);
    // The click already flipped the box, and an unchanged `checked` does not flip it back.
    box.checked = otherDevices[otherKey(h, w)]?.find((x) => x.id === d.id)?.scopes?.includes(scope) ?? false;
  }

  const start = () =>
    run('start', async () => {
      status = await request<Status>('remote:start', {}, { timeoutMs: 30_000 });
    });
  const serve = () =>
    run('serve', async () => {
      status = await request<Status>('remote:serve', {}, { timeoutMs: 30_000 });
    });
  let addingPages = $state(false);
  // Both start the web host again, which can take two stops and two starts; more addresses for pages that are on do not.
  const switchPages = (on: boolean) =>
    run('pages', async () => {
      addingPages = on && status?.pages?.state === 'on';
      try {
        status = await request<Status>(on ? 'remote:pagesOn' : 'remote:pagesOff', {}, { timeoutMs: 150_000 });
      } catch (err) {
        // What is on now may differ from what was shown before.
        status = await request<Status>('remote:status').catch(() => status);
        throw err;
      }
    });
  const addresses = (n: number, more = '') => `${['no', 'one', 'two', 'three', 'four'][n] ?? n} ${more}${n === 1 ? 'address' : 'addresses'}`;
  const listed = (ports: number[]) => (ports.length < 2 ? `port ${ports[0]}` : `ports ${ports.slice(0, -1).join(', ')} and ${ports.at(-1)}`);
  const makeCode = () =>
    run('pair', async () => {
      pair = await request<PairCode>('remote:pairCode');
    });
  /**
   * What a device paired with this computer may do:
   * - terminal (Full terminal): type into plain shells too; takes effect on its open connections at once.
   * - agents (Start agents): queue a claude or agy session in a project, through its host's backlog, and move what waits there.
   * - files (Transfer files): put a file on a terminal's host (and at its prompt, as typing) and save one from it.
   * - chats (Agent chats): see the /acp chats and take part in them (prompts, Stop, permission answers).
   * - approve (Approve): answer consent cards, each answer verified on the phone (Face ID / fingerprint).
   */
  const SCOPE_SETTERS = {
    terminal: 'remote:setFullTerminal',
    agents: 'remote:setStartAgents',
    files: 'remote:setFiles',
    chats: 'remote:setChats',
    approve: 'remote:setApprove'
  } as const;

  async function loadDevices() {
    try {
      devices = (await request<{ devices: Device[] }>('remote:devices')).devices ?? [];
    } catch {
      // Not readable now: the list keeps what was last read.
    }
  }

  async function setScope(d: Device, scope: keyof typeof SCOPE_SETTERS, box: HTMLInputElement) {
    const enabled = box.checked;
    await run(`scope:${scope}:${d.id}`, async () => {
      devices = (await request<{ devices: Device[] }>(SCOPE_SETTERS[scope], { deviceId: d.id, enabled })).devices ?? [];
    });
    if (problem) await loadDevices();
    // The click already flipped the box, and an unchanged `checked` does not flip it back.
    box.checked = devices.find((x) => x.id === d.id)?.scopes?.includes(scope) ?? false;
  }

  /** What the last test push said, per device. */
  let tested = $state<Record<string, { ok: boolean; message: string }>>({});
  const testPush = (d: Device) =>
    run(`push:${d.id}`, async () => {
      const r = await request<{ devices: Device[]; test: { ok: boolean; message: string } }>('remote:testPush', { deviceId: d.id }, { timeoutMs: 15_000 });
      devices = r.devices ?? [];
      tested = { ...tested, [d.id]: r.test };
    });

  const PUSH_WORDS: Record<NonNullable<Device['push']>, string> = {
    subscribed: 'Notifications on',
    failing: 'Notifications failing',
    none: 'Notifications off'
  };

  const revoke = (d: Device) =>
    run(`revoke:${d.id}`, async () => {
      devices = (await request<{ devices: Device[] }>('remote:revoke', { deviceId: d.id })).devices ?? [];
    });

  onMount(() => {
    void refresh();
    const tick = setInterval(() => {
      now = Date.now();
      if (pair && Date.parse(pair.expiresAt) <= now) pair = null;
      if (otherPair && Date.parse(otherPair.expiresAt) <= now) otherPair = null;
    }, 1000);
    // A device that pairs while this page is open shows up without a click.
    const poll = setInterval(() => {
      if (busy) return;
      void loadDevices();
      for (const h of others) for (const w of h.webHosts) void loadOtherDevices(h, w);
    }, 5000);
    return () => {
      clearInterval(tick);
      clearInterval(poll);
    };
  });

  function when(iso: string): string {
    return full(Date.parse(iso));
  }
</script>

<SettingGroup title="Remote access"
  description="See what your agents need and answer them from your phone, over your tailnet. Paired devices can always answer agent questions, watch terminals and type into agents' terminals; they can never change settings. Everything else is off until you allow it per device under &quot;Paired devices&quot; below: Full terminal, Start agents, Transfer files, Agent chats and Approve.">
  {#if status}
    <dl class="ra-status" data-testid="remote-status">
      <dt>Tailscale</dt>
      <dd>
        {#if status.tailscale.state === 'missing'}
          Not installed. <a href="https://tailscale.com/download" target="_blank" rel="noopener noreferrer">Get Tailscale</a>, then press Check again.
        {:else if status.tailscale.state === 'stopped'}
          Installed but not connected. Sign in to Tailscale, then press Check again.
        {:else}
          Connected as <code>{status.tailscale.dnsName}</code>
        {/if}
      </dd>
      <dt>Web host</dt>
      <dd>
        {#if webHost?.running}
          Running on <code>{webHost.url}</code>
        {:else}
          Not running
        {/if}
        {#if webHost?.note}
          <p class="ra-note" data-testid="remote-host-note">
            {#if webHost.noteAt}{when(webHost.noteAt)}:{' '}{/if}{webHost.note}
          </p>
        {/if}
      </dd>
      {#if status.tailscale.state === 'running'}
        <dt>On your tailnet</dt>
        <dd>
          {#if status.tailscale.serving}
            Published at <code>{status.tailscale.url}</code>
          {:else if status.tailscale.unanswered}
            <span data-testid="remote-unanswered">Published at <code>{status.tailscale.url}</code>, but the web host is not running, so phones cannot reach BeagleTerm there. Press Start the web host.</span>
          {:else}
            Not published
          {/if}
        </dd>
      {/if}
    </dl>
  {/if}

  <div class="ra-actions">
    <button class="sk-btn" disabled={busy !== null} onclick={refresh}>Check again</button>
    {#if webHost && !webHost.running}
      <button class="sk-btn sk-btn-primary" disabled={busy !== null} onclick={start} data-testid="remote-start">Start the web host</button>
    {/if}
    {#if webHost?.running && status?.tailscale.state === 'running' && !status.tailscale.serving}
      <button class="sk-btn sk-btn-primary" disabled={busy !== null} onclick={serve} data-testid="remote-serve">
        Publish on my tailnet
      </button>
    {/if}
  </div>
  {#if webHost?.running && status?.tailscale.state === 'running' && !status.tailscale.serving}
    <p class="ra-note">Publishing runs <code>tailscale serve --bg --https=8443</code>, which only devices on your tailnet can reach.</p>
  {/if}
  {#if problem}
    <p class="ra-problem" role="alert" data-testid="remote-problem">{problem}</p>
  {/if}
</SettingGroup>

{#if status?.pages}
  {@const pages = status.pages}
  {@const canTurnOn = pages.state === 'off' || pages.state === 'closed' || pages.state === 'broken'}
  {@const canAdd = pages.state === 'on' && pages.more.length > 0}
  {@const canDrop = pages.state === 'on' && !canAdd && pages.lost.length > 0}
  <SettingGroup title="Pages from this computer"
    description="Open a page that runs on this computer, such as http://localhost:5173, on a paired phone that has Full terminal: press its link on the phone.">
    <p class="ra-pages-state" data-testid="remote-pages-state" data-state={pages.state}>
      {#if pages.state === 'on'}
        On, for {pages.open.length > 1 ? `up to ${pages.open.length} pages at once` : 'one page at a time'} on each phone. A page closes after 15 minutes without use.
      {:else if pages.state === 'closed'}
        Off. The web host could not use port {pages.port} when it started, so BeagleTerm stopped sharing it. Another program may have that port.
      {:else if pages.state === 'broken'}
        Not working: Tailscale and the web host do not agree on the addresses for pages. Turn it on again, or turn it off.
      {:else if pages.state === 'taken'}
        Not available: ports 8444 to 8447 of your tailnet address are all used for something else.
      {:else if pages.state === 'unknown'}
        Tailscale did not say what it shares. Press Check again.
      {:else}
        Off
      {/if}
    </p>
    {#if pages.lost.length > 0}
      <p class="ra-note" data-testid="remote-pages-lost">Something else uses {listed(pages.lost)} of your tailnet address now. A page that opens there does not work until you leave {pages.lost.length > 1 ? 'them' : 'it'} out.</p>
    {/if}
    <div class="ra-actions">
      {#if canTurnOn || canAdd || canDrop}
        <button class="sk-btn" class:sk-btn-primary={canTurnOn} disabled={busy !== null} onclick={() => switchPages(true)} data-testid="remote-pages-on">
          {#if canDrop}
            Leave out {listed(pages.lost)}
          {:else if canAdd}
            Open {addresses(pages.more.length, 'more ')} in your tailnet
          {:else if pages.state === 'broken'}
            Turn on again
          {:else}
            Open {addresses(pages.more.length)} in your tailnet for pages from this computer
          {/if}
        </button>
      {/if}
      {#if pages.state === 'on' || pages.state === 'broken' || (pages.serving && pages.state !== 'unknown')}
        <button class="sk-btn" disabled={busy !== null} onclick={() => switchPages(false)} data-testid="remote-pages-off">Turn off</button>
      {/if}
    </div>
    {#if busy === 'pages'}
      <p class="ra-note" role="status">{addingPages ? 'Tailscale is opening the addresses.' : 'The web host is starting again. Phones reconnect by themselves.'}</p>
    {:else if (canTurnOn || canAdd) && pages.more.length > 0}
      <p class="ra-note">This {canAdd ? '' : 'starts the web host again and '}runs <code>tailscale serve --bg --https=&lt;port&gt; http://127.0.0.1:{pages.port}</code> for {listed(pages.more)}. Each page that is open has an address of its own, so that pages cannot read each other. Only devices on your tailnet can reach it. If another program has the port when the web host starts, BeagleTerm stops sharing it by itself, and you turn it on again here.</p>
    {/if}
  </SettingGroup>
{/if}

{#if webHost?.running}
  <SettingGroup title="Pair a device" description="Scan the code with your phone's camera. This computer then asks you to allow it.">
    {#if pair && qr}
      <div class="ra-pair" data-testid="remote-pair">
        <svg class="ra-qr" viewBox={qr.viewBox} role="img" aria-label="Pairing QR code" shape-rendering="crispEdges">
          <rect width="100%" height="100%" fill="#fff" />
          <path d={qr.d} fill="#000" />
        </svg>
        <div>
          <p class="ra-note">Works once, for {mmss(pairSecondsLeft)}.</p>
          <p class="ra-note">No camera? Open this on the device:</p>
          <code class="ra-url" data-testid="remote-pair-url">{pair.url}</code>
        </div>
      </div>
      {#if status?.tailscale.state !== 'running' || !status.tailscale.serving}
        <p class="ra-note">This address only works on this computer until the web host is published on your tailnet.</p>
      {/if}
    {:else}
      <button class="sk-btn sk-btn-primary" disabled={busy !== null} onclick={makeCode} data-testid="remote-pair-code">Show a pairing code</button>
    {/if}
  </SettingGroup>
{/if}

{#if others.length > 0}
  <SettingGroup title="Web hosts on your other computers"
    description="A web host running on a computer this window is connected to. Pair a phone with it here: scan its code, then allow the device in this window.">
    {#each others as h (h.connectionKey)}
      {#each h.webHosts as w (w.id)}
        {@const key = otherKey(h, w)}
        <div class="ra-other" data-testid="remote-other-host">
          <div class="ra-device">
            <strong>{hostLabelOf(h.connectionKey, h.hostLabel)}</strong>
            <code data-testid="remote-other-origin">{w.origin}</code>
          </div>
          {#if otherPair?.key === key && otherQr}
            <div class="ra-pair" data-testid="remote-other-pair">
              <svg class="ra-qr" viewBox={otherQr.viewBox} role="img" aria-label="Pairing QR code for {hostLabelOf(h.connectionKey, h.hostLabel)}" shape-rendering="crispEdges">
                <rect width="100%" height="100%" fill="#fff" />
                <path d={otherQr.d} fill="#000" />
              </svg>
              <div>
                <p class="ra-note">Works once, for {mmss(otherSecondsLeft)}. The device is then shown here to allow.</p>
                <p class="ra-note">No camera? Open this on the device:</p>
                <code class="ra-url" data-testid="remote-other-pair-url">{otherPair.url}</code>
              </div>
            </div>
          {:else}
            <button class="sk-btn sk-btn-primary" disabled={busy !== null} onclick={() => makeOtherCode(h, w)}
              data-testid="remote-other-pair-code">Show a pairing code</button>
          {/if}
          {#if (otherDevices[key] ?? []).length > 0}
            <ul class="ra-devices">
              {#each otherDevices[key] as d (d.id)}
                <li data-testid="remote-other-device">
                  <div class="ra-device">
                    <strong>{d.label}</strong>
                    <code>{d.fingerprint}</code>
                    {#if d.connected > 0}<span class="sk-badge">connected</span>{/if}
                    <span class="ra-note">Paired {when(d.createdAt)} · last seen {when(d.lastSeenAt)}</span>
                    <label class="ra-scope">
                      <input type="checkbox" checked={d.scopes?.includes('terminal') ?? false} disabled={busy !== null}
                        onchange={(e) => setOtherScope(h, w, d, 'terminal', e.currentTarget)} data-testid="remote-other-full-terminal" />
                      Full terminal: also type into plain shells
                    </label>
                    <label class="ra-scope">
                      <input type="checkbox" checked={d.scopes?.includes('agents') ?? false} disabled={busy !== null}
                        onchange={(e) => setOtherScope(h, w, d, 'agents', e.currentTarget)} data-testid="remote-other-start-agents" />
                      Start agents: start or queue claude or agy in a project, through its host’s backlog, change the order of what waits there, and start, stop and restart add-ons and services
                    </label>
                    <label class="ra-scope">
                      <input type="checkbox" checked={d.scopes?.includes('files') ?? false} disabled={busy !== null}
                        onchange={(e) => setOtherScope(h, w, d, 'files', e.currentTarget)} data-testid="remote-other-files" />
                      Transfer files: attach files to a terminal’s computer and save files from it
                    </label>
                    <label class="ra-scope">
                      <input type="checkbox" checked={d.scopes?.includes('chats') ?? false} disabled={busy !== null}
                        onchange={(e) => setOtherScope(h, w, d, 'chats', e.currentTarget)} data-testid="remote-other-chats" />
                      Agent chats: see the /acp chats and answer them — prompts, Stop, permission requests
                    </label>
                    <label class="ra-scope">
                      <input type="checkbox" checked={d.scopes?.includes('approve') ?? false} disabled={busy !== null}
                        onchange={(e) => setOtherScope(h, w, d, 'approve', e.currentTarget)} data-testid="remote-other-approve" />
                      Approve: answer “allow another client” cards from the phone, with Face ID or a fingerprint each time. The phone can also turn on Agent chats itself, with Face ID once; they stay on until you turn them off here, also when Approve is off
                    </label>
                  </div>
                  <button class="sk-btn sk-btn-danger" disabled={busy !== null} onclick={() => revokeOther(h, w, d)}
                    data-testid="remote-other-revoke">Revoke</button>
                </li>
              {/each}
            </ul>
          {:else if otherDevices[key]}
            <p class="ra-note">No devices paired with it yet.</p>
          {:else}
            <p class="ra-note">Its list of devices has not been read yet.</p>
          {/if}
        </div>
      {/each}
    {/each}
  </SettingGroup>
{/if}

<SettingGroup title="Paired devices">
  {#if devices.length === 0}
    <p class="ra-note">No devices yet.</p>
  {:else}
    <ul class="ra-devices" data-testid="remote-devices">
      {#each devices as d (d.id)}
        <li data-testid="remote-device">
          <div class="ra-device">
            <strong>{d.label}</strong>
            <code>{d.fingerprint}</code>
            {#if d.connected > 0}<span class="sk-badge">connected</span>{/if}
            <span class="ra-note">Paired {when(d.createdAt)} · last seen {when(d.lastSeenAt)}</span>
            <label class="ra-scope">
              <input type="checkbox" checked={d.scopes?.includes('terminal') ?? false} disabled={busy !== null}
                onchange={(e) => setScope(d, 'terminal', e.currentTarget)} data-testid="remote-full-terminal" />
              Full terminal: also type into plain shells
            </label>
            <label class="ra-scope">
              <input type="checkbox" checked={d.scopes?.includes('agents') ?? false} disabled={busy !== null}
                onchange={(e) => setScope(d, 'agents', e.currentTarget)} data-testid="remote-start-agents" />
              Start agents: start or queue claude or agy in a project, through its host’s backlog, change the order of what waits there, and start, stop and restart add-ons and services
            </label>
            <label class="ra-scope">
              <input type="checkbox" checked={d.scopes?.includes('files') ?? false} disabled={busy !== null}
                onchange={(e) => setScope(d, 'files', e.currentTarget)} data-testid="remote-files" />
              Transfer files: attach files to a terminal’s computer and save files from it
            </label>
            <label class="ra-scope">
              <input type="checkbox" checked={d.scopes?.includes('chats') ?? false} disabled={busy !== null}
                onchange={(e) => setScope(d, 'chats', e.currentTarget)} data-testid="remote-chats" />
              Agent chats: see the /acp chats and answer them — prompts, Stop, permission requests
            </label>
            <label class="ra-scope">
              <input type="checkbox" checked={d.scopes?.includes('approve') ?? false} disabled={busy !== null}
                onchange={(e) => setScope(d, 'approve', e.currentTarget)} data-testid="remote-approve" />
              Approve: answer “allow another client” cards from the phone, with Face ID or a fingerprint each time. The phone can also turn on Agent chats itself, with Face ID once; they stay on until you turn them off here, also when Approve is off
            </label>
            {#if d.scopes?.includes('approve')}
              <span class="ra-note" data-testid="remote-webauthn-state">
                {d.webauthn ? 'Face ID / fingerprint set up on the phone.' : 'Not set up yet: on the phone, tap “Set up Face ID” at the bottom of the inbox.'}
              </span>
            {/if}
            <span class="ra-push" data-push={d.push ?? 'none'} data-testid="remote-push-state">
              {PUSH_WORDS[d.push ?? 'none']}{#if d.push === 'none'}{' '}(turn them on from the phone){/if}
            </span>
            {#if d.push && d.push !== 'none' && webHost?.running}
              <button class="sk-btn" disabled={busy !== null} onclick={() => testPush(d)} data-testid="remote-test-push">Send a test notification</button>
            {/if}
            {#if tested[d.id]}
              <span class={tested[d.id].ok ? 'ra-note' : 'ra-problem'} role="status" data-testid="remote-test-result">{tested[d.id].message}</span>
            {/if}
          </div>
          <button class="sk-btn sk-btn-danger" disabled={busy !== null} onclick={() => revoke(d)} data-testid="remote-revoke">Revoke</button>
        </li>
      {/each}
    </ul>
  {/if}
</SettingGroup>

<style>
  .ra-status {
    display: grid;
    grid-template-columns: max-content 1fr;
    gap: 6px 16px;
    margin: 0 0 12px;
    font-size: 0.9em;
  }
  .ra-status dt {
    color: var(--text-muted);
  }
  /* The same distance to the buttons below as .ra-status keeps. */
  .ra-pages-state {
    margin: 0 0 12px;
  }
  .ra-note {
    margin: 2px 0 0;
    color: var(--text-muted);
  }
  .ra-status dd {
    margin: 0;
  }
  .ra-actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }
  .ra-note {
    margin: 6px 0;
    font-size: 0.8em;
    color: var(--text-muted);
  }
  .ra-problem {
    margin: 8px 0;
    font-size: 0.85em;
    color: var(--intent-error);
  }
  .ra-pair {
    display: flex;
    gap: 16px;
    align-items: flex-start;
    flex-wrap: wrap;
  }
  .ra-qr {
    width: 200px;
    height: 200px;
    flex: none;
  }
  .ra-url {
    display: block;
    font-size: 0.8em;
    overflow-wrap: anywhere;
    user-select: all;
  }
  .ra-other {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 8px 0 12px;
    border-bottom: 1px solid var(--border);
  }
  .ra-scope {
    display: flex;
    gap: 6px;
    align-items: center;
    font-size: 0.85em;
  }
  .ra-push {
    font-size: 0.85em;
  }
  .ra-push[data-push='failing'] {
    color: var(--intent-warning);
  }
  .ra-push[data-push='none'] {
    color: var(--text-muted);
  }
  .ra-devices {
    list-style: none;
    margin: 0;
    padding: 0;
  }
  .ra-devices li {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    padding: 8px 0;
    border-bottom: 1px solid var(--border);
  }
  .ra-device {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 8px;
  }
  code {
    font-family: var(--font-mono, monospace);
  }
</style>
