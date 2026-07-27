<script lang="ts">
  import { onMount } from 'svelte';
  import { on, send } from '$lib/stores/messages';
  import type { IframeMessagePayload } from '$lib/types';

  let {
    sessionId,
    mode,
    content = undefined,
    url = undefined,
    title = undefined,
    onRelease
  }: {
    sessionId: string;
    mode: 'srcdoc' | 'src';
    content?: string;
    url?: string;
    title?: string;
    onRelease: () => void;
  } = $props();

  let iframeRef: HTMLIFrameElement | undefined = $state();

  // CSP meta tag for srcdoc mode
  const cspMeta = `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:;">`;

  // Computed srcdoc: inject CSP if <head> exists, otherwise prepend it
  const safeSrcdoc = $derived.by(() => {
    if (mode !== 'srcdoc' || !content) return undefined;
    if (/<head>/i.test(content)) {
      return content.replace(/<head>/i, `<head>${cspMeta}`);
    }
    return `${cspMeta}\n${content}`;
  });

  function handleRelease() {
    send('pty:iframe:release', { sessionId });
    onRelease();
  }

  onMount(() => {
    // Listen for postMessage from iframe -> forward to socket via backend
    function handleMessage(event: MessageEvent) {
      if (iframeRef && event.source === iframeRef.contentWindow) {
        send('pty:iframe:postMessage', { sessionId, data: event.data });
      }
    }
    window.addEventListener('message', handleMessage);

    // Listen for messages from socket clients -> forward to iframe
    const unsub = on<IframeMessagePayload>('pty:iframe:message', (payload) => {
      if (payload.sessionId === sessionId && iframeRef?.contentWindow) {
        iframeRef.contentWindow.postMessage(payload.data, '*');
      }
    });

    return () => {
      window.removeEventListener('message', handleMessage);
      unsub();
    };
  });
</script>

<div class="iframe-container">
  <div class="iframe-header">
    <span class="iframe-title">{title || 'Embedded Content'}</span>
    <span class="iframe-session">Session: {sessionId.slice(0, 8)}</span>
    <button type="button" class="iframe-release-btn" onclick={handleRelease}>
      Release
    </button>
  </div>
  <div class="iframe-content">
    {#if mode === 'srcdoc'}
      <iframe
        bind:this={iframeRef}
        srcdoc={safeSrcdoc}
        sandbox="allow-scripts allow-forms"
        title={title || 'Embedded content'}
        class="iframe-frame"
      ></iframe>
    {:else if mode === 'src' && url}
      <iframe
        bind:this={iframeRef}
        src={url}
        sandbox="allow-scripts allow-forms"
        title={title || 'Embedded content'}
        class="iframe-frame"
      ></iframe>
    {/if}
  </div>
</div>

<style>
  .iframe-container {
    display: flex;
    flex-direction: column;
    height: 100%;
    background-color: var(--bg-primary);
  }

  .iframe-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    flex-shrink: 0;
    gap: var(--spacing-sm);
  }

  .iframe-title {
    font-size: 0.85em;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-weight: 500;
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .iframe-session {
    font-size: 0.75em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .iframe-release-btn {
    padding: 4px 12px;
    background-color: var(--intent-error);
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
    flex-shrink: 0;
  }

  .iframe-release-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 85%, white);
  }

  .iframe-release-btn:active {
    transform: scale(0.98);
  }

  .iframe-content {
    flex: 1;
    overflow: hidden;
  }

  .iframe-frame {
    width: 100%;
    height: 100%;
    border: none;
    background: white;
  }
</style>
