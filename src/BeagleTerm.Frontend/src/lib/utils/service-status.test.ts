import { describe, it, expect } from 'vitest';
import {
  isServiceHealthy,
  extractServiceStatusData,
  getHealthClass,
} from './service-status';

describe('isServiceHealthy', () => {
  describe('healthy statuses', () => {
    it('returns true for "running"', () => {
      expect(isServiceHealthy('running')).toBe(true);
    });

    it('returns true for "Running"', () => {
      expect(isServiceHealthy('Running')).toBe(true);
    });

    it('returns true for "RUNNING"', () => {
      expect(isServiceHealthy('RUNNING')).toBe(true);
    });

    it('returns true for "healthy"', () => {
      expect(isServiceHealthy('healthy')).toBe(true);
    });

    it('returns true for "Healthy"', () => {
      expect(isServiceHealthy('Healthy')).toBe(true);
    });

    it('returns true for "up"', () => {
      expect(isServiceHealthy('up')).toBe(true);
    });

    it('returns true for "Up"', () => {
      expect(isServiceHealthy('Up')).toBe(true);
    });
  });

  describe('unhealthy statuses', () => {
    it('returns false for "stopped"', () => {
      expect(isServiceHealthy('stopped')).toBe(false);
    });

    it('returns false for "Stopped"', () => {
      expect(isServiceHealthy('Stopped')).toBe(false);
    });

    it('returns false for "down"', () => {
      expect(isServiceHealthy('down')).toBe(false);
    });

    it('returns false for "error"', () => {
      expect(isServiceHealthy('error')).toBe(false);
    });

    it('returns false for "Error"', () => {
      expect(isServiceHealthy('Error')).toBe(false);
    });

    it('returns false for "failed"', () => {
      expect(isServiceHealthy('failed')).toBe(false);
    });

    it('returns false for "degraded"', () => {
      expect(isServiceHealthy('degraded')).toBe(false);
    });

    it('returns false for "starting"', () => {
      expect(isServiceHealthy('starting')).toBe(false);
    });

    it('returns false for "stopping"', () => {
      expect(isServiceHealthy('stopping')).toBe(false);
    });

    it('returns false for "unknown"', () => {
      expect(isServiceHealthy('unknown')).toBe(false);
    });
  });

  describe('edge cases', () => {
    it('returns false for undefined', () => {
      expect(isServiceHealthy(undefined)).toBe(false);
    });

    it('returns false for empty string', () => {
      expect(isServiceHealthy('')).toBe(false);
    });

    it('returns false for null-like input', () => {
      expect(isServiceHealthy(undefined)).toBe(false);
    });
  });
});

describe('extractServiceStatusData', () => {
  it('extracts all fields from complete data', () => {
    const data = {
      name: 'nginx',
      status: 'running',
      port: 80,
      health: 'ok',
      uptime: '3d 12h',
    };
    const result = extractServiceStatusData(data);
    expect(result).toEqual({
      name: 'nginx',
      status: 'running',
      port: 80,
      health: 'ok',
      uptime: '3d 12h',
    });
  });

  it('uses default "Unknown" for missing name', () => {
    const data = { status: 'running' };
    const result = extractServiceStatusData(data);
    expect(result.name).toBe('Unknown');
  });

  it('uses default "unknown" for missing status', () => {
    const data = { name: 'nginx' };
    const result = extractServiceStatusData(data);
    expect(result.status).toBe('unknown');
  });

  it('returns undefined for missing port', () => {
    const data = { name: 'nginx', status: 'running' };
    const result = extractServiceStatusData(data);
    expect(result.port).toBeUndefined();
  });

  it('returns undefined for missing health', () => {
    const data = { name: 'nginx', status: 'running' };
    const result = extractServiceStatusData(data);
    expect(result.health).toBeUndefined();
  });

  it('returns undefined for missing uptime', () => {
    const data = { name: 'nginx', status: 'running' };
    const result = extractServiceStatusData(data);
    expect(result.uptime).toBeUndefined();
  });

  it('handles empty object', () => {
    const data = {};
    const result = extractServiceStatusData(data);
    expect(result).toEqual({
      name: 'Unknown',
      status: 'unknown',
      port: undefined,
      health: undefined,
      uptime: undefined,
    });
  });

  it('preserves port number 0', () => {
    const data = { name: 'nginx', status: 'running', port: 0 };
    const result = extractServiceStatusData(data);
    expect(result.port).toBe(0);
  });

  it('handles port as valid number', () => {
    const data = { name: 'postgres', status: 'running', port: 5432 };
    const result = extractServiceStatusData(data);
    expect(result.port).toBe(5432);
  });

  it('handles empty string for health', () => {
    const data = { name: 'nginx', status: 'running', health: '' };
    const result = extractServiceStatusData(data);
    expect(result.health).toBe('');
  });

  it('handles empty string for uptime', () => {
    const data = { name: 'nginx', status: 'running', uptime: '' };
    const result = extractServiceStatusData(data);
    expect(result.uptime).toBe('');
  });
});

describe('getHealthClass', () => {
  it('returns "healthy" for "running" status', () => {
    expect(getHealthClass('running')).toBe('healthy');
  });

  it('returns "healthy" for "healthy" status', () => {
    expect(getHealthClass('healthy')).toBe('healthy');
  });

  it('returns "healthy" for "up" status', () => {
    expect(getHealthClass('up')).toBe('healthy');
  });

  it('returns "healthy" for "Running" (case insensitive)', () => {
    expect(getHealthClass('Running')).toBe('healthy');
  });

  it('returns "unhealthy" for "stopped" status', () => {
    expect(getHealthClass('stopped')).toBe('unhealthy');
  });

  it('returns "unhealthy" for "error" status', () => {
    expect(getHealthClass('error')).toBe('unhealthy');
  });

  it('returns "unhealthy" for "unknown" status', () => {
    expect(getHealthClass('unknown')).toBe('unhealthy');
  });

  it('returns "unhealthy" for undefined status', () => {
    expect(getHealthClass(undefined)).toBe('unhealthy');
  });

  it('returns "unhealthy" for empty string status', () => {
    expect(getHealthClass('')).toBe('unhealthy');
  });

  it('returns "unhealthy" for "down" status', () => {
    expect(getHealthClass('down')).toBe('unhealthy');
  });

  it('returns "unhealthy" for "failed" status', () => {
    expect(getHealthClass('failed')).toBe('unhealthy');
  });

  it('returns "unhealthy" for "degraded" status', () => {
    expect(getHealthClass('degraded')).toBe('unhealthy');
  });

  it('returns "unhealthy" for "starting" status', () => {
    expect(getHealthClass('starting')).toBe('unhealthy');
  });

  it('returns "unhealthy" for "stopping" status', () => {
    expect(getHealthClass('stopping')).toBe('unhealthy');
  });
});

describe('integration scenarios', () => {
  it('correctly identifies a healthy running service', () => {
    const data = {
      name: 'nginx',
      status: 'running',
      port: 80,
      health: 'ok',
      uptime: '3d 12h',
    };
    const extracted = extractServiceStatusData(data);
    expect(isServiceHealthy(extracted.status)).toBe(true);
    expect(getHealthClass(extracted.status)).toBe('healthy');
  });

  it('correctly identifies a stopped service', () => {
    const data = {
      name: 'apache',
      status: 'stopped',
    };
    const extracted = extractServiceStatusData(data);
    expect(isServiceHealthy(extracted.status)).toBe(false);
    expect(getHealthClass(extracted.status)).toBe('unhealthy');
  });

  it('correctly identifies a service in error state', () => {
    const data = {
      name: 'postgres',
      status: 'error',
      health: 'connection failed',
    };
    const extracted = extractServiceStatusData(data);
    expect(isServiceHealthy(extracted.status)).toBe(false);
    expect(getHealthClass(extracted.status)).toBe('unhealthy');
  });

  it('handles service with minimal data', () => {
    const data = { name: 'redis' };
    const extracted = extractServiceStatusData(data);
    expect(extracted.name).toBe('redis');
    expect(extracted.status).toBe('unknown');
    expect(isServiceHealthy(extracted.status)).toBe(false);
    expect(getHealthClass(extracted.status)).toBe('unhealthy');
  });

  it('handles service with status but no name', () => {
    const data = { status: 'up', port: 8080 };
    const extracted = extractServiceStatusData(data);
    expect(extracted.name).toBe('Unknown');
    expect(extracted.status).toBe('up');
    expect(isServiceHealthy(extracted.status)).toBe(true);
    expect(getHealthClass(extracted.status)).toBe('healthy');
  });
});
