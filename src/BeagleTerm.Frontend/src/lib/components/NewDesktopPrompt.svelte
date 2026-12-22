<script lang="ts">
  /**
   * The new-desktop name prompt (docs/features/cli.md, Decision 7). The desktop already exists — its tab is up and
   * its CLI is starting on this computer — so this only asks for a name. Enter names it; an empty name, Esc or a
   * click elsewhere keeps the default. Either way the keyboard goes to the new CLI's entry; text typed here can never
   * become a command, and nothing times out.
   */
  import { tick } from 'svelte';

  interface Props {
    defaultName: string;
    /** `Starts on {machine} · {shell}. Change it from its console.` */
    startsOn: string;
    touch?: boolean;
    onDone: (name: string | null) => void;
  }

  let { defaultName, startsOn, touch = false, onDone }: Props = $props();

  /** The longest name kept; longer input is cut, not refused. */
  const MAX_NAME = 60;

  let value = $state('');
  let field = $state<HTMLInputElement | undefined>(undefined);
  let done = false;

  let root = $state<HTMLDivElement | undefined>(undefined);
  // A click elsewhere is the user leaving the prompt. Anything else that takes the keyboard while it is open — the
  // new console's entry claiming focus as its session binds — must not: the keys typed here are a NAME, and landing
  // in the entry they could become a command. Such a blur is answered by taking the keyboard back.
  let pointerLeft = false;
  $effect(() => {
    void tick().then(() => field?.focus());
    const onDown = (e: PointerEvent) => { if (root && !root.contains(e.target as Node)) pointerLeft = true; };
    window.addEventListener('pointerdown', onDown, true);
    return () => window.removeEventListener('pointerdown', onDown, true);
  });

  function onBlur(): void {
    if (done) return;
    if (pointerLeft) { finish(value); return; }
    void tick().then(() => { if (!done) field?.focus(); });
  }

  function finish(name: string | null): void {
    if (done) return;
    done = true;
    const clean = name?.trim().slice(0, MAX_NAME) ?? '';
    onDone(clean ? clean : null);
  }

  function onKey(e: KeyboardEvent): void {
    if (e.key === 'Enter') {
      e.preventDefault();
      finish(value);
    } else if (e.key === 'Escape') {
      e.preventDefault();
      finish(null);
    }
  }
</script>

<div bind:this={root} class="new-desktop" class:touch role="dialog" aria-label="New desktop" aria-describedby="new-desktop-starts" data-testid="new-desktop-prompt">
  <label class="row">
    <span class="label">Name</span>
    <input
      bind:this={field}
      bind:value
      maxlength={MAX_NAME}
      placeholder={defaultName}
      aria-label="Desktop name"
      data-testid="new-desktop-name"
      onkeydown={onKey}
      onblur={onBlur}
    />
  </label>
  <p id="new-desktop-starts" class="starts">{startsOn}</p>
  <div class="foot">
    <span class="hint">Esc skip</span>
    <button type="button" data-testid="new-desktop-apply" onmousedown={(e) => e.preventDefault()} onclick={() => finish(value)}>Name it ↵</button>
  </div>
</div>

<style>
  .new-desktop {
    position: fixed;
    top: 48px;
    left: 50%;
    transform: translateX(-50%);
    z-index: 60;
    width: min(420px, 92vw);
    padding: 10px 12px;
    background: var(--bg-elevated, #202124);
    border: 1px solid var(--border, #3c4043);
    border-radius: 6px;
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.4);
    font-size: 12px;
    color: var(--fg-secondary, #c4c7c5);
  }
  .row {
    display: flex;
    align-items: center;
    gap: 8px;
  }
  .label {
    color: var(--fg-muted, #9aa0a6);
  }
  input {
    flex: 1;
    height: 26px;
    background: transparent;
    border: 1px solid var(--border-focus, #5f6368);
    border-radius: 4px;
    color: inherit;
    padding: 0 6px;
  }
  .touch input,
  .touch button {
    min-height: 44px;
  }
  .starts {
    margin: 6px 0;
    color: var(--fg-muted, #9aa0a6);
  }
  .foot {
    display: flex;
    justify-content: flex-end;
    align-items: center;
    gap: 12px;
  }
  .hint {
    color: var(--fg-faint, #6f7378);
  }
  button {
    background: var(--bg-hover, rgba(255, 255, 255, 0.08));
    border: 1px solid var(--border-focus, #5f6368);
    border-radius: 4px;
    color: inherit;
    padding: 3px 10px;
    cursor: pointer;
  }
</style>
