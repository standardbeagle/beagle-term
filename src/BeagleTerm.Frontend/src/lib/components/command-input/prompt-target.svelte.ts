/** Where the next command runs: the desktop's console or tab, the machine the line names, and that shell's folder. */
import { consoleStore, cliOf } from '$lib/stores/console.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { targetHistory } from '$lib/utils/console-history';
import { completeMachine, matchMachine, parseOneShot, type ConsoleMachine } from '$lib/utils/console-target';
import { collapseHome, isCaseInsensitivePlatform, splitPlacePath } from '$lib/utils/path-display';

export function createPromptTarget(deps: { readonly desktopId: string | undefined }) {
  // Prompt context (cwd + git branch). This lives with the input because it IS
  // the prompt — it's per-session/per-desktop, not global. The status bar used
  // to show it, which read confusingly as global state across desktops.
  const promptProcess = $derived(desktopStore.activeForegroundProcess);
  // The desktop's CLI (docs/features/cli.md). When it is in front, the entry runs the next command on its target
  // machine, in that machine's shell.
  // THIS bar's desktop, not the one in front: every desktop keeps its bar mounted, and a line that waited for its host
  // still belongs to the console it was typed in.
  const cli = $derived(cliOf(deps.desktopId ? desktopStore.desktops.find((d) => d.id === deps.desktopId) : desktopStore.activeDesktop));
  const isCli = $derived(!!cli && promptProcess?.id === cli.id);
  const cliMachines = $derived(isCli ? consoleStore.machinesOf(cli) : []);
  // `@buildhost3 cmd` names one command's machine; read only at the very start of the line.
  const oneShotToken = $derived(isCli ? parseOneShot(desktopStore.inputBuffer) : { kind: 'none' as const });
  const oneShotMatch = $derived(oneShotToken.kind === 'token' ? matchMachine(oneShotToken, cliMachines) : null);
  const oneShot = $derived<ConsoleMachine | null>(oneShotMatch?.kind === 'one' ? oneShotMatch.machine : null);
  const unknownOneShot = $derived(oneShotToken.kind === 'token' && oneShotMatch?.kind !== 'one' ? oneShotToken.name : null);
  /** effectiveTarget = oneShot ?? consoleTarget: everything the entry shows reads this one. */
  const effectiveMachine = $derived(isCli ? oneShot ?? consoleStore.targetOf(cli) : undefined);
  const promptSmId = $derived(isCli ? consoleStore.sessionManagerOf(effectiveMachine, cli) : promptProcess?.sessionManagerId);
  /** Where the command starts in the line: after an `@machine ` that names one. */
  const oneShotLength = $derived(oneShot && oneShotToken.kind === 'token' ? oneShotToken.tokenLength : 0);
  // `@bu` completes from two characters (Tab takes it).
  const machineGhost = $derived(isCli && oneShotToken.kind === 'pending' ? completeMachine(oneShotToken.partial, cliMachines) : null);
  // ↑/↓ recall the effective target's shell: for another machine, the commands the CLI ran there.
  const targetCommands = $derived(isCli && effectiveMachine && !effectiveMachine.home && cli
    ? targetHistory(desktopStore.executionsForDesktop(deps.desktopId ?? ''), effectiveMachine.hostKey,
      desktopStore.clearedCommandsForDesktop(deps.desktopId ?? '')) : null);
  /** What stands in the folder's place while the machine the line goes to has no shell: the bar keeps its line. */
  const targetWithoutShell = $derived.by(() => {
    if (!isCli || !effectiveMachine || effectiveMachine.home) return undefined;
    const status = consoleStore.statusOf(effectiveMachine, cli);
    return status === 'connecting' ? 'connecting… · will start in ~' : status === 'failed' ? 'not connected' : undefined;
  });
  const promptSm = $derived(
    promptSmId
      ? sessionManagerStore.getSessionManager(promptSmId)
      : undefined,
  );
  const promptEnv = $derived(environmentStore.getInfo(promptProcess?.sessionId));
  // One session-owned cwd, read through the single accessor. The legacy env context is not a
  // cwd source at all: it is a separate runspace that never sees `cd`, so it both lags and
  // leaks across desktops, and having it as a fallback here while other call sites PREFERRED
  // it for local sessions is how the prompt and `/acp` ended up showing different directories.
  const promptRawCwd = $derived(sessionManagerStore.getCwd(promptSmId));
  // Collapse $HOME using the session manager's home (known from sm:connected, so the
  // collapse is stable from first paint) with the legacy env as fallback.
  const promptHome = $derived(promptSm?.env?.home ?? promptEnv?.home);
  // Case rules follow the SESSION's platform, not the browser's: a Windows session whose cwd
  // casing differs from its home casing must still collapse. Shared with the desktop cards so
  // the two cannot drift — the inline version here was a bare startsWith, which both missed
  // that and rendered /home/jdoe2 as "~2" by matching mid-segment.
  const promptCwd = $derived(
    collapseHome(
      promptRawCwd,
      promptHome,
      isCaseInsensitivePlatform(promptSm?.env?.platform ?? promptEnv?.platform),
    ),
  );
  const promptFolder = $derived(splitPlacePath(promptCwd));
  const promptGitBranch = $derived(promptEnv?.gitBranch);
  // The language the line is completed in: the console's shell, as runOnCliMachine runs it.
  const completeAsBash = $derived(consoleStore.shellOf(cli) === 'ps-bash');

  return {
    get desktopId() { return deps.desktopId; },
    get promptProcess() { return promptProcess; },
    get cli() { return cli; },
    get isCli() { return isCli; },
    get cliMachines() { return cliMachines; },
    get oneShot() { return oneShot; },
    get unknownOneShot() { return unknownOneShot; },
    get effectiveMachine() { return effectiveMachine; },
    get promptSmId() { return promptSmId; },
    get oneShotLength() { return oneShotLength; },
    get machineGhost() { return machineGhost; },
    get targetCommands() { return targetCommands; },
    get targetWithoutShell() { return targetWithoutShell; },
    get promptSm() { return promptSm; },
    get promptEnv() { return promptEnv; },
    get promptRawCwd() { return promptRawCwd; },
    get promptHome() { return promptHome; },
    get promptCwd() { return promptCwd; },
    get promptFolder() { return promptFolder; },
    get promptGitBranch() { return promptGitBranch; },
    get completeAsBash() { return completeAsBash; },
  };
}

export type PromptTarget = ReturnType<typeof createPromptTarget>;
