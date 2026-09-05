<script lang="ts">
  import Terminal from '$lib/components/Terminal.svelte';
  import FileEditor from '$lib/components/FileEditor.svelte';
  import ViewerOverlay from '$lib/components/viewers/ViewerOverlay.svelte';
  import ClaudeChat from '$lib/components/ClaudeChat.svelte';
  import CopilotChat from '$lib/components/CopilotChat.svelte';
  import AcpChat from '$lib/components/AcpChat.svelte';
  import IframeView from '$lib/components/IframeView.svelte';
  import ConnectionAutocomplete from '$lib/components/ConnectionAutocomplete.svelte';
  import WidgetPanel from '$lib/components/widgets/WidgetPanel.svelte';
  import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
  import { untrack, tick } from 'svelte';
  import { onMount } from 'svelte';

  /**
   * Restarts a chat: close the recovered one (its teardown forgets the transcript and the
   * record), let the component unmount, then open a fresh one carrying the restart's init. The
   * tick between is load-bearing — close and open in one turn would leave the same component
   * mounted with a session it never set up.
   */
  async function restartChat(
    chat: { close: () => void; open: (init: Record<string, unknown>) => void },
    init: Record<string, unknown>
  ) {
    chat.close();
    await tick();
    chat.open(init);
  }
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { provideDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import type { DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';
  import { on } from '$lib/stores/messages';
  import { connectionKeyFromUri, connectionStore, formatFailureReason } from '$lib/stores/connection.svelte';
  import { uploadPercent } from '$lib/utils/connection-stages';
  import ConnectionProgressDetail from '$lib/components/ConnectionProgressDetail.svelte';

  const activeSessionManagerId = $derived(desktopStore.activeForegroundProcess?.sessionManagerId);
  // One session-owned cwd (sessionManagerStore.getCwd). This used to prefer the legacy env
  // context for LOCAL sessions — a different runspace that never sees `cd` — so a local editor
  // or agent opened in a directory the prompt had long since left.
  const activeCwd = $derived(sessionManagerStore.getCwd(activeSessionManagerId));

  // NOTE: agents are deliberately passed NO cwd. The backend resolves it from the session named
  // by sessionManagerId, by asking the session server (sm.get-env) for that session manager's
  // live working directory — see SessionScope / SessionCwd. `cd` runs inside the session's
  // runspace like any other command and the server re-reads the runspace's location afterwards,
  // so the server already holds the only correct answer; a GUI copy could only go stale, and on
  // a remote host would name a directory on the wrong machine.

  interface ConnectionSelection {
    kind: string;
    name: string;
    uri?: string;
  }

  interface Props {
    overlay: DesktopOverlayState;
    isEmptyDesktop: boolean;
    isActive?: boolean;
    /** The desktop this stack renders — forwarded to Terminal so its execution
     * list is scoped to this desktop (stable across other desktops' switches). */
    desktopId?: string;
    onSelectConnection: (connection: ConnectionSelection) => void;
    onRunCommand: (command: string) => void;
    onCopilotInsertCommand: (command: string) => void;
  }

  let {
    overlay,
    isEmptyDesktop,
    isActive = true,
    desktopId,
    onSelectConnection,
    onRunCommand,
    onCopilotInsertCommand
  }: Props = $props();

  const overlayManager = getOverlayManager();

  // Panels are per desktop, so a panel spawned on one desktop does not follow the user to another.
  const widgetPanels = $derived(widgetPanelStore.panelsFor(desktopId ?? null));


  // Doctor results by connectionKey — populated by workspace:doctor-result events
  let doctorResults = $state<Map<string, { stage: string; status: string; message: string; fix?: string; fixAction?: string }[]>>(new Map());
  let doctorExpanded = $state<Map<string, boolean>>(new Map());

  onMount(() => {
    const unsub = on<{ connectionKey: string; results: { stage: string; status: string; message: string; fix?: string; fixAction?: string }[] }>(
      'workspace:doctor-result',
      (payload) => {
        const next = new Map(doctorResults);
        next.set(payload.connectionKey, payload.results);
        doctorResults = next;
      }
    );
    return () => {
      unsub();
    };
  });

  // Derive connectionKey for the active foreground process
  const activeConnectionKey = $derived.by(() => {
    const proc = desktopStore.activeForegroundProcess;
    if (!proc?.sessionManagerId) return undefined;
    const sm = sessionManagerStore.getSessionManager(proc.sessionManagerId);
    return connectionKeyFromUri(sm?.connectionUri ?? undefined);
  });

  // Provide desktop lifecycle context so descendant components can register
  // onHide/onShow callbacks that fire on desktop visibility changes.
  const lifecycle = provideDesktopLifecycle(() => isActive);

  // Track previous isActive to detect transitions (hide/show).
  // Use untrack() around the fire calls so that any $state mutations
  // inside onShow/onHide callbacks don't create a dependency cycle
  // back to this effect (prevents effect_update_depth_exceeded).
  let lifecycleInitialized = false;
  $effect(() => {
    const active = isActive;
    if (!lifecycleInitialized) {
      lifecycleInitialized = true;
      return;
    }
    untrack(() => {
      if (active) {
        lifecycle.fireShow();
      } else {
        lifecycle.fireHide();
      }
    });
  });

  // Derive overlay visibility — use $derived instead of $effect + $state
  // to avoid effect_update_depth_exceeded on desktop switch.
  const hasOverlay = $derived(
    overlay.editingFilePath != null ||
    overlay.viewerFilePath != null ||
    overlay.claude.isForeground ||
    overlay.copilot.isForeground ||
    overlay.acp.isForeground ||
    overlay.iframeState != null
  );

  // Connection state for the active foreground process
  const foregroundProcess = $derived(desktopStore.activeForegroundProcess);
  const activeSmState = $derived(
    foregroundProcess ? sessionManagerStore.getStateForProcess(foregroundProcess) : undefined
  );
  const showReconnectBanner = $derived(
    activeSmState === 'disconnected' ||
    activeSmState === 'failed' ||
    activeSmState === 'reconnecting'
  );

  // Stage progress from connection store — used to show upload progress in reconnect banner
  const activeConnectionState = $derived(
    activeConnectionKey ? connectionStore.getConnectionState(activeConnectionKey) : undefined
  );
  const activeStageMessage = $derived(
    activeConnectionState?.stageMessage ?? null
  );
  // Shared with the connection picker so the two cannot disagree about what upload progress is.
  const uploadPct = $derived(
    uploadPercent(activeConnectionState?.stage, activeStageMessage)
  );
  const isUploadStage = $derived(uploadPct !== null);
</script>

<!-- View switching: CSS-based hiding preserves state and avoids jarring transitions -->
{#if isEmptyDesktop && !hasOverlay}
  <ConnectionAutocomplete
    mode="empty-desktop"
    onSelectConnection={onSelectConnection}
    onRunCommand={onRunCommand}
    onClose={() => {}}
  />
{:else}
  <div class="overlay-layer" class:hidden={hasOverlay}>
    {#if showReconnectBanner && activeSessionManagerId}
      <div
        class="reconnect-banner"
        class:reconnecting={activeSmState === 'reconnecting'}
        class:failed={activeSmState === 'failed'}
        class:disconnected={activeSmState === 'disconnected'}
      >
        <span class="reconnect-icon">
          {#if activeSmState === 'reconnecting'}
            <span class="spinner"></span>
          {:else}
            !
          {/if}
        </span>
        <span class="reconnect-message">
          {#if activeSmState === 'reconnecting'}
            {#if activeStageMessage}
              {activeStageMessage}
            {:else}
              Reconnecting...
            {/if}
          {:else if activeSmState === 'failed'}
            {activeConnectionState ? formatFailureReason(activeConnectionState) : 'Connection failed'}
          {:else}
            Connection lost
          {/if}
        </span>
        {#if isUploadStage && uploadPct !== null}
          <span class="upload-progress-bar">
            <span class="upload-progress-fill" style="width: {uploadPct}%"></span>
          </span>
        {/if}
        <div class="reconnect-actions">
          {#if activeSmState === 'reconnecting'}
            <button
              type="button"
              class="reconnect-btn cancel"
              onclick={() => sessionManagerStore.cancelReconnect(activeSessionManagerId!)}
            >
              Cancel
            </button>
          {:else}
            <button
              type="button"
              class="reconnect-btn primary"
              onclick={() => sessionManagerStore.reconnect(activeSessionManagerId!)}
            >
              Reconnect
            </button>
          {/if}
        </div>
      </div>
      <!-- The banner's one line says what the connect is doing NOW; the trail says what it has
           already done and how long each step took. On a failure it is the last thing that
           worked, which is where diagnosis starts. -->
      {#if activeConnectionState?.stages?.length}
        <div class="reconnect-progress">
          <ConnectionProgressDetail
            stages={activeConnectionState.stages}
            live={activeSmState === 'reconnecting'}
            limit={5}
          />
        </div>
      {/if}
      {#if activeSmState === 'failed' && activeConnectionKey && doctorResults.has(activeConnectionKey)}
        {@const results = doctorResults.get(activeConnectionKey)!}
        {@const expanded = doctorExpanded.get(activeConnectionKey) ?? false}
        <div class="doctor-section">
          <button
            type="button"
            class="doctor-toggle"
            onclick={() => {
              const next = new Map(doctorExpanded);
              next.set(activeConnectionKey, !expanded);
              doctorExpanded = next;
            }}
          >
            <span class="doctor-toggle-icon">{expanded ? '▼' : '►'}</span>
            Diagnostics
          </button>
          {#if expanded}
            <ul class="doctor-results">
              {#each results as result (result.stage)}
                <li class="doctor-result doctor-result--{result.status}">
                  <span class="doctor-stage">{result.stage}</span>
                  <span class="doctor-message">{result.message}</span>
                  {#if result.fix}
                    <span class="doctor-fix">{result.fix}</span>
                  {/if}
                </li>
              {/each}
            </ul>
          {/if}
        </div>
      {/if}
    {/if}
    <Terminal
      bind:this={overlay.terminalRef}
      {desktopId}
      onPtyRequest={(event) => overlayManager.handlePtyRequest(overlay, event)}
      onViewRequest={(filePath) => overlayManager.openViewer(overlay, filePath)}
    />

    <!--
      Widget panels sit beside the terminal rather than inside its output, because they outlive the
      execution that spawned them: a panel keeps reporting on its repository while further commands
      run. Keyed by id so Svelte never reuses one panel's DOM for another repository.
    -->
    {#if desktopId && widgetPanels.length > 0}
      <div class="widget-panels">
        {#each widgetPanels as panel (panel.id)}
          <WidgetPanel
            {panel}
            onDisconnect={(id) => widgetPanelStore.disconnect(desktopId!, id)}
            onReconnect={(id) => widgetPanelStore.reconnect(desktopId!, id)}
            onClose={(id) => widgetPanelStore.close(desktopId!, id)}
            onData={(id, data) => widgetPanelStore.applyData(desktopId!, id, data)}
          />
        {/each}
      </div>
    {/if}
  </div>
{/if}

<!-- File Editor overlay (for /edit command) -->
{#if overlay.editingFilePath}
  <div class="overlay-layer editor-layer">
    <FileEditor
      filePath={overlay.editingFilePath}
      sessionId={desktopStore.activeSessionId}
      savedContent={overlay.editorContent}
      savedDirty={overlay.editorDirty}
      onClose={() => overlayManager.closeEditor(overlay)}
      onBufferChange={(content, dirty) => overlayManager.updateEditorBuffer(overlay, content, dirty)}
    />
  </div>
{/if}

<!-- File Viewer overlay (for /view command) -->
{#if overlay.viewerFilePath}
  <div class="overlay-layer viewer-layer">
    <ViewerOverlay
      filePath={overlay.viewerFilePath}
      cache={overlay.viewerCache}
      onCacheChange={(cache) => { overlay.viewerCache = cache; }}
      onClose={() => overlayManager.closeViewer(overlay)}
    />
  </div>
{/if}

<!-- Claude Chat overlay (for /claude command) - kept alive when backgrounded -->
{#if overlay.claude.active}
  <div class="overlay-layer claude-layer" class:hidden={overlay.claude.backgrounded}>
    <ClaudeChat
      session={overlay.claude}
      args={overlay.claude.init?.args as string[] ?? []}
      initialPrompt={overlay.claude.init?.initialPrompt}
      cwd={activeCwd}
      terminalSessionId={desktopStore.activeSessionId}
      sessionManagerId={overlay.claude.init?.sessionManagerId as string | undefined}
      {desktopId}
      attachProcessId={overlay.claude.init?.attachProcessId as string | undefined}
      recovered={overlay.claude.init?.recovered as boolean | undefined}
      resumeSessionId={overlay.claude.init?.resumeSessionId as string | undefined}
      onRestart={(init) => void restartChat(overlay.claude, {
        args: init.args,
        resumeSessionId: init.resumeSessionId,
        sessionManagerId: overlay.claude.init?.sessionManagerId
      })}
      onClose={() => overlay.claude.close()}
      onBackground={() => overlay.claude.background(() => overlay.terminalRef?.focusInput())}
    />
  </div>
{/if}

<!-- Copilot Chat overlay (for /pilot command) - kept alive when backgrounded -->
{#if overlay.copilot.active}
  <div class="overlay-layer copilot-layer" class:hidden={overlay.copilot.backgrounded}>
    <CopilotChat
      session={overlay.copilot}
      initialPrompt={overlay.copilot.init?.initialPrompt}
      model={overlay.copilot.init?.model as string | undefined}
      sessionManagerId={overlay.copilot.init?.sessionManagerId as string | undefined}
      {desktopId}
      attachSessionId={overlay.copilot.init?.attachSessionId as string | undefined}
      resumeSessionId={overlay.copilot.init?.resumeSessionId as string | undefined}
      onRestart={(init) => void restartChat(overlay.copilot, {
        model: init.model,
        resumeSessionId: init.resumeSessionId,
        sessionManagerId: overlay.copilot.init?.sessionManagerId
      })}
      onClose={() => overlay.copilot.close()}
      onBackground={() => overlay.copilot.background(() => overlay.terminalRef?.focusInput())}
      onInsertCommand={onCopilotInsertCommand}
    />
  </div>
{/if}

<!-- ACP Chat overlay (for /acp command) - kept alive when backgrounded -->
{#if overlay.acp.active}
  <div class="overlay-layer acp-layer" class:hidden={overlay.acp.backgrounded}>
    <AcpChat
      session={overlay.acp}
      command={overlay.acp.init?.command as string | undefined}
      initialPrompt={overlay.acp.init?.initialPrompt}
      sessionManagerId={overlay.acp.init?.sessionManagerId as string | undefined}
      {desktopId}
      attachSessionId={overlay.acp.init?.attachSessionId as string | undefined}
      resumeAgentSessionId={overlay.acp.init?.resumeAgentSessionId as string | undefined}
      onRestart={(init) => void restartChat(overlay.acp, {
        command: init.command,
        cwd: init.cwd,
        resumeAgentSessionId: init.resumeAgentSessionId,
        sessionManagerId: overlay.acp.init?.sessionManagerId
      })}
      onClose={() => overlay.acp.close()}
      onBackground={() => overlay.acp.background(() => overlay.terminalRef?.focusInput())}
      onInsertCommand={onCopilotInsertCommand}
    />
  </div>
{/if}

<!-- Iframe overlay (from terminal socket API) -->
{#if overlay.iframeState}
  <div class="overlay-layer iframe-layer">
    <IframeView
      sessionId={overlay.iframeState.sessionId}
      mode={overlay.iframeState.mode}
      content={overlay.iframeState.content}
      url={overlay.iframeState.url}
      title={overlay.iframeState.title}
      onRelease={() => overlayManager.releaseIframe(overlay)}
    />
  </div>
{/if}

<style>
  .overlay-layer {
    flex: 1;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    transition: opacity 0.15s ease-in-out;
    position: absolute;
    inset: 0;
  }

  .overlay-layer.hidden {
    opacity: 0;
    visibility: hidden;
    pointer-events: none;
    z-index: 0;
  }

  .overlay-layer:not(.hidden) {
    opacity: 1;
    pointer-events: auto;
    z-index: 1;
  }

  .claude-layer {
    z-index: 3;
    display: flex;
    flex-direction: column;
    transition: none;
    opacity: 1;
  }

  .copilot-layer {
    z-index: 4;
    display: flex;
    flex-direction: column;
    transition: none;
    opacity: 1;
  }

  .iframe-layer {
    z-index: 5;
    display: flex;
    flex-direction: column;
    transition: none;
    opacity: 1;
  }

  .editor-layer {
    z-index: 2;
  }

  .viewer-layer {
    z-index: 2;
  }

  /* Reconnect banner */
  .reconnect-banner {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm, 8px);
    padding: var(--spacing-xs, 4px) var(--spacing-md, 12px);
    flex-shrink: 0;
    font-size: 0.85em;
    border-bottom: 1px solid var(--border-color);
  }

  .reconnect-banner.disconnected,
  .reconnect-banner.failed {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-primary));
    color: var(--intent-error);
  }

  .reconnect-banner.reconnecting {
    background-color: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-primary));
    color: var(--intent-warning);
  }

  .reconnect-icon {
    font-weight: bold;
    font-size: 1.1em;
    flex-shrink: 0;
    width: 16px;
    height: 16px;
    display: flex;
    align-items: center;
    justify-content: center;
  }

  .reconnect-message {
    flex: 1;
  }

  .upload-progress-bar {
    flex-shrink: 0;
    width: 80px;
    height: 6px;
    border-radius: 3px;
    background-color: color-mix(in srgb, currentColor 20%, transparent);
    overflow: hidden;
    display: inline-block;
    vertical-align: middle;
  }

  .upload-progress-fill {
    display: block;
    height: 100%;
    background-color: currentColor;
    border-radius: 3px;
    transition: width 0.3s ease;
  }

  .reconnect-actions {
    display: flex;
    gap: var(--spacing-xs, 4px);
    flex-shrink: 0;
  }

  .reconnect-btn {
    padding: 3px 12px;
    border: none;
    border-radius: 4px;
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .reconnect-btn.primary {
    background-color: var(--accent);
    color: white;
  }

  .reconnect-btn.primary:hover {
    background-color: color-mix(in srgb, var(--accent) 85%, white);
  }

  .reconnect-btn.cancel {
    background-color: var(--bg-tertiary);
    color: var(--fg-secondary);
  }

  .reconnect-btn.cancel:hover {
    background-color: var(--bg-secondary);
  }

  .spinner {
    display: inline-block;
    width: 12px;
    height: 12px;
    border: 2px solid currentColor;
    border-top-color: transparent;
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .reconnect-progress {
    flex-shrink: 0;
    padding: 4px 12px 6px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .doctor-section {
    flex-shrink: 0;
    border-top: 1px solid var(--border-color);
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
    font-size: 0.8em;
  }

  .doctor-toggle {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 4px var(--spacing-md, 12px);
    background: none;
    border: none;
    cursor: pointer;
    color: var(--fg-secondary);
    font-size: inherit;
    text-align: left;
  }

  .doctor-toggle:hover {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-primary));
  }

  .doctor-toggle-icon {
    font-size: 0.75em;
    flex-shrink: 0;
  }

  .doctor-results {
    list-style: none;
    margin: 0;
    padding: 0 var(--spacing-md, 12px) var(--spacing-xs, 4px);
  }

  .doctor-result {
    display: grid;
    grid-template-columns: 80px 1fr;
    gap: 4px 8px;
    padding: 2px 0;
    align-items: baseline;
  }

  .doctor-result--error .doctor-stage {
    color: var(--intent-error);
  }

  .doctor-result--warning .doctor-stage {
    color: var(--intent-warning);
  }

  .doctor-result--ok .doctor-stage {
    color: var(--intent-success);
  }

  .doctor-stage {
    font-weight: 600;
    font-size: 0.9em;
    font-family: monospace;
  }

  .doctor-message {
    color: var(--fg-primary);
  }

  .doctor-fix {
    grid-column: 2;
    color: var(--fg-secondary);
    font-style: italic;
  }

  /* Panels flow beside the terminal and wrap; each keeps a workable minimum width so two
     repositories side by side stay readable rather than squeezing each other out. */
  .widget-panels {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
    padding: 8px;
    align-content: flex-start;
    overflow: auto;
    max-height: 45%;
    flex-shrink: 0;
  }

  .widget-panels > :global(*) {
    flex: 1 1 320px;
    min-width: 280px;
    max-height: 100%;
  }
</style>
