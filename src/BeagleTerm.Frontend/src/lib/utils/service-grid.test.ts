import { describe, it, expect } from 'vitest';
import {
  detectViewType,
  columnsForView,
  viewLabel,
  statusColor,
  startTypeBadgeColor,
  logLevelColor,
  formatMemory,
  formatUptime,
  formatTimestamp,
  cpuBarWidth,
  getServiceCellValue,
  getLogCellValue,
  sortIndicator,
  sortItems,
  serviceColumns,
  logColumns,
} from './service-grid';

describe('detectViewType', () => {
  it('returns "service" for empty items', () => {
    expect(detectViewType([])).toBe('service');
  });

  it('returns "log" when first item has Level and Message', () => {
    const items = [{ Level: 'Error', Message: 'something failed', Timestamp: '2024-01-01' }];
    expect(detectViewType(items)).toBe('log');
  });

  it('returns "service" when first item has Name and Status', () => {
    const items = [{ Name: 'nginx', Status: 'Running', StartType: 'Automatic' }];
    expect(detectViewType(items)).toBe('service');
  });

  it('returns "service" as fallback for unrecognized item shape', () => {
    const items = [{ someUnknownField: 42 }];
    expect(detectViewType(items)).toBe('service');
  });

  it('returns "service" when item has Message but no Level', () => {
    const items = [{ Message: 'hello' }];
    expect(detectViewType(items)).toBe('service');
  });

  it('returns "service" when item has Level but no Message', () => {
    const items = [{ Level: 'Error' }];
    expect(detectViewType(items)).toBe('service');
  });
});

describe('columnsForView', () => {
  it('returns serviceColumns for "service"', () => {
    expect(columnsForView('service')).toBe(serviceColumns);
  });

  it('returns logColumns for "log"', () => {
    expect(columnsForView('log')).toBe(logColumns);
  });

  it('service columns have 8 entries', () => {
    expect(serviceColumns).toHaveLength(8);
  });

  it('log columns have 4 entries', () => {
    expect(logColumns).toHaveLength(4);
  });

  it('service columns include Status with empty label', () => {
    const statusCol = serviceColumns.find((c) => c.key === 'Status');
    expect(statusCol).toBeDefined();
    expect(statusCol!.label).toBe('');
    expect(statusCol!.numeric).toBe(false);
  });

  it('service columns include numeric PID column', () => {
    const pidCol = serviceColumns.find((c) => c.key === 'Pid');
    expect(pidCol).toBeDefined();
    expect(pidCol!.label).toBe('PID');
    expect(pidCol!.numeric).toBe(true);
  });
});

describe('viewLabel', () => {
  it('returns "services" for service', () => {
    expect(viewLabel('service')).toBe('services');
  });

  it('returns "log entries" for log', () => {
    expect(viewLabel('log')).toBe('log entries');
  });
});

describe('statusColor', () => {
  it('returns green for Running', () => {
    expect(statusColor('Running')).toContain('#22c55e');
  });

  it('returns red for Stopped', () => {
    expect(statusColor('Stopped')).toContain('#ef4444');
  });

  it('returns yellow for Starting', () => {
    expect(statusColor('Starting')).toContain('#eab308');
  });

  it('returns orange for Stopping', () => {
    expect(statusColor('Stopping')).toContain('#f97316');
  });

  it('returns orange for Degraded', () => {
    expect(statusColor('Degraded')).toContain('#f97316');
  });

  it('returns muted for unknown status', () => {
    expect(statusColor('SomethingElse')).toContain('#9ca3af');
  });
});

describe('startTypeBadgeColor', () => {
  it('returns blue for Automatic', () => {
    expect(startTypeBadgeColor('Automatic')).toContain('#3b82f6');
  });

  it('returns red for Disabled', () => {
    expect(startTypeBadgeColor('Disabled')).toContain('#ef4444');
  });

  it('returns muted for Manual', () => {
    expect(startTypeBadgeColor('Manual')).toContain('#9ca3af');
  });

  it('returns muted for unknown start type', () => {
    expect(startTypeBadgeColor('Custom')).toContain('#9ca3af');
  });
});

describe('logLevelColor', () => {
  it('returns red for Error', () => {
    expect(logLevelColor('Error')).toContain('#ef4444');
  });

  it('returns orange for Warning', () => {
    expect(logLevelColor('Warning')).toContain('#f97316');
  });

  it('returns yellow for Notice', () => {
    expect(logLevelColor('Notice')).toContain('#eab308');
  });

  it('returns muted for Debug', () => {
    expect(logLevelColor('Debug')).toContain('#9ca3af');
  });

  it('returns fg-primary for Info', () => {
    expect(logLevelColor('Info')).toContain('--fg-primary');
  });

  it('returns fg-primary for unknown level', () => {
    expect(logLevelColor('Trace')).toContain('--fg-primary');
  });
});

describe('formatMemory', () => {
  it('returns "0 B" for zero', () => {
    expect(formatMemory(0)).toBe('0 B');
  });

  it('returns "0 B" for NaN', () => {
    expect(formatMemory('abc')).toBe('0 B');
  });

  it('returns "0 B" for null', () => {
    expect(formatMemory(null)).toBe('0 B');
  });

  it('formats small byte values', () => {
    expect(formatMemory(512)).toBe('512 B');
  });

  it('formats kilobytes', () => {
    expect(formatMemory(1024)).toBe('1.0 KB');
    expect(formatMemory(1536)).toBe('1.5 KB');
  });

  it('formats megabytes', () => {
    expect(formatMemory(1048576)).toBe('1.0 MB');
    expect(formatMemory(5242880)).toBe('5.0 MB');
  });

  it('formats gigabytes', () => {
    expect(formatMemory(1073741824)).toBe('1.0 GB');
    expect(formatMemory(2147483648)).toBe('2.0 GB');
  });
});

describe('formatUptime', () => {
  it('returns "-" for null', () => {
    expect(formatUptime(null)).toBe('-');
  });

  it('returns "-" for undefined', () => {
    expect(formatUptime(undefined)).toBe('-');
  });

  it('returns "-" for empty string', () => {
    expect(formatUptime('')).toBe('-');
  });

  it('formats days and hours', () => {
    expect(formatUptime('3.12:30:45')).toBe('3d 12h');
  });

  it('formats hours and minutes', () => {
    expect(formatUptime('05:30:10')).toBe('5h 30m');
  });

  it('formats minutes only', () => {
    expect(formatUptime('00:15:00')).toBe('15m');
  });

  it('formats seconds only', () => {
    expect(formatUptime('00:00:42')).toBe('42s');
  });

  it('handles TimeSpan with fractional seconds', () => {
    expect(formatUptime('02:15:30.1234567')).toBe('2h 15m');
  });

  it('returns raw string for non-matching format', () => {
    expect(formatUptime('unknown')).toBe('unknown');
  });

  it('handles 1-day uptime', () => {
    expect(formatUptime('1.00:00:00')).toBe('1d 0h');
  });
});

describe('formatTimestamp', () => {
  it('returns empty string for null', () => {
    expect(formatTimestamp(null)).toBe('');
  });

  it('returns empty string for undefined', () => {
    expect(formatTimestamp(undefined)).toBe('');
  });

  it('returns empty string for empty string', () => {
    expect(formatTimestamp('')).toBe('');
  });

  it('returns raw string for invalid date', () => {
    expect(formatTimestamp('not-a-date')).toBe('not-a-date');
  });

  it('formats a valid ISO timestamp into a date AND a time', () => {
    const result = formatTimestamp('2024-06-15T10:30:00Z');

    // Asserting only truthy/non-empty could not fail for any of the ways this actually breaks:
    // formatTimestamp returns its INPUT unchanged for an unparseable date, so "truthy" is
    // equally true of success and of that failure. It exact-matches nothing here because the
    // output is locale-dependent by design (toLocaleDateString/TimeString with `undefined`),
    // so it checks the parts that hold in every locale.
    expect(result).not.toBe('2024-06-15T10:30:00Z'); // actually reformatted, not passed through
    expect(result).toContain('2024');                // the year survived
    expect(result).toContain('15');                  // the day survived
    expect(result).toMatch(/\d{1,2}:\d{2}:\d{2}/);   // and a h:mm:ss time is present
  });
});

describe('cpuBarWidth', () => {
  it('returns 0 for zero', () => {
    expect(cpuBarWidth(0)).toBe(0);
  });

  it('returns 0 for negative', () => {
    expect(cpuBarWidth(-10)).toBe(0);
  });

  it('returns the value for normal percentage', () => {
    expect(cpuBarWidth(50)).toBe(50);
    expect(cpuBarWidth(75)).toBe(75);
  });

  it('caps at 100', () => {
    expect(cpuBarWidth(150)).toBe(100);
  });

  it('returns 100 for exactly 100', () => {
    expect(cpuBarWidth(100)).toBe(100);
  });
});

describe('getServiceCellValue', () => {
  it('formats MemoryBytes through formatMemory', () => {
    expect(getServiceCellValue({ MemoryBytes: 1048576 }, 'MemoryBytes')).toBe('1.0 MB');
  });

  it('returns empty string for CpuPercent', () => {
    expect(getServiceCellValue({ CpuPercent: 45.2 }, 'CpuPercent')).toBe('');
  });

  it('formats Uptime through formatUptime', () => {
    expect(getServiceCellValue({ Uptime: '02:15:30' }, 'Uptime')).toBe('2h 15m');
  });

  it('returns empty string for Status', () => {
    expect(getServiceCellValue({ Status: 'Running' }, 'Status')).toBe('');
  });

  it('returns empty string for StartType', () => {
    expect(getServiceCellValue({ StartType: 'Automatic' }, 'StartType')).toBe('');
  });

  it('returns PID as string when present', () => {
    expect(getServiceCellValue({ Pid: 1234 }, 'Pid')).toBe('1234');
  });

  it('returns "-" for null Pid', () => {
    expect(getServiceCellValue({ Pid: null }, 'Pid')).toBe('-');
  });

  it('returns "-" for missing Pid', () => {
    expect(getServiceCellValue({}, 'Pid')).toBe('-');
  });

  it('returns stringified value for generic key', () => {
    expect(getServiceCellValue({ Name: 'nginx' }, 'Name')).toBe('nginx');
    expect(getServiceCellValue({ User: 'root' }, 'User')).toBe('root');
  });

  it('returns "-" for null generic value', () => {
    expect(getServiceCellValue({ Name: null }, 'Name')).toBe('-');
  });

  it('returns "-" for missing generic key', () => {
    expect(getServiceCellValue({}, 'Name')).toBe('-');
  });
});

describe('getLogCellValue', () => {
  it('formats Timestamp through formatTimestamp', () => {
    const result = getLogCellValue({ Timestamp: '2024-06-15T10:30:00Z' }, 'Timestamp');

    // The point of this test is that the value is ROUTED through formatTimestamp, so it has to
    // assert the routing happened. Truthy could not tell that apart from returning the raw
    // field, which is the bug it exists to catch.
    expect(result).toBe(formatTimestamp('2024-06-15T10:30:00Z'));
    expect(result).not.toBe('2024-06-15T10:30:00Z');
  });

  it('returns empty string for Level', () => {
    expect(getLogCellValue({ Level: 'Error' }, 'Level')).toBe('');
  });

  it('returns stringified value for Message', () => {
    expect(getLogCellValue({ Message: 'something broke' }, 'Message')).toBe('something broke');
  });

  it('returns stringified value for Unit', () => {
    expect(getLogCellValue({ Unit: 'nginx.service' }, 'Unit')).toBe('nginx.service');
  });

  it('returns "-" for null value', () => {
    expect(getLogCellValue({ Unit: null }, 'Unit')).toBe('-');
  });

  it('returns "-" for missing key', () => {
    expect(getLogCellValue({}, 'Unit')).toBe('-');
  });
});

describe('sortIndicator', () => {
  it('returns empty string when column is not the sort column', () => {
    expect(sortIndicator('Name', 'Status', 'asc')).toBe('');
  });

  it('returns empty string when sortColumn is null', () => {
    expect(sortIndicator(null, 'Name', 'asc')).toBe('');
  });

  it('returns up arrow for ascending sort', () => {
    expect(sortIndicator('Name', 'Name', 'asc')).toBe(' \u25B2');
  });

  it('returns down arrow for descending sort', () => {
    expect(sortIndicator('Name', 'Name', 'desc')).toBe(' \u25BC');
  });
});

describe('sortItems', () => {
  it('returns items unchanged when sortColumn is null', () => {
    const items = [{ Name: 'b' }, { Name: 'a' }];
    expect(sortItems(items, null, 'asc')).toBe(items);
  });

  it('sorts strings ascending', () => {
    const items = [
      { Name: 'nginx' },
      { Name: 'apache' },
      { Name: 'redis' },
    ];
    const sorted = sortItems(items, 'Name', 'asc');
    expect(sorted.map((i) => i.Name)).toEqual(['apache', 'nginx', 'redis']);
  });

  it('sorts strings descending', () => {
    const items = [
      { Name: 'nginx' },
      { Name: 'apache' },
      { Name: 'redis' },
    ];
    const sorted = sortItems(items, 'Name', 'desc');
    expect(sorted.map((i) => i.Name)).toEqual(['redis', 'nginx', 'apache']);
  });

  it('sorts numbers ascending', () => {
    const items = [{ Pid: 500 }, { Pid: 100 }, { Pid: 300 }];
    const sorted = sortItems(items, 'Pid', 'asc');
    expect(sorted.map((i) => i.Pid)).toEqual([100, 300, 500]);
  });

  it('sorts numbers descending', () => {
    const items = [{ Pid: 500 }, { Pid: 100 }, { Pid: 300 }];
    const sorted = sortItems(items, 'Pid', 'desc');
    expect(sorted.map((i) => i.Pid)).toEqual([500, 300, 100]);
  });

  it('does not mutate the original array', () => {
    const items = [{ Pid: 500 }, { Pid: 100 }];
    const original = [...items];
    sortItems(items, 'Pid', 'asc');
    expect(items).toEqual(original);
  });

  it('handles null values by pushing them to the end in ascending order', () => {
    const items = [
      { Name: 'alpha' },
      { Name: null },
      { Name: 'beta' },
    ];
    const sorted = sortItems(items, 'Name', 'asc');
    expect(sorted[0].Name).toBe('alpha');
    expect(sorted[1].Name).toBe('beta');
    expect(sorted[2].Name).toBeNull();
  });

  it('handles undefined values by pushing them to the end in ascending order', () => {
    const items = [
      { Name: 'alpha' },
      {},
      { Name: 'beta' },
    ];
    const sorted = sortItems(items, 'Name', 'asc');
    expect(sorted[0].Name).toBe('alpha');
    expect(sorted[1].Name).toBe('beta');
    expect(sorted[2].Name).toBeUndefined();
  });
});
