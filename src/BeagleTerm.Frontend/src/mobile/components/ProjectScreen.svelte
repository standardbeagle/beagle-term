<script lang="ts">
  /**
   * One project on a phone, in a bottom sheet: its sections are tabs you swipe between (`SwipeTabs`) — its terminals,
   * its messages, and its summary.
   *
   * A project's Terminals tab also starts an agent in it ("Start agent", `StartAgent`): claude or agy, queued on the
   * project's own host through its backlog, which starts it when the host has room; the tab then lists that queue.
   *
   * The summary is the project view's data (#97: timing, agents, resources, builds and tests, features, prompts), asked
   * of this project's host while its tab shows (`ProjectSummary`). Terminals in no project have no summary to ask for.
   */
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import type { ProjectGroup } from '../terminals-model';
  import BottomSheet from './BottomSheet.svelte';
  import SwipeTabs from './SwipeTabs.svelte';
  import TerminalCard from './TerminalCard.svelte';
  import ProjectMessages from './ProjectMessages.svelte';
  import MobileProof from './MobileProof.svelte';
  import ProjectSummary from './ProjectSummary.svelte';
  import StartAgent from './StartAgent.svelte';
  import RunCommand from './RunCommand.svelte';
  import { createProjectAgents, START_AGENTS_SCOPE } from '../project-agents.svelte';
  import type { MobileTransport } from '../transport';
  import type { WindowsShell } from '$lib/utils/windows-shells';
  import { onDestroy, untrack } from 'svelte';
  import ChatRow from './ChatRow.svelte';
  import { CHATS_SCOPE, type MobileChats } from '../chats.svelte';
  import type { Approvals } from '../approvals';

  interface Props {
    store: MobileInboxStore;
    group: ProjectGroup;
    onclose: () => void;
    /** The tab that shows first. */
    tab?: 'terminals' | 'messages' | 'summary';
    /** The wire, for the project's backlog ("Start agent"); absent, the tab offers no agents. */
    transport?: Pick<MobileTransport, 'request' | 'on' | 'onLink'>;
    /** The device's scopes (`agents` = Start agents). */
    scopes?: readonly string[];
    /** The device has Full terminal; null while that is not known. */
    canRun?: boolean | null;
    /** The `/acp` chats: this project's are listed beside its terminals, and "Start agent" can start one. */
    chats?: MobileChats;
    /** For turning agent chats on from "Start agent"; and called when that may have changed what this phone may do. */
    approvals?: Approvals | null;
    onscopes?: () => void;
  }

  let { store, group, onclose, tab, transport, scopes = [], canRun = scopes.includes('terminal'), chats, approvals = null, onscopes }: Props = $props();

  // Listed while the sheet is open.
  const releaseChats = untrack(() => (chats && group.key ? chats.hold() : null));
  onDestroy(() => releaseChats?.());
  const projectChats = $derived(chats && group.key ? chats.forProject(group.key, group.via) : []);

  // The sheet is for one project on one host for as long as it is open (MobileApp mounts one per project, keyed).
  const agents = untrack(() => transport && group.key
    ? createProjectAgents(transport, { key: group.key, name: group.name, hostKey: group.hostKey, via: group.via })
    : null);
  agents?.start();
  onDestroy(() => agents?.stop());

  const TABS = [
    { id: 'terminals', label: 'Terminals' },
    { id: 'messages', label: 'Messages' },
    { id: 'summary', label: 'Summary' }
  ] as const;

  /** The group as the store now has it (a terminal that came or went since the sheet opened). */
  const live = $derived(
    store.terminals.find((h) => h.hostKey === group.hostKey)?.projects.find((g) => g.id === group.id) ?? group
  );
  const messages = $derived(group.key ? store.rowsForProject(group.key, group.hostKey) : []);
  let starting = $state(false);
  let error = $state<string | null>(null);

  /** Opens a terminal from the summary; the sheet closes only when the phone could open it. */
  function jump(processId: string): boolean {
    if (!store.open(processId)) return false;
    onclose();
    return true;
  }

  // A WSL host's Windows shells, beside "New terminal here". Starting any terminal is the Full terminal scope's.
  let windowsShells = $state<WindowsShell[]>([]);
  $effect(() => {
    if (!group.key || !scopes.includes('terminal')) return;
    void store.windowsShells(group).then((found) => { windowsShells = found; });
  });

  async function newTerminal(shell?: string): Promise<void> {
    if (!group.key || starting) return;
    starting = true;
    // Closed as the new terminal comes up, and only then: by the time a slow host answers, another project may be open.
    error = await store.newTerminal({ key: group.key, name: group.name, hostKey: group.hostKey, via: group.via }, shell, onclose);
    starting = false;
  }
</script>

<BottomSheet title={group.name} {onclose} testid="mobile-project-screen">
  <SwipeTabs tabs={TABS} initial={tab} testid="mobile-project-tabs">
    {#snippet panel(id, shown)}
      {#if id === 'terminals'}
        {#each live.cards as card (card.processId)}
          <TerminalCard {card} now={store.now} look={store.look(card.processId)} preview={store.preview(card.processId)}
            onopen={(pid) => { onclose(); store.open(pid); }} onmessages={(pid) => store.showMessages(pid)} />
        {:else}
          <p class="muted">Nothing is running in this project.</p>
        {/each}
        {#if group.key}
          <RunCommand {store} {canRun} {onscopes} onrun={onclose}
            only={{ id: group.id, key: group.key, name: group.name, hostKey: group.hostKey, via: group.via, label: group.name }} />
          <button type="button" class="new" disabled={starting} onclick={() => void newTerminal()} data-testid="mobile-project-new-terminal">
            {starting ? 'Starting…' : 'New terminal here'}
          </button>
          {#each windowsShells as shell (shell.command)}
            <button type="button" class="new" disabled={starting} onclick={() => void newTerminal(shell.command)}
              data-testid="mobile-project-windows-shell" data-shell={shell.command}>
              {shell.title}
            </button>
          {/each}
        {/if}
        {#if error}<p class="error" role="alert">{error}</p>{/if}
        {#if projectChats.length}
          <h3 class="chats-title">Agent chats</h3>
          {#each projectChats as c (c.chatId)}
            <ChatRow chat={c} onopen={() => chats?.open({ chatId: c.chatId, via: c.via, agent: c.agent })} />
          {/each}
        {/if}
        {#if agents}
          <StartAgent {agents} canStart={scopes.includes(START_AGENTS_SCOPE)} onopen={jump}
            canChat={scopes.includes(CHATS_SCOPE)} {scopes} {approvals} {onscopes}
            onstartchat={chats && group.key ? (agent, prompt, rest) => chats.start({ key: group.key!, via: group.via }, agent, prompt, rest) : undefined} />
        {/if}
      {:else if id === 'messages'}
        <ProjectMessages {store} rows={messages} {shown} />
      {:else if group.key}
        <ProjectSummary load={(p) => store.projectSummary(p)} project={{ hostKey: group.hostKey, key: group.key }}
          active={shown} onjump={jump}
          onanswer={scopes.includes('respond') ? (at, promptId, choice) => store.pressChoice(at, promptId, choice) : undefined} />
        {#if shown}<MobileProof {store} hostKey={group.hostKey} project={group.key} />{/if}
      {:else}
        <p class="muted" data-testid="mobile-project-summary-none">These terminals are in no project, so there is no summary.</p>
      {/if}
    {/snippet}
  </SwipeTabs>
</BottomSheet>

<style>
  .muted {
    color: var(--text-muted);
    text-align: center;
    margin-top: 24px;
  }

  .new {
    min-height: 52px;
    border-radius: 14px;
    border: 1px dashed var(--border);
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
  }

  .chats-title {
    font-size: 15px;
    font-weight: 650;
    margin: 8px 4px 0;
  }

  .error {
    color: var(--intent-error);
    font-size: 14px;
  }
</style>
