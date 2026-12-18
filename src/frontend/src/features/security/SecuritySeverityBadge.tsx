import { cn } from '../../lib/utils'
import type { SecurityAssetSummaryDto, SecuritySeverity } from '../../api/security'

/**
 * Semantic severity badge for the Security Audit Engine.
 * Colors follow the design system semantic scale (rose = critical,
 * amber/orange = high, yellow = medium, sky = low, zinc = unknown).
 */

const SEVERITY_STYLES: Record<SecuritySeverity, string> = {
  Critical: 'bg-rose-950/60 text-rose-300 border-rose-800/60',
  High: 'bg-orange-950/60 text-orange-300 border-orange-800/60',
  Medium: 'bg-yellow-950/60 text-yellow-300 border-yellow-800/60',
  Low: 'bg-sky-950/60 text-sky-300 border-sky-800/60',
  Unknown: 'bg-zinc-800/80 text-zinc-300 border-zinc-700/60',
}

const SEVERITY_ABBREVIATIONS: Record<SecuritySeverity, string> = {
  Critical: 'C',
  High: 'H',
  Medium: 'M',
  Low: 'L',
  Unknown: '?',
}

export interface SecuritySeverityBadgeProps {
  severity: SecuritySeverity
  /**
   * 'inline' renders a compact abbreviation-prefixed chip for table rows and
   * dense lists; 'standalone' renders the full label for detail views.
   */
  size?: 'inline' | 'standalone'
  /** Optional numeric suffix (e.g. count of findings at this severity). */
  count?: number
  className?: string
  title?: string
}

export function SecuritySeverityBadge({
  severity,
  size = 'standalone',
  count,
  className,
  title,
}: SecuritySeverityBadgeProps) {
  const isInline = size === 'inline'

  return (
    <span
      className={cn(
        'inline-flex items-center gap-1 rounded-full border font-medium tracking-wide whitespace-nowrap',
        isInline
          ? 'px-1.5 py-0 text-[10px] h-4.5'
          : 'px-2.5 py-0.5 text-xs',
        SEVERITY_STYLES[severity] || SEVERITY_STYLES.Unknown,
        className
      )}
      title={title || `${severity} severity`}
      aria-label={`${severity} severity${count !== undefined ? `, count ${count}` : ''}`}
      data-severity={severity}
    >
      {isInline && (
        <span aria-hidden="true" className="font-mono font-bold">
          {SEVERITY_ABBREVIATIONS[severity]}
        </span>
      )}
      <span>{severity}</span>
      {count !== undefined && (
        <span className="font-mono font-bold" aria-hidden="true">
          {count}
        </span>
      )}
    </span>
  )
}

export interface AssetSecurityBadgesProps {
  summary: SecurityAssetSummaryDto | undefined
  className?: string
}

/**
 * Compact inline Critical/High (and Medium) count badges rendered next to
 * asset rows in Hosts / Workloads / Helm views. Renders nothing when the
 * asset has no open findings or the summaries are still loading.
 */
export function AssetSecurityBadges({ summary, className }: AssetSecurityBadgesProps) {
  if (!summary || summary.totalOpen <= 0) return null

  return (
    <span
      className={cn('inline-flex items-center gap-1 flex-wrap', className)}
      title={`${summary.totalOpen} open security finding${summary.totalOpen === 1 ? '' : 's'} on ${summary.assetName}`}
      data-testid="asset-security-badges"
    >
      {summary.criticalCount > 0 && (
        <span
          className="inline-flex items-center gap-0.5 px-1.5 py-0 rounded-full text-[10px] font-bold font-mono bg-rose-950/70 text-rose-300 border border-rose-800/60"
          aria-label={`${summary.criticalCount} critical security findings`}
        >
          <span aria-hidden="true">C</span>
          {summary.criticalCount}
        </span>
      )}
      {summary.highCount > 0 && (
        <span
          className="inline-flex items-center gap-0.5 px-1.5 py-0 rounded-full text-[10px] font-bold font-mono bg-orange-950/70 text-orange-300 border border-orange-800/60"
          aria-label={`${summary.highCount} high security findings`}
        >
          <span aria-hidden="true">H</span>
          {summary.highCount}
        </span>
      )}
      {summary.criticalCount === 0 && summary.highCount === 0 && (
        <span
          className="inline-flex items-center gap-0.5 px-1.5 py-0 rounded-full text-[10px] font-bold font-mono bg-yellow-950/70 text-yellow-300 border border-yellow-800/60"
          aria-label={`${summary.totalOpen} open security findings`}
        >
          <span aria-hidden="true">S</span>
          {summary.totalOpen}
        </span>
      )}
    </span>
  )
}