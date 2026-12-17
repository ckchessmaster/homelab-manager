import { Cpu, MemoryStick } from 'lucide-react'
import {
  formatCpuMillis,
  formatMemoryBytes,
  getUtilizationPercent,
  getUtilizationTone,
  hasAnyResourceData,
} from './resourceUsageUtils'

export interface ResourceUsageBarProps {
  cpuUsageMillis?: number | null
  memoryUsageBytes?: number | null
  cpuRequestMillis?: number | null
  cpuLimitMillis?: number | null
  memoryRequestBytes?: number | null
  memoryLimitBytes?: number | null
  variant?: 'compact' | 'detailed'
}

export function ResourceUsageBar({
  cpuUsageMillis,
  memoryUsageBytes,
  cpuRequestMillis,
  cpuLimitMillis,
  memoryRequestBytes,
  memoryLimitBytes,
  variant = 'compact',
}: ResourceUsageBarProps) {
  const hasData = hasAnyResourceData({
    cpuUsageMillis,
    memoryUsageBytes,
    cpuRequestMillis,
    cpuLimitMillis,
    memoryRequestBytes,
    memoryLimitBytes,
  })

  if (!hasData) {
    return (
      <span
        className="text-zinc-600 font-mono text-xs"
        title="Metrics unavailable (metrics-server not reporting or no running pods)"
      >
        —
      </span>
    )
  }

  const cpuPct = getUtilizationPercent(cpuUsageMillis, cpuLimitMillis)
  const memPct = getUtilizationPercent(memoryUsageBytes, memoryLimitBytes)
  const cpuTone = getUtilizationTone(cpuPct, 'cpu')
  const memTone = getUtilizationTone(memPct, 'memory')

  const cpuTooltipParts: string[] = [
    `CPU Usage: ${formatCpuMillis(cpuUsageMillis)}`,
  ]
  if (cpuRequestMillis !== null && cpuRequestMillis !== undefined) {
    cpuTooltipParts.push(`Request: ${formatCpuMillis(cpuRequestMillis)}`)
  }
  if (cpuLimitMillis !== null && cpuLimitMillis !== undefined) {
    cpuTooltipParts.push(`Limit: ${formatCpuMillis(cpuLimitMillis)}`)
  }
  if (cpuPct !== null) {
    cpuTooltipParts.push(`Utilization: ${cpuPct}%`)
  }

  const memTooltipParts: string[] = [
    `Memory Usage: ${formatMemoryBytes(memoryUsageBytes)}`,
  ]
  if (memoryRequestBytes !== null && memoryRequestBytes !== undefined) {
    memTooltipParts.push(`Request: ${formatMemoryBytes(memoryRequestBytes)}`)
  }
  if (memoryLimitBytes !== null && memoryLimitBytes !== undefined) {
    memTooltipParts.push(`Limit: ${formatMemoryBytes(memoryLimitBytes)}`)
  }
  if (memPct !== null) {
    memTooltipParts.push(`Utilization: ${memPct}%`)
  }

  if (variant === 'compact') {
    return (
      <div className="space-y-1.5 min-w-[130px] max-w-[180px] font-mono text-[11px]">
        {/* CPU line */}
        <div className="space-y-0.5" title={cpuTooltipParts.join(' • ')}>
          <div className="flex items-center justify-between gap-2">
            <span className="inline-flex items-center gap-1 text-zinc-500">
              <Cpu className="h-3 w-3 shrink-0 text-sky-400/80" />
              <span className={cpuUsageMillis != null ? cpuTone.textClass : 'text-zinc-500'}>
                {formatCpuMillis(cpuUsageMillis)}
              </span>
            </span>
            {cpuLimitMillis != null ? (
              <span className="text-[10px] text-zinc-500">
                / {formatCpuMillis(cpuLimitMillis)}
              </span>
            ) : cpuRequestMillis != null ? (
              <span className="text-[10px] text-zinc-500">
                req {formatCpuMillis(cpuRequestMillis)}
              </span>
            ) : null}
          </div>
          {cpuPct !== null && (
            <div className="h-1 w-full bg-zinc-800 rounded-full overflow-hidden">
              <div
                className={`h-full rounded-full transition-all ${cpuTone.barClass}`}
                style={{ width: `${cpuPct}%` }}
              />
            </div>
          )}
        </div>

        {/* Memory line */}
        <div className="space-y-0.5" title={memTooltipParts.join(' • ')}>
          <div className="flex items-center justify-between gap-2">
            <span className="inline-flex items-center gap-1 text-zinc-500">
              <MemoryStick className="h-3 w-3 shrink-0 text-emerald-400/80" />
              <span className={memoryUsageBytes != null ? memTone.textClass : 'text-zinc-500'}>
                {formatMemoryBytes(memoryUsageBytes)}
              </span>
            </span>
            {memoryLimitBytes != null ? (
              <span className="text-[10px] text-zinc-500">
                / {formatMemoryBytes(memoryLimitBytes)}
              </span>
            ) : memoryRequestBytes != null ? (
              <span className="text-[10px] text-zinc-500">
                req {formatMemoryBytes(memoryRequestBytes)}
              </span>
            ) : null}
          </div>
          {memPct !== null && (
            <div className="h-1 w-full bg-zinc-800 rounded-full overflow-hidden">
              <div
                className={`h-full rounded-full transition-all ${memTone.barClass}`}
                style={{ width: `${memPct}%` }}
              />
            </div>
          )}
        </div>
      </div>
    )
  }

  return (
    <div className="grid grid-cols-1 sm:grid-cols-2 gap-2.5 font-mono text-[11px]">
      {/* CPU Detailed Card */}
      <div
        className="p-2 rounded-lg bg-zinc-950/70 border border-zinc-800/80 space-y-1"
        title={cpuTooltipParts.join(' • ')}
      >
        <div className="flex items-center justify-between gap-1.5">
          <span className="inline-flex items-center gap-1 text-zinc-400 font-sans text-[10px] font-medium uppercase tracking-wide">
            <Cpu className="h-3 w-3 text-sky-400" />
            CPU
          </span>
          <span className={`font-semibold ${cpuUsageMillis != null ? cpuTone.textClass : 'text-zinc-500'}`}>
            {formatCpuMillis(cpuUsageMillis)}
            {cpuLimitMillis != null && (
              <span className="text-zinc-500 font-normal"> / {formatCpuMillis(cpuLimitMillis)}</span>
            )}
          </span>
        </div>
        {cpuPct !== null && (
          <div className="h-1.5 w-full bg-zinc-800 rounded-full overflow-hidden">
            <div
              className={`h-full rounded-full transition-all ${cpuTone.barClass}`}
              style={{ width: `${cpuPct}%` }}
            />
          </div>
        )}
        {(cpuRequestMillis != null || cpuLimitMillis != null) && (
          <div className="flex items-center justify-between text-[10px] text-zinc-500">
            <span>Req: {formatCpuMillis(cpuRequestMillis)}</span>
            <span>Lim: {formatCpuMillis(cpuLimitMillis)}</span>
          </div>
        )}
      </div>

      {/* Memory Detailed Card */}
      <div
        className="p-2 rounded-lg bg-zinc-950/70 border border-zinc-800/80 space-y-1"
        title={memTooltipParts.join(' • ')}
      >
        <div className="flex items-center justify-between gap-1.5">
          <span className="inline-flex items-center gap-1 text-zinc-400 font-sans text-[10px] font-medium uppercase tracking-wide">
            <MemoryStick className="h-3 w-3 text-emerald-400" />
            Memory
          </span>
          <span className={`font-semibold ${memoryUsageBytes != null ? memTone.textClass : 'text-zinc-500'}`}>
            {formatMemoryBytes(memoryUsageBytes)}
            {memoryLimitBytes != null && (
              <span className="text-zinc-500 font-normal"> / {formatMemoryBytes(memoryLimitBytes)}</span>
            )}
          </span>
        </div>
        {memPct !== null && (
          <div className="h-1.5 w-full bg-zinc-800 rounded-full overflow-hidden">
            <div
              className={`h-full rounded-full transition-all ${memTone.barClass}`}
              style={{ width: `${memPct}%` }}
            />
          </div>
        )}
        {(memoryRequestBytes != null || memoryLimitBytes != null) && (
          <div className="flex items-center justify-between text-[10px] text-zinc-500">
            <span>Req: {formatMemoryBytes(memoryRequestBytes)}</span>
            <span>Lim: {formatMemoryBytes(memoryLimitBytes)}</span>
          </div>
        )}
      </div>
    </div>
  )
}
