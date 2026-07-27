<script lang="ts">
  import {
    detectViewType,
    columnsForView,
    viewLabel as viewLabelForType,
    stateColor,
    formatBytes,
    formatSpeed,
    rttBarWidth,
    computeMaxRtt,
    sortIndicator as sortIndicatorFn,
    sortItems,
  } from './network-grid';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  interface ConnectionItem {
    Protocol: string;
    LocalAddress: string;
    LocalPort: number;
    RemoteAddress: string | null;
    RemotePort: number | null;
    State: string;
    ProcessId: number | null;
    ProcessName: string | null;
  }

  interface ListenerItem {
    Protocol: string;
    Address: string;
    Port: number;
    ProcessId: number | null;
    ProcessName: string | null;
    ServiceName: string | null;
  }

  interface InterfaceItem {
    Name: string;
    MacAddress: string | null;
    IPv4Address: string | null;
    Speed: number | null;
    BytesSent: number;
    BytesReceived: number;
    ErrorsIn: number;
    ErrorsOut: number;
    IsUp: boolean;
  }

  interface PingItem {
    Target: string;
    RoundtripMs: number | null;
    Ttl: number | null;
    Success: boolean;
    Sequence: number;
  }

  interface TraceItem {
    HopNumber: number;
    Address: string | null;
    Hostname: string | null;
    RoundtripMs: number | null;
    TimedOut: boolean;
  }

  interface PortTestItem {
    Host: string;
    Port: number;
    IsOpen: boolean;
    Protocol: string;
    ServiceName: string | null;
    ResponseTimeMs: number | null;
  }

  const items = $derived((data.Items as Record<string, unknown>[]) ?? []);
  const itemCount = $derived((data.ItemCount as number) ?? items.length);
  const error = $derived((data.Error as string | null) ?? null);

  const viewType = $derived(detectViewType(items));
  const columns = $derived(columnsForView(viewType));
  const viewLabelText = $derived(viewLabelForType(viewType));

  // Sort state
  let sortColumn = $state<string | null>(null);
  let sortDirection = $state<'asc' | 'desc'>('asc');

  // Pagination state
  const pageSize = 50;
  let currentPage = $state(0);

  const maxRtt = $derived(
    viewType === 'ping' || viewType === 'traceroute' ? computeMaxRtt(items) : 0,
  );

  const sortedItems = $derived(sortItems(items, sortColumn, sortDirection, viewType));

  const totalPages = $derived(Math.max(1, Math.ceil(sortedItems.length / pageSize)));
  const pagedItems = $derived(sortedItems.slice(currentPage * pageSize, (currentPage + 1) * pageSize));

  function toggleSort(colKey: string) {
    if (viewType === 'interface' && colKey === 'IsUp') return;
    if (sortColumn === colKey) {
      sortDirection = sortDirection === 'asc' ? 'desc' : 'asc';
    } else {
      sortColumn = colKey;
      sortDirection = 'asc';
    }
    currentPage = 0;
  }

  function sortIndicator(colKey: string): string {
    return sortIndicatorFn(sortColumn, colKey, sortDirection);
  }
</script>

<div class="widget network-grid">
  <div class="stats-row">
    {#if error}
      <span class="stat-error">{error}</span>
    {:else}
      <span class="stat-info">{itemCount} {viewLabelText}</span>
    {/if}
  </div>

  {#if !error && items.length > 0}
    <div class="grid-container">
      <table class="data-grid">
        <thead>
          <tr>
            {#each columns as col}
              <th
                class:numeric={col.numeric}
                class:status-col={viewType === 'interface' && col.key === 'IsUp'}
                onclick={() => toggleSort(col.key)}
              >
                {col.label}<span class="sort-indicator">{sortIndicator(col.key)}</span>
              </th>
            {/each}
          </tr>
        </thead>
        <tbody>
          {#each pagedItems as item, i}
            <tr class:alt-row={i % 2 === 1}>
              {#if viewType === 'connection'}
                {@const conn = item as unknown as ConnectionItem}
                {#each columns as col}
                  {#if col.key === 'Protocol'}
                    <td><span class="badge">{conn.Protocol}</span></td>
                  {:else if col.key === 'Local'}
                    <td class="mono">{conn.LocalAddress}:{conn.LocalPort}</td>
                  {:else if col.key === 'Remote'}
                    <td class="mono">{conn.RemoteAddress ? `${conn.RemoteAddress}:${conn.RemotePort}` : '-'}</td>
                  {:else if col.key === 'State'}
                    <td>
                      <span class="status-dot" style="background-color: {stateColor(conn.State)};"></span>
                      {conn.State}
                    </td>
                  {:else if col.key === 'Process'}
                    <td>{conn.ProcessName ?? (conn.ProcessId != null ? String(conn.ProcessId) : '-')}</td>
                  {/if}
                {/each}
              {:else if viewType === 'listener'}
                {@const lis = item as unknown as ListenerItem}
                {#each columns as col}
                  {#if col.key === 'Protocol'}
                    <td><span class="badge">{lis.Protocol}</span></td>
                  {:else if col.key === 'Address'}
                    <td class="mono">{lis.Address}</td>
                  {:else if col.key === 'Port'}
                    <td class="numeric mono">{lis.Port}</td>
                  {:else if col.key === 'Process'}
                    <td>{lis.ProcessName ?? (lis.ProcessId != null ? String(lis.ProcessId) : '-')}</td>
                  {:else if col.key === 'ServiceName'}
                    <td>{lis.ServiceName ?? '-'}</td>
                  {/if}
                {/each}
              {:else if viewType === 'interface'}
                {@const iface = item as unknown as InterfaceItem}
                {#each columns as col}
                  {#if col.key === 'IsUp'}
                    <td class="status-col">
                      <span class="status-dot" style="background-color: {iface.IsUp ? 'var(--intent-success)' : 'var(--intent-error)'};"></span>
                    </td>
                  {:else if col.key === 'Name'}
                    <td>{iface.Name}</td>
                  {:else if col.key === 'IPv4Address'}
                    <td class="mono">{iface.IPv4Address ?? '-'}</td>
                  {:else if col.key === 'MacAddress'}
                    <td class="mono">{iface.MacAddress ?? '-'}</td>
                  {:else if col.key === 'Speed'}
                    <td class="numeric">{formatSpeed(iface.Speed)}</td>
                  {:else if col.key === 'BytesSent'}
                    <td class="numeric mono">{formatBytes(iface.BytesSent)}</td>
                  {:else if col.key === 'BytesReceived'}
                    <td class="numeric mono">{formatBytes(iface.BytesReceived)}</td>
                  {:else if col.key === 'Errors'}
                    <td class="numeric">{iface.ErrorsIn + iface.ErrorsOut}</td>
                  {/if}
                {/each}
              {:else if viewType === 'ping'}
                {@const ping = item as unknown as PingItem}
                {#each columns as col}
                  {#if col.key === 'Sequence'}
                    <td class="numeric mono">{ping.Sequence}</td>
                  {:else if col.key === 'Target'}
                    <td class="mono">{ping.Target}</td>
                  {:else if col.key === 'RoundtripMs'}
                    <td class="numeric rtt-cell">
                      <span class="rtt-value mono">{ping.RoundtripMs != null ? ping.RoundtripMs.toFixed(1) + ' ms' : '-'}</span>
                      {#if ping.RoundtripMs != null}
                        <span class="rtt-bar-track">
                          <span class="rtt-bar-fill" style="width: {rttBarWidth(ping.RoundtripMs, maxRtt)}%;"></span>
                        </span>
                      {/if}
                    </td>
                  {:else if col.key === 'Ttl'}
                    <td class="numeric mono">{ping.Ttl ?? '-'}</td>
                  {:else if col.key === 'Success'}
                    <td>
                      <span class="status-dot" style="background-color: {ping.Success ? 'var(--intent-success)' : 'var(--intent-error)'};"></span>
                      {ping.Success ? 'OK' : 'FAIL'}
                    </td>
                  {/if}
                {/each}
              {:else if viewType === 'traceroute'}
                {@const hop = item as unknown as TraceItem}
                {#each columns as col}
                  {#if col.key === 'HopNumber'}
                    <td class="numeric mono">{hop.HopNumber}</td>
                  {:else if col.key === 'Address'}
                    <td class="mono">{hop.Address ?? (hop.TimedOut ? '*' : '-')}</td>
                  {:else if col.key === 'Hostname'}
                    <td>{hop.Hostname ?? '-'}</td>
                  {:else if col.key === 'RoundtripMs'}
                    <td class="numeric rtt-cell">
                      <span class="rtt-value mono">{hop.RoundtripMs != null ? hop.RoundtripMs.toFixed(1) + ' ms' : '-'}</span>
                      {#if hop.RoundtripMs != null}
                        <span class="rtt-bar-track">
                          <span class="rtt-bar-fill" style="width: {rttBarWidth(hop.RoundtripMs, maxRtt)}%;"></span>
                        </span>
                      {/if}
                    </td>
                  {:else if col.key === 'TimedOut'}
                    <td>
                      {#if hop.TimedOut}
                        <span class="timed-out">*</span>
                      {:else}
                        <span class="status-dot" style="background-color: var(--intent-success);"></span>
                        OK
                      {/if}
                    </td>
                  {/if}
                {/each}
              {:else if viewType === 'portTest'}
                {@const pt = item as unknown as PortTestItem}
                {#each columns as col}
                  {#if col.key === 'Host'}
                    <td class="mono">{pt.Host}</td>
                  {:else if col.key === 'Port'}
                    <td class="numeric mono">{pt.Port}</td>
                  {:else if col.key === 'IsOpen'}
                    <td>
                      <span class="status-dot" style="background-color: {pt.IsOpen ? 'var(--intent-success)' : 'var(--intent-error)'};"></span>
                      {pt.IsOpen ? 'OPEN' : 'CLOSED'}
                    </td>
                  {:else if col.key === 'Protocol'}
                    <td><span class="badge">{pt.Protocol}</span></td>
                  {:else if col.key === 'ServiceName'}
                    <td>{pt.ServiceName ?? '-'}</td>
                  {:else if col.key === 'ResponseTimeMs'}
                    <td class="numeric mono">{pt.ResponseTimeMs != null ? pt.ResponseTimeMs.toFixed(1) + ' ms' : '-'}</td>
                  {/if}
                {/each}
              {/if}
            </tr>
          {/each}
        </tbody>
      </table>
    </div>

    <div class="footer-section">
      <span class="footer-info">{itemCount} {viewLabelText}</span>
      {#if totalPages > 1}
        <div class="pagination">
          <button type="button" class="page-btn" disabled={currentPage === 0} onclick={() => currentPage = 0}>
            &laquo;
          </button>
          <button type="button" class="page-btn" disabled={currentPage === 0} onclick={() => currentPage--}>
            &lsaquo;
          </button>
          <span class="page-info">Page {currentPage + 1} of {totalPages}</span>
          <button type="button" class="page-btn" disabled={currentPage >= totalPages - 1} onclick={() => currentPage++}>
            &rsaquo;
          </button>
          <button type="button" class="page-btn" disabled={currentPage >= totalPages - 1} onclick={() => currentPage = totalPages - 1}>
            &raquo;
          </button>
        </div>
      {/if}
    </div>
  {/if}
</div>

<style>
  .network-grid {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
  }

  .stats-row {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-bottom: 1px solid var(--border-color);
  }

  .stat-info {
    color: var(--fg-primary);
    font-weight: 600;
  }

  .stat-error {
    color: var(--intent-error);
    font-weight: 500;
  }

  .grid-container {
    overflow-x: auto;
    max-height: 400px;
    overflow-y: auto;
  }

  .data-grid {
    width: 100%;
    border-collapse: collapse;
    font-size: 0.9em;
  }

  .data-grid thead {
    position: sticky;
    top: 0;
    z-index: 1;
  }

  .data-grid th {
    padding: 4px 10px;
    text-align: left;
    background-color: var(--bg-tertiary);
    color: var(--fg-secondary);
    font-weight: 600;
    border-bottom: 1px solid var(--border-color);
    white-space: nowrap;
    cursor: pointer;
    user-select: none;
  }

  .data-grid th:hover {
    color: var(--fg-primary);
  }

  .data-grid th.numeric {
    text-align: right;
  }

  .data-grid th.status-col {
    width: 20px;
    cursor: default;
  }

  .sort-indicator {
    font-size: 0.7em;
    color: var(--accent);
  }

  .data-grid td {
    padding: 3px 10px;
    color: var(--fg-primary);
    border-bottom: 1px solid color-mix(in srgb, var(--border-color) 40%, transparent);
    white-space: nowrap;
    max-width: 300px;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .data-grid td.numeric {
    text-align: right;
  }

  .data-grid td.mono {
    font-family: var(--font-mono);
  }

  .status-col {
    width: 20px;
    text-align: center;
  }

  .status-dot {
    display: inline-block;
    width: 6px;
    height: 6px;
    border-radius: 50%;
    margin-right: 4px;
    vertical-align: middle;
  }

  .badge {
    font-weight: 600;
    font-size: 0.9em;
    color: var(--accent);
  }

  .timed-out {
    color: var(--intent-error);
    font-weight: 600;
  }

  .rtt-cell {
    display: flex;
    align-items: center;
    gap: 6px;
    justify-content: flex-end;
  }

  .rtt-value {
    flex-shrink: 0;
    min-width: 5em;
    text-align: right;
  }

  .rtt-bar-track {
    width: 40px;
    height: 4px;
    background-color: color-mix(in srgb, var(--border-color) 60%, transparent);
    border-radius: 2px;
    overflow: hidden;
    flex-shrink: 0;
  }

  .rtt-bar-fill {
    display: block;
    height: 100%;
    background-color: var(--accent);
    border-radius: 2px;
    transition: width 0.15s ease;
  }

  .alt-row {
    background-color: color-mix(in srgb, var(--bg-tertiary) 30%, transparent);
  }

  .footer-section {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 6px 12px;
    border-top: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .footer-info {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .pagination {
    display: flex;
    align-items: center;
    gap: 4px;
  }

  .page-btn {
    padding: 2px 6px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.9em;
    cursor: pointer;
  }

  .page-btn:hover:not(:disabled) {
    background-color: var(--bg-secondary);
    color: var(--fg-primary);
  }

  .page-btn:disabled {
    opacity: 0.3;
    cursor: default;
  }

  .page-info {
    color: var(--fg-muted);
    font-size: 0.85em;
    padding: 0 4px;
  }
</style>
