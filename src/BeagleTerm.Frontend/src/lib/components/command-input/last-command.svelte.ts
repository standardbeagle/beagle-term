/** What the bar says of the last command: that it failed, or the question before a program starts after a failed `cd`. */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { launchConfirms, launchConfirmText } from '$lib/stores/launch-confirm.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { managerConnectionKey } from '$lib/utils/connection';
import { hostLabelOf } from '$lib/utils/host-name';
import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
import type { PromptTarget } from './prompt-target.svelte';
import type { Entry } from './entry.svelte';

export function createLastCommand(prompt: PromptTarget, entry: Entry) {
  /**
   * The last command run on this session failed — decided by the daemon (`CommandFailureVerdict`) and held on the
   * session manager until the session's next command starts. The bar only draws it: an icon with a label, the theme's
   * warning tint, and a line saying what failed — most specifically "cd failed: still in <folder>", so a `cd` typo
   * cannot go unseen before the next command (an agent, a build) starts in the wrong project. The line takes the user
   * to the failed block.
   */
  const lastFailure = $derived(prompt.promptSm?.lastFailureCleared ? undefined : prompt.promptSm?.lastFailure);
  /** Takes the message off the bar. The command's block, its output and history stay; the next error shows again. */
  function clearFailure(): boolean {
    return !!lastFailure && !!prompt.promptSmId && sessionManagerStore.clearFailureMessage(prompt.promptSmId);
  }
  const lastFailureText = $derived.by(() => {
    const f = lastFailure;
    if (!f) return '';
    if (f.kind === 'folder-change') {
      const where = collapseHome(f.cwd, prompt.promptHome,
        isCaseInsensitivePlatform(prompt.promptSm?.env?.platform ?? prompt.promptEnv?.platform)) ?? f.cwd;
      return `${f.command} failed: still in ${where}`;
    }
    // The wire carries no command text; the block this page shows for the execution names it.
    const typed = desktopStore.executionsForDesktop(prompt.desktopId ?? '').find((e) => e.id === f.executionId)?.command ?? '';
    const name = typed.trim().split(/\s+/)[0]?.slice(0, 40) || 'Command';
    return f.exitCode !== 0 ? `${name} failed (exit ${f.exitCode})` : `${name} reported an error`;
  });
  /**
   * "Last cd failed. Start claude in ~/work/core/agnt anyway?" — the daemon asked before starting a program right after
   * a folder change that left the shell where it was (`LaunchAfterFailedCd`, sm:exec:confirm). The bar only asks:
   * Start (the default, Enter) resends the launch confirmed; Cancel (Escape) drops it and starts nothing.
   */
  const launchConfirm = $derived(launchConfirms.of(prompt.promptSmId));
  const launchConfirmWords = $derived.by(() => {
    const c = launchConfirm;
    if (!c) return '';
    const key = prompt.promptSm ? managerConnectionKey(prompt.promptSm) : undefined;
    return launchConfirmText(c, {
      home: prompt.promptHome,
      platform: prompt.promptSm?.env?.platform ?? prompt.promptEnv?.platform,
      host: key && key !== 'local' ? hostLabelOf(key, prompt.promptSm?.hostLabel) : null
    });
  });
  function startLaunch() {
    const c = launchConfirm;
    if (!c) return;
    desktopStore.confirmLaunch(c.executionId);
    entry.inputElement?.focus();
  }
  function cancelLaunch() {
    const c = launchConfirm;
    if (!c) return;
    desktopStore.cancelLaunch(c.executionId);
    entry.inputElement?.focus();
  }
  function showFailedBlock() {
    const id = lastFailure?.executionId;
    if (!id) return;
    const block = document.querySelector<HTMLElement>(
      `.desktop-content:not(.hidden) [data-execution-id="${id.replace(/["\\]/g, '\\$&')}"]`);
    block?.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  }

  return {
    get lastFailure() { return lastFailure; },
    get lastFailureText() { return lastFailureText; },
    get launchConfirm() { return launchConfirm; },
    get launchConfirmWords() { return launchConfirmWords; },
    clearFailure, startLaunch, cancelLaunch, showFailedBlock
  };
}

export type LastCommand = ReturnType<typeof createLastCommand>;
