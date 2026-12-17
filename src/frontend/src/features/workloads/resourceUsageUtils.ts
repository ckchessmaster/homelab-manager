export function formatCpuMillis(millis?: number | null): string {
  if (millis === null || millis === undefined || Number.isNaN(millis)) {
    return '—'
  }
  const rounded = Math.max(0, Math.round(millis))
  if (rounded >= 1000) {
    return `${(rounded / 1000).toFixed(2)} cores`
  }
  return `${rounded}m`
}

export function formatMemoryBytes(bytes?: number | null): string {
  if (bytes === null || bytes === undefined || Number.isNaN(bytes)) {
    return '—'
  }
  if (bytes <= 0) {
    return '0 MiB'
  }
  const kib = 1024
  const mib = kib * 1024
  const gib = mib * 1024
  const tib = gib * 1024

  if (bytes >= tib) {
    return `${(bytes / tib).toFixed(2)} TiB`
  }
  if (bytes >= gib) {
    return `${(bytes / gib).toFixed(2)} GiB`
  }
  if (bytes >= mib) {
    const val = bytes / mib
    return val >= 100 ? `${Math.round(val)} MiB` : `${val.toFixed(1)} MiB`
  }
  if (bytes >= kib) {
    return `${Math.round(bytes / kib)} KiB`
  }
  return `${Math.round(bytes)} B`
}

export function getUtilizationPercent(
  usage?: number | null,
  limit?: number | null
): number | null {
  if (
    usage === null ||
    usage === undefined ||
    limit === null ||
    limit === undefined ||
    limit <= 0
  ) {
    return null
  }
  return Math.max(0, Math.min(100, Math.round((usage / limit) * 100)))
}

export function getUtilizationTone(
  percent: number | null,
  kind: 'cpu' | 'memory'
): { barClass: string; textClass: string } {
  if (percent !== null) {
    if (percent >= 90) {
      return { barClass: 'bg-rose-500', textClass: 'text-rose-400' }
    }
    if (percent >= 70) {
      return { barClass: 'bg-amber-500', textClass: 'text-amber-400' }
    }
  }
  if (kind === 'cpu') {
    return { barClass: 'bg-sky-500', textClass: 'text-sky-400' }
  }
  return { barClass: 'bg-emerald-500', textClass: 'text-emerald-400' }
}

export function hasAnyResourceData(data: {
  cpuUsageMillis?: number | null
  memoryUsageBytes?: number | null
  cpuRequestMillis?: number | null
  cpuLimitMillis?: number | null
  memoryRequestBytes?: number | null
  memoryLimitBytes?: number | null
}): boolean {
  return (
    (data.cpuUsageMillis !== null && data.cpuUsageMillis !== undefined) ||
    (data.memoryUsageBytes !== null && data.memoryUsageBytes !== undefined) ||
    (data.cpuRequestMillis !== null && data.cpuRequestMillis !== undefined) ||
    (data.cpuLimitMillis !== null && data.cpuLimitMillis !== undefined) ||
    (data.memoryRequestBytes !== null && data.memoryRequestBytes !== undefined) ||
    (data.memoryLimitBytes !== null && data.memoryLimitBytes !== undefined)
  )
}
