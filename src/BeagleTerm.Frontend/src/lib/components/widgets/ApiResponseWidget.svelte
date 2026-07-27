<script lang="ts">
  import {
    extractRequest,
    extractResponse,
    extractTiming,
    methodColor as getMethodColor,
    statusColor as getStatusColor,
    headersToArray,
    formatResponseBody,
    isResponseBodyJson,
    isRequestBodyJson,
    formatRequestBody,
    formatTime,
    computeTimingSegments,
  } from '$lib/utils/api-response';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const request = $derived(extractRequest(data));
  const response = $derived(extractResponse(data));
  const timing = $derived(extractTiming(data));

  let requestHeadersOpen = $state(false);
  let responseHeadersOpen = $state(false);
  let requestBodyOpen = $state(false);

  const methodColor = $derived(getMethodColor(request?.Method ?? null));
  const statusColor = $derived(getStatusColor(response.StatusCode));

  const requestHeaders = $derived(headersToArray(request?.Headers));
  const responseHeaders = $derived(headersToArray(response.Headers));

  const formattedResponseBody = $derived(formatResponseBody(response.Body));
  const responseBodyIsJson = $derived(isResponseBodyJson(response.ContentType, response.Body));

  const requestBodyIsJson = $derived(isRequestBodyJson(request?.ContentType ?? null, request?.Body ?? null));
  const formattedRequestBody = $derived(formatRequestBody(request?.Body ?? null, requestBodyIsJson));

  const timingSegments = $derived(computeTimingSegments(timing));
</script>

<div class="widget api-response">
  {#if request}
    <div class="section request-section">
      <div class="request-line">
        <span class="method-badge" style="background-color: color-mix(in srgb, {methodColor} 15%, var(--bg-tertiary)); color: {methodColor}; border-color: color-mix(in srgb, {methodColor} 30%, transparent);">
          {request.Method.toUpperCase()}
        </span>
        <span class="request-url">{request.Uri}</span>
      </div>

      {#if requestHeaders.length > 0}
        <button type="button" class="collapse-toggle" onclick={() => requestHeadersOpen = !requestHeadersOpen}>
          <span class="collapse-chevron">{requestHeadersOpen ? '\u25BC' : '\u25B6'}</span>
          <span class="collapse-label">Request Headers</span>
          <span class="collapse-count">{requestHeaders.length}</span>
        </button>
        {#if requestHeadersOpen}
          <table class="headers-table">
            <tbody>
              {#each requestHeaders as header}
                <tr>
                  <td class="header-name">{header.name}</td>
                  <td class="header-value">{header.value}</td>
                </tr>
              {/each}
            </tbody>
          </table>
        {/if}
      {/if}

      {#if request.Body}
        <button type="button" class="collapse-toggle" onclick={() => requestBodyOpen = !requestBodyOpen}>
          <span class="collapse-chevron">{requestBodyOpen ? '\u25BC' : '\u25B6'}</span>
          <span class="collapse-label">Request Body</span>
        </button>
        {#if requestBodyOpen}
          <pre class="body-viewer" class:json-body={requestBodyIsJson}>{formattedRequestBody}</pre>
        {/if}
      {/if}
    </div>
  {/if}

  <div class="section response-section">
    <div class="response-line">
      <span class="status-badge" style="background-color: color-mix(in srgb, {statusColor} 15%, var(--bg-tertiary)); color: {statusColor}; border-color: color-mix(in srgb, {statusColor} 30%, transparent);">
        {response.StatusCode}
      </span>
      {#if response.StatusDescription}
        <span class="status-description">{response.StatusDescription}</span>
      {/if}
      {#if response.ContentType}
        <span class="content-info">{response.ContentType}</span>
      {/if}
      {#if response.ContentLength !== null}
        <span class="content-info">{response.ContentLength} bytes</span>
      {/if}
    </div>

    {#if responseHeaders.length > 0}
      <button type="button" class="collapse-toggle" onclick={() => responseHeadersOpen = !responseHeadersOpen}>
        <span class="collapse-chevron">{responseHeadersOpen ? '\u25BC' : '\u25B6'}</span>
        <span class="collapse-label">Response Headers</span>
        <span class="collapse-count">{responseHeaders.length}</span>
      </button>
      {#if responseHeadersOpen}
        <table class="headers-table">
          <tbody>
            {#each responseHeaders as header}
              <tr>
                <td class="header-name">{header.name}</td>
                <td class="header-value">{header.value}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    {/if}

    {#if formattedResponseBody}
      <pre class="body-viewer" class:json-body={responseBodyIsJson}>{formattedResponseBody}</pre>
    {/if}
  </div>

  {#if timing}
    <div class="timing-bar">
      <div class="timing-label">
        <span class="timing-total">{formatTime(timing.Total)}</span>
        {#if timingSegments}
          <span class="timing-detail">
            server {formatTime(timing.ServerProcessing)} / download {formatTime(timing.ContentDownload)}
          </span>
        {/if}
      </div>
      {#if timingSegments}
        <div class="timing-track">
          <div class="timing-segment timing-other" style="width: {timingSegments.otherPct}%"></div>
          <div class="timing-segment timing-server" style="width: {timingSegments.serverPct}%"></div>
          <div class="timing-segment timing-download" style="width: {timingSegments.downloadPct}%"></div>
        </div>
      {/if}
    </div>
  {/if}
</div>

<style>
  .api-response {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
  }

  .section {
    padding: 8px 12px;
  }

  .request-section {
    border-bottom: 1px solid var(--border-color);
  }

  .request-line,
  .response-line {
    display: flex;
    align-items: center;
    gap: 8px;
    flex-wrap: wrap;
  }

  .method-badge,
  .status-badge {
    display: inline-block;
    padding: 1px 6px;
    border-radius: 3px;
    font-weight: 600;
    font-size: 0.85em;
    border: 1px solid;
    flex-shrink: 0;
  }

  .request-url {
    color: var(--fg-primary);
    word-break: break-all;
  }

  .status-description {
    color: var(--fg-secondary);
  }

  .content-info {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
  }

  .content-info + .content-info {
    margin-left: 0;
  }

  .collapse-toggle {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 4px 0;
    margin-top: 4px;
    background: transparent;
    border: none;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.9em;
    cursor: pointer;
    text-align: left;
  }

  .collapse-toggle:hover {
    color: var(--fg-primary);
  }

  .collapse-chevron {
    font-size: 0.7em;
    color: var(--fg-muted);
    width: 1em;
    text-align: center;
  }

  .collapse-label {
    font-weight: 500;
  }

  .collapse-count {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
  }

  .headers-table {
    width: 100%;
    border-collapse: collapse;
    margin: 4px 0;
    font-size: 0.9em;
  }

  .headers-table td {
    padding: 2px 8px 2px 0;
    vertical-align: top;
  }

  .header-name {
    color: var(--accent);
    white-space: nowrap;
    font-weight: 500;
    width: 1%;
  }

  .header-value {
    color: var(--fg-secondary);
    word-break: break-all;
  }

  .body-viewer {
    margin: 6px 0 0 0;
    padding: 8px;
    background-color: var(--bg-primary, var(--bg-tertiary));
    border-radius: 4px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
    max-height: 300px;
    overflow-y: auto;
  }

  .body-viewer.json-body {
    color: var(--fg-primary);
  }

  /* Timing bar */
  .timing-bar {
    padding: 6px 12px;
    border-top: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .timing-label {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-bottom: 4px;
  }

  .timing-total {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .timing-detail {
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .timing-track {
    display: flex;
    height: 4px;
    border-radius: 2px;
    overflow: hidden;
    background-color: var(--bg-primary, var(--bg-secondary));
  }

  .timing-segment {
    min-width: 1px;
  }

  .timing-other {
    background-color: var(--fg-muted);
    opacity: 0.3;
  }

  .timing-server {
    background-color: var(--accent);
  }

  .timing-download {
    background-color: var(--intent-success);
  }
</style>
