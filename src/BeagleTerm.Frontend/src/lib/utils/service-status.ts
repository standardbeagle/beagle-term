/**
 * Pure utility functions for ServiceStatusWidget.
 * Extracted for testability and reusability.
 */

/** Service status data extracted from raw widget data. */
export interface ServiceStatusData {
  name: string;
  status: string;
  port: number | undefined;
  health: string | undefined;
  uptime: string | undefined;
}

/**
 * Determine if a service status represents a healthy state.
 * Healthy statuses: 'running', 'healthy', 'up'.
 */
export function isServiceHealthy(status: string | undefined): boolean {
  if (!status) return false;
  const normalized = status.toLowerCase();
  return normalized === 'running' || normalized === 'healthy' || normalized === 'up';
}

/**
 * Extract typed service status data from raw widget data with safe defaults.
 */
export function extractServiceStatusData(data: Record<string, unknown>): ServiceStatusData {
  return {
    name: (data.name as string) ?? 'Unknown',
    status: (data.status as string) ?? 'unknown',
    port: (data.port as number | undefined),
    health: (data.health as string | undefined),
    uptime: (data.uptime as string | undefined),
  };
}

/**
 * Get the CSS class name for the health state of a service.
 * Returns 'healthy' if the service is healthy, 'unhealthy' otherwise.
 */
export function getHealthClass(status: string | undefined): string {
  return isServiceHealthy(status) ? 'healthy' : 'unhealthy';
}
