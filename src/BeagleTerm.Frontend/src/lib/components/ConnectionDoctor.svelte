<script lang="ts">
  import { onMount, onDestroy, untrack } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import { installOnHost } from '$lib/utils/host-install';
  import { startPendingAttempt } from '$lib/stores/agent-attempt';

  /**
   * Silence budget for a diagnostics run or a fix. Restarted by every check the run reports and by
   * the backend's heartbeat, so a slow probe is never cut off — only silence ends it. Both were bare
   * sends ended only by their final message, so a host that stopped answering left "Running
   * diagnostics..." (or every Fix button disabled on "Fixing...") until the panel was closed.
   * The handlers are awaited by the dispatcher, which heartbeats every correlated request every 2s
   * while it runs, so a long probe keeps the budget alive; only a backend that stopped answering
   * lets it lapse.
   */
  const DOCTOR_SILENCE_MS = 30_000;

  interface DiagnosticCheck {
    stage: string;
    status: 'ok' | 'warning' | 'error' | 'pending';
    message: string;
    fix?: string;
    fixAction?: string;
    /** A command to run on the host, with the terminal that can run it. */
    command?: string | null;
    terminal?: string[] | null;
  }

  interface Props {
    host: string;
    onClose?: () => void;
  }

  let { host, onClose }: Props = $props();

  let checks = $state<DiagnosticCheck[]>([]);
  let done = $state(false);
  let error = $state<string | null>(null);
  let fixingAction = $state<string | null>(null);
  /** What the last fix step reported, kept above the re-run that follows it. */
  let lastFix = $state<{ status: string; message: string } | null>(null);

  const stageLabels: Record<string, string> = {
    'reach': 'Reachable',
    'hostkey': 'Host key',
    'ssh': 'Log in',
    'arch': 'Architecture',
    'dotnet': '.NET Runtime',
    'host': 'Host Setup',
    'icu': 'Language Support',
    'winrm': 'WinRM',
    'remoting': 'PowerShell Remoting',
    'ca': 'CA Certificates',
    'tz': 'Time Zones',
    'deploy': 'Server Deployed',
    'daemon': 'Daemon Status',
    'bridge': 'Bridge Health',
    'wsl-installed': 'WSL Installed',
    'distro': 'Distro Available',
  };

  function stageLabel(stage: string): string {
    return stageLabels[stage] ?? stage;
  }

  function statusIcon(status: string): string {
    switch (status) {
      case 'ok': return '\u2713';
      case 'warning': return '\u26A0';
      case 'error': return '\u2717';
      default: return '\u2022';
    }
  }

  let unsubscribes: (() => void)[] = [];

  let disposeWait: (() => void) | null = null;
  let waitCorrelationId: string | null = null;

  function settleWait() {
    disposeWait?.();
    disposeWait = null;
  }

  /** (Re)arms the silence deadline for the run or fix in flight, under its correlation id. */
  function armWait(onSilence: () => void) {
    settleWait();
    disposeWait = startPendingAttempt({
      correlationId: waitCorrelationId ?? crypto.randomUUID(),
      timeoutMs: DOCTOR_SILENCE_MS,
      onSilence: () => { settleWait(); onSilence(); }
    });
  }

  function diagnosticsWentSilent() {
    if (done) return;
    error = 'The diagnostics stopped reporting. The host may be unreachable; run them again.';
    done = true;
  }

  function startDiagnostics() {
    checks = [];
    done = false;
    error = null;
    waitCorrelationId = crypto.randomUUID();
    armWait(diagnosticsWentSilent);
    send('workspace:doctor', { host, correlationId: waitCorrelationId });
  }

  onMount(() => {
    unsubscribes.push(
      on<{
        host: string;
        stage: string;
        status: string;
        message: string;
        fix?: string;
        fixAction?: string;
        command?: string | null;
        terminal?: string[] | null;
      }>('workspace:doctor:check', (payload) => {
        if (payload.host !== host) return;
        // Progress: the run is alive, so its silence budget starts again.
        if (!done && fixingAction === null) armWait(diagnosticsWentSilent);
        const existing = checks.findIndex((c) => c.stage === payload.stage);
        const check: DiagnosticCheck = {
          stage: payload.stage,
          status: payload.status as DiagnosticCheck['status'],
          message: payload.message,
          fix: payload.fix ?? undefined,
          fixAction: payload.fixAction ?? undefined,
          command: payload.command,
          terminal: payload.terminal
        };
        if (existing >= 0) {
          checks[existing] = check;
        } else {
          checks = [...checks, check];
        }
      })
    );

    unsubscribes.push(
      on<{ host: string }>('workspace:doctor:done', (payload) => {
        if (payload.host !== host) return;
        settleWait();
        done = true;
      })
    );

    unsubscribes.push(
      on<{ host: string; error: string }>('workspace:doctor:error', (payload) => {
        if (payload.host !== host) return;
        settleWait();
        // A fix that failed must give its buttons back too.
        fixingAction = null;
        error = payload.error;
        done = true;
      })
    );

    unsubscribes.push(
      on<{
        host: string;
        fixAction: string;
        status: string;
        message: string;
      }>('workspace:doctor:fix:result', (payload) => {
        if (payload.host !== host) return;
        fixingAction = null;
        // What the step did stays on screen above the fresh run, which shows the next step.
        lastFix = { status: payload.status, message: payload.message };
        // Re-run doctor to refresh all checks
        startDiagnostics();
      })
    );
  });

  // After the listeners above. The panel stays open when a test of another host is asked for: nothing of the first
  // host's run stays, or its results and Fix buttons would stand under the other's name.
  $effect(() => {
    void host;
    untrack(() => {
      fixingAction = null;
      lastFix = null;
      startDiagnostics();
    });
  });

  onDestroy(() => {
    settleWait();
    unsubscribes.forEach((fn) => fn());
  });

  function handleFix(fixAction: string) {
    fixingAction = fixAction;
    waitCorrelationId = crypto.randomUUID();
    armWait(() => {
      if (fixingAction === null) return;
      fixingAction = null;
      error = 'The fix did not report back. Run the diagnostics again to see where things stand.';
      done = true;
    });
    send('workspace:doctor:fix', { host, fixAction, correlationId: waitCorrelationId });
  }

  /**
   * The button says what it does: "Trust" for a host key the person has been shown, "Create key"
   * and "Add key" for the two steps of key login (each writes something, so each is its own click),
   * "Fix" for a repair.
   */
  function fixLabel(fixAction: string): string {
    if (fixAction.startsWith('trust-host-key:')) return 'Trust';
    if (fixAction === 'key-login:create') return 'Create key';
    if (fixAction.startsWith('key-login:install:')) return 'Add key';
    return 'Fix';
  }

  function handleRerun() {
    startDiagnostics();
  }
</script>

<div class="doctor-panel">
  <div class="doctor-header">
    <h3>Connection Doctor</h3>
    <span class="doctor-host">{host}</span>
    {#if onClose}
      <button type="button" class="close-btn" onclick={onClose}>&times;</button>
    {/if}
  </div>

  {#if lastFix}
    <div class="last-fix" class:check-ok={lastFix.status === 'ok'} class:check-warning={lastFix.status === 'warning'}
      class:check-error={lastFix.status === 'error'} data-testid="doctor-last-fix">
      {lastFix.message}
    </div>
  {/if}

  <div class="doctor-checks">
    {#each checks as check (check.stage)}
      <div class="check-row" class:check-ok={check.status === 'ok'} class:check-warning={check.status === 'warning'} class:check-error={check.status === 'error'}>
        <span class="check-icon" class:icon-ok={check.status === 'ok'} class:icon-warning={check.status === 'warning'} class:icon-error={check.status === 'error'}>
          {statusIcon(check.status)}
        </span>
        <div class="check-details">
          <div class="check-stage">{stageLabel(check.stage)}</div>
          <div class="check-message">{check.message}</div>
          {#if check.fix && check.fixAction}
            <div class="check-fix">
              <span class="fix-suggestion">{check.fix}</span>
              <button
                type="button"
                class="fix-btn"
                disabled={fixingAction !== null}
                onclick={() => handleFix(check.fixAction!)}
              >
                {fixingAction === check.fixAction ? 'Fixing...' : fixLabel(check.fixAction!)}
              </button>
            </div>
          {:else if check.fix}
            <div class="check-fix">
              <span class="fix-suggestion">{check.fix}</span>
            </div>
          {/if}
          {#if check.command}
            <div class="check-fix" data-testid="doctor-command">
              <code class="fix-command">{check.command}</code>
              <button type="button" class="fix-btn" onclick={() => navigator.clipboard?.writeText(check.command!)}>Copy</button>
              {#if check.terminal?.length}
                <button type="button" class="fix-btn" onclick={() => { if (installOnHost(host, check.command, check.terminal)) onClose?.(); }}>Install it for me…</button>
              {/if}
            </div>
          {/if}
        </div>
      </div>
    {/each}

    {#if !done && !error}
      <div class="check-row check-pending">
        <span class="check-icon spinner-icon"></span>
        <div class="check-details">
          <div class="check-stage">Running diagnostics...</div>
        </div>
      </div>
    {/if}
  </div>

  {#if error}
    <div class="doctor-error">{error}</div>
  {/if}

  {#if done}
    <div class="doctor-footer">
      <button type="button" class="rerun-btn" onclick={handleRerun}>Run Again</button>
    </div>
  {/if}
</div>

<style>
  .last-fix {
    margin: 0 0 8px;
    padding: 6px 8px;
    border-radius: 4px;
    font-size: 0.9em;
    background: var(--bg-secondary);
  }

  .fix-command {
    font-family: var(--font-mono, monospace);
    user-select: text;
    overflow-wrap: anywhere;
  }

  .doctor-panel {
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    padding: var(--spacing-md);
    max-width: 600px;
    margin: var(--spacing-md) auto;
  }

  .doctor-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin-bottom: var(--spacing-md);
    border-bottom: 1px solid var(--border-color);
    padding-bottom: var(--spacing-sm);
  }

  .doctor-header h3 {
    margin: 0;
    font-size: 1em;
    color: var(--fg-primary);
  }

  .doctor-host {
    color: var(--fg-secondary);
    font-size: 0.9em;
    font-family: var(--font-mono);
  }

  .close-btn {
    margin-left: auto;
    background: none;
    border: none;
    color: var(--fg-secondary);
    font-size: 1.2em;
    cursor: pointer;
    padding: 0 var(--spacing-xs);
    line-height: 1;
  }

  .close-btn:hover {
    color: var(--fg-primary);
  }

  .doctor-checks {
    display: flex;
    flex-direction: column;
    gap: var(--spacing-xs);
  }

  .check-row {
    display: flex;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    border-radius: 4px;
  }

  .check-icon {
    flex-shrink: 0;
    width: 18px;
    text-align: center;
    font-weight: bold;
    margin-top: 2px;
  }

  .icon-ok { color: var(--accent-green); }
  .icon-warning { color: var(--accent-yellow); }
  .icon-error { color: var(--stderr); }

  .spinner-icon {
    display: inline-block;
    width: 12px;
    height: 12px;
    border: 2px solid var(--fg-secondary);
    border-top-color: transparent;
    border-radius: 50%;
    animation: spin 1s linear infinite;
    margin-top: 4px;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .check-details {
    flex: 1;
    min-width: 0;
  }

  .check-stage {
    font-weight: 600;
    font-size: 0.9em;
    color: var(--fg-primary);
  }

  .check-message {
    font-size: 0.85em;
    color: var(--fg-secondary);
    word-break: break-word;
  }

  .check-fix {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin-top: var(--spacing-xs);
  }

  .fix-suggestion {
    font-size: 0.8em;
    color: var(--accent-blue);
    font-style: italic;
  }

  .fix-btn {
    padding: 2px 10px;
    font-size: 0.8em;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    cursor: pointer;
    transition: all 0.15s;
  }

  .fix-btn:hover:not(:disabled) {
    background-color: var(--accent-blue);
    color: var(--bg-primary);
    border-color: var(--accent-blue);
  }

  .fix-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .doctor-error {
    margin-top: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: color-mix(in srgb, var(--stderr) 10%, var(--bg-primary));
    border-left: 2px solid var(--stderr);
    border-radius: 2px;
    color: var(--stderr);
    font-size: 0.85em;
  }

  .doctor-footer {
    margin-top: var(--spacing-md);
    display: flex;
    justify-content: flex-end;
  }

  .rerun-btn {
    padding: 4px 12px;
    font-size: 0.85em;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    cursor: pointer;
    transition: all 0.15s;
  }

  .rerun-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--accent-blue);
  }
</style>
