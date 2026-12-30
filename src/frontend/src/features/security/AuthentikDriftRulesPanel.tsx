import { useState } from 'react'
import { Ban, Plus, RefreshCw, ShieldAlert, Trash2, X } from 'lucide-react'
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
  AUTHENTIK_RULE_TYPES,
  type AuthentikDriftRuleDto,
  type AuthentikRuleType,
} from '../../api/authentik'
import { useAuthentikDriftRules, useCreateAuthentikDriftRule, useDeleteAuthentikDriftRule } from './useAuthentik'

interface RuleFormState {
  ruleType: AuthentikRuleType
  matchPattern: string
  reason: string
}

const EMPTY_FORM: RuleFormState = {
  ruleType: 'public_allowlist',
  matchPattern: '',
  reason: '',
}

function formatDateTime(iso?: string | null): string {
  if (!iso) return '—'
  try {
    return new Date(iso).toLocaleString()
  } catch {
    return iso
  }
}

const RULE_TYPE_BADGE_VARIANT: Record<string, 'info' | 'purple' | 'destructive' | 'default'> = {
  public_allowlist: 'info',
  external_app: 'purple',
  protected_app: 'destructive',
}

function ruleTypeLabel(ruleType: string): string {
  return AUTHENTIK_RULE_TYPES.find((t) => t.value === ruleType)?.label ?? ruleType
}

/**
 * Drift correlation rules for the Authentik identity adapter: allowlists and
 * exceptions that suppress drift findings. Mirrors the SuppressionRulesPanel
 * create/delete flow, with an extra confirmation guard for protected_app rules
 * (the backend returns 409 unless confirmRemoveProtected=true).
 */
export function AuthentikDriftRulesPanel() {
  const rulesQuery = useAuthentikDriftRules()
  const createMutation = useCreateAuthentikDriftRule()
  const deleteMutation = useDeleteAuthentikDriftRule()

  const [formOpen, setFormOpen] = useState(false)
  const [form, setForm] = useState<RuleFormState>(EMPTY_FORM)
  const [deleteCandidate, setDeleteCandidate] = useState<AuthentikDriftRuleDto | null>(null)
  const [confirmProtectedChecked, setConfirmProtectedChecked] = useState(false)
  const [notice, setNotice] = useState<{ kind: 'info' | 'error'; text: string } | null>(null)
  const isMobile = useIsMobile()

  const rules = rulesQuery.data ?? []
  const pending = createMutation.isPending || deleteMutation.isPending

  const formValid = form.matchPattern.trim().length > 0

  const openDeleteDialog = (rule: AuthentikDriftRuleDto) => {
    setDeleteCandidate(rule)
    setConfirmProtectedChecked(false)
  }

  const handleCreate = () => {
    if (!formValid) return
    setNotice(null)
    createMutation.mutate(
      {
        ruleType: form.ruleType,
        // Server lowercases + trims; send trimmed values so the UI never shows
        // whitespace-padded echoes of what was submitted.
        matchPattern: form.matchPattern.trim(),
        reason: form.reason.trim() || undefined,
      },
      {
        onSuccess: () => {
          setNotice({ kind: 'info', text: 'Drift rule created.' })
          setForm(EMPTY_FORM)
          setFormOpen(false)
        },
        onError: (err) =>
          setNotice({
            kind: 'error',
            text: err instanceof Error ? err.message : 'Failed to create drift rule.',
          }),
      }
    )
  }

  const handleDelete = () => {
    if (!deleteCandidate) return
    const isProtected = deleteCandidate.ruleType === 'protected_app'
    if (isProtected && !confirmProtectedChecked) return

    setNotice(null)
    deleteMutation.mutate(
      { id: deleteCandidate.id, confirmRemoveProtected: isProtected },
      {
        onSuccess: () => {
          setDeleteCandidate(null)
          setNotice({ kind: 'info', text: 'Drift rule deleted.' })
        },
        onError: (err) =>
          setNotice({
            kind: 'error',
            text: err instanceof Error ? err.message : 'Failed to delete drift rule.',
          }),
      }
    )
  }

  return (
    <div className="space-y-3" data-testid="authentik-drift-rules-panel">
      <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
        <h3 className="text-xs font-semibold uppercase tracking-wider text-zinc-400 flex items-center gap-1.5">
          <Ban className="h-3.5 w-3.5 text-purple-400" />
          Drift Rules
          <span className="text-zinc-600 font-normal normal-case">
            allowlists &amp; exceptions that suppress Authentik drift findings
          </span>
        </h3>

        <div className="flex items-center gap-2">
          <Button
            variant="outline"
            size="sm"
            onClick={() => void rulesQuery.refetch()}
            className="h-8 min-w-[32px]"
            title="Refresh rules"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${rulesQuery.isFetching ? 'animate-spin' : ''}`} />
          </Button>
          {/* POST /rules is Admin-only server-side. */}
          <RoleGate requiredRole="Admin" mode="disable">
            <Button
              variant="primary"
              size="sm"
              onClick={() => {
                setForm(EMPTY_FORM)
                setFormOpen((v) => !v)
                setNotice(null)
              }}
              className="gap-1.5 min-h-[44px] sm:min-h-0"
              data-testid="authentik-new-rule-button"
            >
              <Plus className="h-4 w-4" />
              New Rule
            </Button>
          </RoleGate>
        </div>
      </div>

      {notice && (
        <div
          className={`p-3 border rounded-xl text-xs flex items-center justify-between gap-2 ${
            notice.kind === 'info'
              ? 'bg-sky-950/60 border-sky-800/80 text-sky-200'
              : 'bg-rose-950/40 border-rose-800/60 text-rose-300'
          }`}
          data-testid="authentik-rules-notice"
          role={notice.kind === 'error' ? 'alert' : 'status'}
        >
          <span>{notice.text}</span>
          <button
            type="button"
            onClick={() => setNotice(null)}
            className="p-1 rounded min-w-[32px] min-h-[32px] flex items-center justify-center opacity-80 hover:opacity-100 cursor-pointer"
            aria-label="Dismiss notice"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}

      {formOpen && (
        <RoleGate requiredRole="Admin" mode="hide">
          <div
            className="p-4 bg-zinc-950/60 border border-zinc-800 rounded-xl space-y-3"
            data-testid="authentik-rule-form"
          >
            <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
              New drift rule
            </h4>

            <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
              <div className="space-y-1">
                <span className="block text-[11px] text-zinc-500">Rule type</span>
                <Select
                  value={form.ruleType}
                  onChange={(e) =>
                    setForm((f) => ({ ...f, ruleType: e.target.value as AuthentikRuleType }))
                  }
                  className="bg-zinc-950/80 border-zinc-800 text-xs h-9"
                  aria-label="Rule type"
                  data-testid="authentik-rule-type"
                >
                  {AUTHENTIK_RULE_TYPES.map((t) => (
                    <option key={t.value} value={t.value}>
                      {t.label}
                    </option>
                  ))}
                </Select>
              </div>

              <div className="space-y-1">
                <span className="block text-[11px] text-zinc-500">
                  Match pattern <span className="text-rose-400">*</span>
                </span>
                <Input
                  value={form.matchPattern}
                  onChange={(e) => setForm((f) => ({ ...f, matchPattern: e.target.value }))}
                  placeholder="e.g. grafana or app.example.com"
                  className="bg-zinc-950/80 border-zinc-800 text-xs font-mono text-zinc-100"
                  aria-label="Match pattern"
                  data-testid="authentik-rule-match-pattern"
                />
              </div>

              <div className="space-y-1">
                <span className="block text-[11px] text-zinc-500">Reason (optional)</span>
                <Input
                  value={form.reason}
                  onChange={(e) => setForm((f) => ({ ...f, reason: e.target.value }))}
                  placeholder="Operator justification..."
                  maxLength={500}
                  className="bg-zinc-950/80 border-zinc-800 text-xs text-zinc-100"
                  aria-label="Reason"
                  data-testid="authentik-rule-reason"
                />
              </div>
            </div>

            <div className="flex items-center gap-2">
              <Button
                variant="primary"
                size="sm"
                disabled={!formValid || pending}
                onClick={handleCreate}
                className="min-h-[44px] sm:min-h-0"
                data-testid="authentik-rule-save"
              >
                {createMutation.isPending ? 'Creating...' : 'Save Rule'}
              </Button>
              <Button
                variant="ghost"
                size="sm"
                onClick={() => {
                  setFormOpen(false)
                  setForm(EMPTY_FORM)
                }}
                className="min-h-[44px] sm:min-h-0"
              >
                Cancel
              </Button>
            </div>
          </div>
        </RoleGate>
      )}

      {rulesQuery.isLoading ? (
        <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-zinc-800 rounded-xl">
          Loading drift rules...
        </div>
      ) : rulesQuery.isError ? (
        <div className="p-6 text-center text-xs text-rose-300 bg-rose-950/20 border border-rose-800/60 rounded-xl">
          Failed to load drift rules:{' '}
          {rulesQuery.error instanceof Error ? rulesQuery.error.message : 'network error'}
        </div>
      ) : rules.length === 0 ? (
        <div className="p-6 text-center text-xs text-zinc-500 bg-zinc-900/30 border border-dashed border-zinc-800 rounded-xl">
          No drift rules defined. Add allowlist patterns (slugs, hostnames) so expected
          Authentik configuration differences are not reported as drift.
        </div>
      ) : isMobile ? (
        <div className="space-y-2.5 md:hidden">
          {rules.map((rule) => (
            <div
              key={rule.id}
              className="p-3.5 rounded-xl border bg-zinc-900/60 border-zinc-800/80 space-y-2 shadow-xs"
              data-testid="authentik-drift-rule-card"
            >
              <div className="flex items-center justify-between gap-2">
                <span className="font-mono text-xs text-zinc-100 truncate" title={rule.matchPattern}>
                  {rule.matchPattern}
                </span>
                <Badge
                  variant={RULE_TYPE_BADGE_VARIANT[rule.ruleType] ?? 'default'}
                  className="text-[10px] px-1.5 py-0 shrink-0"
                >
                  {ruleTypeLabel(rule.ruleType)}
                </Badge>
              </div>
              {rule.reason && <p className="text-[11px] text-zinc-400">{rule.reason}</p>}
              <div className="flex items-center justify-between text-[10px] text-zinc-500">
                <span className="truncate">{rule.createdBy ?? 'unknown'}</span>
                <span className="shrink-0">{formatDateTime(rule.createdAt)}</span>
              </div>
              {/* DELETE /rules/{id} is Admin-only server-side. */}
              <RoleGate requiredRole="Admin" mode="hide">
                <Button
                  variant="outline"
                  size="sm"
                  className="min-h-[44px] w-full gap-1.5 text-rose-300 border-rose-800/60"
                  onClick={() => openDeleteDialog(rule)}
                  aria-label={`Delete rule ${rule.matchPattern}`}
                  data-testid={`authentik-delete-rule-${rule.id}`}
                >
                  <Trash2 className="h-3 w-3" />
                  Delete
                </Button>
              </RoleGate>
            </div>
          ))}
        </div>
      ) : (
        <div className="hidden md:block rounded-xl border border-zinc-800 bg-zinc-900/40 overflow-x-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead className="w-36">Rule Type</TableHead>
                <TableHead>Match Pattern</TableHead>
                <TableHead>Reason</TableHead>
                <TableHead className="w-32">Created By</TableHead>
                <TableHead className="w-40">Created</TableHead>
                <TableHead className="w-20 text-right">Actions</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {rules.map((rule) => (
                <TableRow key={rule.id} data-testid="authentik-drift-rule-row">
                  <TableCell>
                    <Badge
                      variant={RULE_TYPE_BADGE_VARIANT[rule.ruleType] ?? 'default'}
                      className="text-[10px] px-1.5 py-0"
                    >
                      {ruleTypeLabel(rule.ruleType)}
                    </Badge>
                  </TableCell>
                  <TableCell
                    className="font-mono text-xs text-zinc-100 max-w-[240px] truncate"
                    title={rule.matchPattern}
                  >
                    {rule.matchPattern}
                  </TableCell>
                  <TableCell
                    className="text-xs text-zinc-300 max-w-[280px] truncate"
                    title={rule.reason ?? undefined}
                  >
                    {rule.reason || '—'}
                  </TableCell>
                  <TableCell className="text-xs text-zinc-400">{rule.createdBy ?? '—'}</TableCell>
                  <TableCell className="text-xs text-zinc-400 whitespace-nowrap">
                    {formatDateTime(rule.createdAt)}
                  </TableCell>
                  <TableCell className="text-right">
                    {/* DELETE /rules/{id} is Admin-only server-side. */}
                    <RoleGate requiredRole="Admin" mode="hide">
                      <Button
                        variant="ghost"
                        size="sm"
                        className="h-8 min-w-[32px] text-rose-400 hover:text-rose-300"
                        onClick={() => openDeleteDialog(rule)}
                        title="Delete rule"
                        aria-label={`Delete rule ${rule.matchPattern}`}
                        data-testid={`authentik-delete-rule-${rule.id}`}
                      >
                        <Trash2 className="h-3.5 w-3.5" />
                      </Button>
                    </RoleGate>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
      )}

      {/* Delete confirmation (protected_app rules require explicit acknowledgement) */}
      {deleteCandidate && (
        <div
          className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-4"
          data-testid="authentik-delete-rule-dialog"
          role="dialog"
          aria-label="Delete Authentik drift rule confirmation"
        >
          <div className="w-full max-w-md p-5 bg-zinc-900 border border-zinc-800 rounded-xl space-y-3 shadow-xl">
            <h4 className="text-sm font-semibold text-zinc-100">Delete drift rule?</h4>
            <p className="text-xs text-zinc-400">
              Rule <span className="font-mono text-zinc-200">{deleteCandidate.matchPattern}</span> (
              {ruleTypeLabel(deleteCandidate.ruleType)}) will be deleted. Matching drift findings
              will resurface on the next sync.
            </p>

            {deleteCandidate.ruleType === 'protected_app' && (
              <div
                className="p-3 rounded-lg bg-rose-950/40 border border-rose-800/60 text-xs text-rose-300 space-y-2"
                data-testid="authentik-protected-rule-warning"
              >
                <div className="flex items-start gap-2">
                  <ShieldAlert className="h-4 w-4 shrink-0 mt-0.5" />
                  <span>
                    This is a <strong>protected_app</strong> rule. Deleting it weakens
                    self-lockout protection for the matched application.
                  </span>
                </div>
                <label className="flex items-center gap-2 text-rose-200 cursor-pointer select-none min-h-[44px]">
                  <input
                    type="checkbox"
                    checked={confirmProtectedChecked}
                    onChange={(e) => setConfirmProtectedChecked(e.target.checked)}
                    className="accent-rose-500 h-4 w-4"
                    data-testid="authentik-confirm-protected-rule"
                  />
                  I understand the risk and want to delete this rule
                </label>
              </div>
            )}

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
                disabled={pending || (deleteCandidate.ruleType === 'protected_app' && !confirmProtectedChecked)}
                onClick={handleDelete}
                className="min-h-[44px] sm:min-h-0"
                data-testid="authentik-confirm-delete-rule"
              >
                {deleteMutation.isPending ? 'Deleting...' : 'Delete Rule'}
              </Button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}