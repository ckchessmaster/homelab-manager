import { useEffect, useMemo, useState } from 'react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../components/ui/table'
import { RoleGate } from '../auth/RoleGate'
import { useIsMobile } from '../../hooks/useMediaQuery'
import {
  useCreateSuppressionRule,
  useDeleteSuppressionRule,
  useSuppressionRules,
  useUpdateSuppressionRule,
} from './useSecurityAudit'
import type {
  SecuritySuppressionRuleDto,
  SuppressionMatchType,
} from '../../api/security'
import { Ban, Pencil, Plus, RefreshCw, Trash2, X } from 'lucide-react'

export interface SuppressionRulesPanelProps {
  /** Optional: pre-fill the create form from an inspector shortcut. */
  initialMatchType?: SuppressionMatchType
  initialMatchValue?: string
  onConsumeInitialMatch?: () => void
}

interface RuleFormState {
  id: string | null
  matchType: SuppressionMatchType
  matchValue: string
  assetId: string
  reason: string
  expiresAt: string
  isActive: boolean
}

const EMPTY_FORM: RuleFormState = {
  id: null,
  matchType: 'cve',
  matchValue: '',
  assetId: '',
  reason: '',
  expiresAt: '',
  isActive: true,
}

function formatDate(iso?: string | null): string {
  if (!iso) return 'Never'
  try {
    return new Date(iso).toLocaleDateString()
  } catch {
    return iso
  }
}

function isExpired(rule: SecuritySuppressionRuleDto): boolean {
  return Boolean(rule.expiresAt && new Date(rule.expiresAt).getTime() < Date.now())
}

export function SuppressionRulesPanel({
  initialMatchType,
  initialMatchValue,
  onConsumeInitialMatch,
}: SuppressionRulesPanelProps) {
  const [includeInactive, setIncludeInactive] = useState(false)
  const rulesQuery = useSuppressionRules(includeInactive)
  const createMutation = useCreateSuppressionRule()
  const updateMutation = useUpdateSuppressionRule()
  const deleteMutation = useDeleteSuppressionRule()

  const [formOpen, setFormOpen] = useState(false)
  const [form, setForm] = useState<RuleFormState>(EMPTY_FORM)
  const [deleteCandidate, setDeleteCandidate] = useState<SecuritySuppressionRuleDto | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const isMobile = useIsMobile()

  // Pre-fill from the inspector shortcut.
  useEffect(() => {
    if (initialMatchType || initialMatchValue) {
      setForm({
        ...EMPTY_FORM,
        matchType: initialMatchType ?? 'cve',
        matchValue: initialMatchValue ?? '',
      })
      setFormOpen(true)
      onConsumeInitialMatch?.()
    }
  }, [initialMatchType, initialMatchValue, onConsumeInitialMatch])

  const sorted = useMemo(
    () => [...(rulesQuery.data ?? [])].sort((a, b) => (a.createdAt < b.createdAt ? 1 : -1)),
    [rulesQuery.data]
  )

  const openForm = (rule?: SecuritySuppressionRuleDto) => {
    if (rule) {
      setForm({
        id: rule.id,
        matchType: rule.matchType,
        matchValue: rule.matchValue,
        assetId: rule.assetId ?? '',
        reason: rule.reason,
        expiresAt: rule.expiresAt ? rule.expiresAt.slice(0, 10) : '',
        isActive: rule.isActive,
      })
    } else {
      setForm(EMPTY_FORM)
    }
    setFormOpen(true)
    setNotice(null)
  }

  const closeForm = () => {
    setFormOpen(false)
    setForm(EMPTY_FORM)
    setNotice(null)
  }

  const formValid =
    form.matchValue.trim().length > 0 && (form.id !== null || form.reason.trim().length > 0)

  const handleSave = () => {
    setNotice(null)
    const expiresIso = form.expiresAt ? new Date(form.expiresAt).toISOString() : undefined

    if (form.id) {
      // Edit mode: reason/expiry/active only (match fields are immutable).
      // clearExpiresAt tells the API to remove an existing expiry when the
      // operator blanks the date (expiresAt: null alone is indistinguishable
      // from an omitted property after JSON serialization).
      updateMutation.mutate(
        {
          id: form.id,
          payload: {
            reason: form.reason.trim() || undefined,
            expiresAt: expiresIso ?? null,
            clearExpiresAt: !expiresIso,
            isActive: form.isActive,
          },
        },
        {
          onSuccess: () => {
            setNotice('Suppression rule updated.')
            setTimeout(() => {
              setNotice(null)
              closeForm()
            }, 1500)
          },
          onError: (err) => setNotice(err instanceof Error ? err.message : 'Failed to update rule.'),
        }
      )
      return
    }

    createMutation.mutate(
      {
        matchType: form.matchType,
        matchValue: form.matchValue.trim(),
        assetId: form.assetId.trim() || null,
        reason: form.reason.trim(),
        expiresAt: expiresIso ?? null,
      },
      {
        onSuccess: (result) => {
          setNotice(
            `Rule created — ${result.suppressedFindings} matching open finding(s) suppressed.`
          )
          setTimeout(() => {
            setNotice(null)
            closeForm()
          }, 2000)
        },
        onError: (err) => setNotice(err instanceof Error ? err.message : 'Failed to create rule.'),
      }
    )
  }

  const handleToggleActive = (rule: SecuritySuppressionRuleDto) => {
    updateMutation.mutate({ id: rule.id, payload: { isActive: !rule.isActive } })
  }

  const pending =
    createMutation.isPending || updateMutation.isPending || deleteMutation.isPending

  return (
    <div className="space-y-3" data-testid="suppression-rules-panel">
      <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
        <div className="flex items-center gap-2">
          <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400 flex items-center gap-1.5">
            <Ban className="h-3.5 w-3.5 text-purple-400" />
            Suppression Rules
          </h3>
          <label className="flex items-center gap-1.5 text-[11px] text-zinc-500 cursor-pointer select-none">
            <input
              type="checkbox"
              checked={includeInactive}
              onChange={(e) => setIncludeInactive(e.target.checked)}
              className="accent-sky-500"
              data-testid="include-inactive-toggle"
            />
            Show inactive
          </label>
        </div>

        <div className="flex items-center gap-2">
          <Button
            variant="outline"
            size="sm"
            onClick={() => void rulesQuery.refetch()}
            className="h-8"
            title="Refresh rules"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${rulesQuery.isFetching ? 'animate-spin' : ''}`} />
          </Button>
          <RoleGate requiredRole="Operator" mode="disable">
            <Button
              variant="primary"
              size="sm"
              onClick={() => openForm()}
              className="gap-1.5 min-h-[44px] sm:min-h-0"
              data-testid="new-rule-button"
            >
              <Plus className="h-4 w-4" />
              New Rule
            </Button>
          </RoleGate>
        </div>
      </div>

      {notice && (
        <div className="p-3 bg-sky-950/60 border border-sky-800/80 rounded-xl text-xs text-sky-200 flex items-center justify-between gap-2">
          <span>{notice}</span>
          <button
            type="button"
            onClick={() => setNotice(null)}
            className="text-sky-400 hover:text-sky-200 p-1 rounded min-w-[32px] min-h-[32px] flex items-center justify-center"
            aria-label="Dismiss notice"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}

      {formOpen && (
        <div className="p-4 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-3" data-testid="rule-form">
          <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
            {form.id ? 'Edit suppression rule' : 'New suppression rule'}
          </h4>

          <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
            <div className="space-y-1">
              <span className="block text-[11px] text-zinc-500">Match type</span>
              <Select
                value={form.matchType}
                onChange={(e) => setForm((f) => ({ ...f, matchType: e.target.value as SuppressionMatchType }))}
                disabled={Boolean(form.id)}
                className="bg-zinc-950/80 border-zinc-800 text-xs h-9"
                aria-label="Match type"
                data-testid="form-match-type"
              >
                <option value="cve">CVE</option>
                <option value="advisory">Advisory</option>
                <option value="package">Package</option>
                <option value="fingerprint">Fingerprint</option>
              </Select>
            </div>

            <div className="space-y-1">
              <span className="block text-[11px] text-zinc-500">
                Match value {form.id && <span className="text-zinc-600">(immutable)</span>}
              </span>
              <Input
                value={form.matchValue}
                onChange={(e) => setForm((f) => ({ ...f, matchValue: e.target.value }))}
                disabled={Boolean(form.id)}
                placeholder="e.g. CVE-2026-82474"
                className="bg-zinc-950/80 border-zinc-800 text-xs font-mono text-zinc-100"
                aria-label="Match value"
                data-testid="form-match-value"
              />
            </div>

            <div className="space-y-1">
              <span className="block text-[11px] text-zinc-500">
                Asset scope {form.id && <span className="text-zinc-600">(immutable)</span>}
              </span>
              <Input
                value={form.assetId}
                onChange={(e) => setForm((f) => ({ ...f, assetId: e.target.value }))}
                disabled={Boolean(form.id)}
                placeholder="Empty = all assets"
                className="bg-zinc-950/80 border-zinc-800 text-xs font-mono text-zinc-100"
                aria-label="Asset scope"
                data-testid="form-asset-id"
              />
            </div>
          </div>

          <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div className="space-y-1">
              <span className="block text-[11px] text-zinc-500">
                Reason {!form.id && <span className="text-rose-400">*</span>}
              </span>
              <Input
                value={form.reason}
                onChange={(e) => setForm((f) => ({ ...f, reason: e.target.value }))}
                placeholder="Operator justification..."
                maxLength={500}
                className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100"
                aria-label="Reason"
                data-testid="form-reason"
              />
            </div>
            <div className="space-y-1">
              <span className="block text-[11px] text-zinc-500">Expires (optional)</span>
              <Input
                type="date"
                value={form.expiresAt}
                onChange={(e) => setForm((f) => ({ ...f, expiresAt: e.target.value }))}
                className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100"
                aria-label="Expires at"
                data-testid="form-expires"
              />
            </div>
          </div>

          {form.id && (
            <label className="flex items-center gap-2 text-xs text-zinc-300 cursor-pointer select-none">
              <input
                type="checkbox"
                checked={form.isActive}
                onChange={(e) => setForm((f) => ({ ...f, isActive: e.target.checked }))}
                className="accent-sky-500"
                data-testid="form-active"
              />
              Rule active
            </label>
          )}

          <div className="flex items-center gap-2">
            <Button
              variant="primary"
              size="sm"
              disabled={!formValid || pending}
              onClick={handleSave}
              className="min-h-[44px] sm:min-h-0"
              data-testid="form-save"
            >
              {form.id ? 'Save Changes' : 'Save Rule'}
            </Button>
            <Button variant="ghost" size="sm" onClick={closeForm} className="min-h-[44px] sm:min-h-0">
              Cancel
            </Button>
          </div>
        </div>
      )}

      {rulesQuery.isLoading ? (
        <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
          Loading suppression rules...
        </div>
      ) : rulesQuery.isError ? (
        <div className="p-6 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
          Failed to load suppression rules:{' '}
          {rulesQuery.error instanceof Error ? rulesQuery.error.message : 'network error'}
        </div>
      ) : sorted.length === 0 ? (
        <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
          No suppression rules defined. Rules auto-ignore matching open findings (e.g. unfixable distro
          advisories) and never hide CISA KEV findings while auto-resurface is enabled.
        </div>
      ) : isMobile ? (
        <div className="space-y-2.5 md:hidden">
          {sorted.map((rule) => (
            <div
              key={rule.id}
              className="p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 space-y-2 shadow-xs"
              data-testid="suppression-rule-card"
            >
              <div className="flex items-center justify-between gap-2">
                <span className="font-mono text-xs text-zinc-100 truncate">{rule.matchValue}</span>
                <Badge
                  variant={rule.isActive && !isExpired(rule) ? 'success' : 'default'}
                  className="text-[10px] px-1.5 py-0 shrink-0"
                >
                  {isExpired(rule) ? 'Expired' : rule.isActive ? 'Active' : 'Paused'}
                </Badge>
              </div>
              <p className="text-[11px] text-zinc-400">{rule.reason}</p>
              <div className="flex items-center justify-between text-[10px] text-zinc-500">
                <span className="uppercase">
                  {rule.matchType}
                  {rule.assetId ? ` · ${rule.assetId}` : ' · fleet-wide'}
                </span>
                <span>expires {formatDate(rule.expiresAt)}</span>
              </div>
              <RoleGate requiredRole="Operator" mode="hide">
                <div className="flex items-center gap-2 pt-1">
                  <Button variant="outline" size="sm" className="min-h-[44px] gap-1.5" onClick={() => openForm(rule)}>
                    <Pencil className="h-3 w-3" /> Edit
                  </Button>
                  <Button variant="outline" size="sm" className="min-h-[44px]" onClick={() => handleToggleActive(rule)}>
                    {rule.isActive ? 'Pause' : 'Resume'}
                  </Button>
                  <Button
                    variant="outline"
                    size="sm"
                    className="min-h-[44px] gap-1.5 text-rose-300 border-rose-800/60"
                    onClick={() => setDeleteCandidate(rule)}
                    aria-label={`Delete rule ${rule.matchValue}`}
                  >
                    <Trash2 className="h-3 w-3" />
                  </Button>
                </div>
              </RoleGate>
            </div>
          ))}
        </div>
      ) : (
        <div className="hidden md:block rounded-xl border border-zinc-800 bg-zinc-900/40 overflow-x-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead className="w-24">Type</TableHead>
                <TableHead>Match Value</TableHead>
                <TableHead>Scope</TableHead>
                <TableHead>Reason</TableHead>
                <TableHead className="w-28">Expires</TableHead>
                <TableHead className="w-24">Status</TableHead>
                <TableHead className="w-40 text-right">Actions</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {sorted.map((rule) => (
                <TableRow key={rule.id} data-testid="suppression-rule-row">
                  <TableCell className="text-xs uppercase text-zinc-400">{rule.matchType}</TableCell>
                  <TableCell
                    className="font-mono text-xs text-zinc-100 max-w-[220px] truncate"
                    title={rule.matchValue}
                  >
                    {rule.matchValue}
                  </TableCell>
                  <TableCell
                    className="text-xs text-zinc-400 font-mono max-w-[160px] truncate"
                    title={rule.assetId ?? undefined}
                  >
                    {rule.assetId ?? 'Fleet-wide'}
                  </TableCell>
                  <TableCell className="text-xs text-zinc-300 max-w-[280px] truncate" title={rule.reason}>
                    {rule.reason}
                  </TableCell>
                  <TableCell className="text-xs text-zinc-400 whitespace-nowrap">
                    {formatDate(rule.expiresAt)}
                  </TableCell>
                  <TableCell>
                    <Badge
                      variant={rule.isActive && !isExpired(rule) ? 'success' : 'default'}
                      className="text-[10px] px-1.5 py-0"
                    >
                      {isExpired(rule) ? 'Expired' : rule.isActive ? 'Active' : 'Paused'}
                    </Badge>
                  </TableCell>
                  <TableCell className="text-right">
                    <RoleGate requiredRole="Operator" mode="hide">
                      <div className="flex items-center justify-end gap-1.5">
                        <Button
                          variant="ghost"
                          size="sm"
                          className="h-8 min-w-[32px]"
                          onClick={() => openForm(rule)}
                          title="Edit rule"
                          aria-label={`Edit rule ${rule.matchValue}`}
                        >
                          <Pencil className="h-3.5 w-3.5" />
                        </Button>
                        <Button
                          variant="ghost"
                          size="sm"
                          className="h-8"
                          onClick={() => handleToggleActive(rule)}
                          title={rule.isActive ? 'Pause rule' : 'Resume rule'}
                          aria-label={`${rule.isActive ? 'Pause' : 'Resume'} rule ${rule.matchValue}`}
                        >
                          {rule.isActive ? 'Pause' : 'Resume'}
                        </Button>
                        <Button
                          variant="ghost"
                          size="sm"
                          className="h-8 min-w-[32px] text-rose-400 hover:text-rose-300"
                          onClick={() => setDeleteCandidate(rule)}
                          title="Delete rule"
                          aria-label={`Delete rule ${rule.matchValue}`}
                        >
                          <Trash2 className="h-3.5 w-3.5" />
                        </Button>
                      </div>
                    </RoleGate>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
      )}

      {/* Delete confirmation */}
      {deleteCandidate && (
        <div
          className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-4"
          data-testid="delete-rule-dialog"
          role="dialog"
          aria-label="Delete suppression rule confirmation"
        >
          <div className="w-full max-w-md p-5 bg-zinc-900 border border-zinc-800 rounded-xl space-y-3 shadow-xl">
            <h4 className="text-sm font-semibold text-zinc-100">Delete suppression rule?</h4>
            <p className="text-xs text-zinc-400">
              Rule <span className="font-mono text-zinc-200">{deleteCandidate.matchValue}</span> (
              {deleteCandidate.matchType}) will be deleted. Findings previously suppressed solely by
              this rule will reopen.
            </p>
            <div className="flex items-center justify-end gap-2">
              <Button
                variant="ghost"
                size="sm"
                onClick={() => setDeleteCandidate(null)}
                className="min-h-[44px] sm:min-h-0"
              >
                Cancel
              </Button>
              <Button
                variant="destructive"
                size="sm"
                disabled={pending}
                onClick={() => {
                  deleteMutation.mutate(deleteCandidate.id, {
                    onSuccess: () => setDeleteCandidate(null),
                  })
                }}
                className="min-h-[44px] sm:min-h-0"
                data-testid="confirm-delete-rule"
              >
                Delete Rule
              </Button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}