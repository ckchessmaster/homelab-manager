import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AuthContext } from '../auth/AuthContext'
import type { AuthState } from '../auth/AuthTypes'
import { RemediationsPanel } from './RemediationsPanel'
import * as remediationsApi from '../../api/remediations'
import { ApiError } from '../../api/client'
import type {
  ScriptRunDetailDto,
  ScriptRunSummaryDto,
  PagedScriptRunsDto,
  StageScriptRunResponse,
} from '../../api/remediations'

vi.mock('../../api/remediations', async () => {
  const actual = await vi.importActual<typeof import('../../api/remediations')>('../../api/remediations')
  return {
    ...actual,
    fetchScriptRuns: vi.fn(),
    fetchScriptRun: vi.fn(),
    stageScriptRun: vi.fn(),
    approveScriptRun: vi.fn(),
    cancelScriptRun: vi.fn(),
    retryFailedScriptHosts: vi.fn(),
    fetchScriptHostFullLog: vi.fn(),
    downloadScriptHostFullLog: vi.fn(),
  }
})

const fetchScriptRuns = vi.mocked(remediationsApi.fetchScriptRuns)
const fetchScriptRun = vi.mocked(remediationsApi.fetchScriptRun)
const stageScriptRun = vi.mocked(remediationsApi.stageScriptRun)
const approveScriptRun = vi.mocked(remediationsApi.approveScriptRun)
const cancelScriptRun = vi.mocked(remediationsApi.cancelScriptRun)
const retryFailedScriptHosts = vi.mocked(remediationsApi.retryFailedScriptHosts)
const fetchScriptHostFullLog = vi.mocked(remediationsApi.fetchScriptHostFullLog)
const downloadScriptHostFullLog = vi.mocked(remediationsApi.downloadScriptHostFullLog)

// ---------------------------------------------------------------------------
// Fixtures
// ---------------------------------------------------------------------------

const RUN_ID = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
const RUN_SHA = 'b'.repeat(64)

function makeSummary(overrides: Partial<ScriptRunSummaryDto> = {}): ScriptRunSummaryDto {
  return {
    id: RUN_ID,
    title: 'Patch openssl on Linux fleet',
    description: null,
    osType: 'linux',
    shell: 'sh',
    scriptSha256: RUN_SHA,
    runElevated: false,
    status: 'PendingApproval',
    totalHosts: 3,
    succeededHosts: 0,
    failedHosts: 0,
    pendingHosts: 3,
    runningHosts: 0,
    offlineHosts: 0,
    authFailedHosts: 0,
    timedOutHosts: 0,
    cancelledHosts: 0,
    timeoutSeconds: 300,
    maxConcurrency: 1,
    canaryFirst: true,
    canaryHostId: null,
    stopOnFailureThreshold: 1,
    triggerPostScan: false,
    parentRunId: null,
    createdBy: 'AI Agent via MCP',
    approvedBy: null,
    approvedAt: null,
    cancelledBy: null,
    cancelledAt: null,
    cancelReason: null,
    linkedFindingIds: [],
    linkedCveIds: ['CVE-2026-0001'],
    createdAt: new Date().toISOString(),
    startedAt: null,
    completedAt: null,
    ...overrides,
  }
}

function makeDetail(overrides: {
  run?: Partial<ScriptRunSummaryDto>
  hosts?: ScriptRunDetailDto['hosts']
} = {}): ScriptRunDetailDto {
  return {
    run: makeSummary(overrides.run ?? {}),
    scriptBody: 'echo remediation-start\napt-get install -y openssl\n',
    hosts: overrides.hosts ?? [
      {
        id: 'hostrow-1',
        hostId: '11111111-1111-1111-1111-111111111111',
        hostnameSnapshot: 'linux-01',
        osTypeSnapshot: 'linux',
        isCanary: true,
        executionOrder: 0,
        status: 'Pending',
        exitCode: null,
        durationMs: null,
        agentJobId: 'job-1',
        stdout: null,
        stderr: null,
        stdoutTruncated: false,
        stderrTruncated: false,
        stdoutTotalBytes: 0,
        stderrTotalBytes: 0,
        logArchiveStatus: 'Pending',
        logArchiveProvider: null,
        stdoutArchiveKey: null,
        stderrArchiveKey: null,
        stdoutArchiveSha256: null,
        stderrArchiveSha256: null,
        stdoutArchiveBytes: 0,
        stderrArchiveBytes: 0,
        logArchiveError: null,
        postScanTriggered: false,
        postScanRunId: null,
        errorMessage: null,
        lastHeartbeatAt: null,
        startedAt: null,
        completedAt: null,
      },
    ],
  }
}

function makePaged(items: ScriptRunSummaryDto[], pendingApprovalCount = items.length): PagedScriptRunsDto {
  return { items, totalCount: items.length, page: 1, pageSize: 25, pendingApprovalCount }
}

function createMockAuth(roles: AuthState['roles'] = ['Admin']): AuthState {
  return {
    authMode: 'oidc',
    isAuthenticated: true,
    isLoading: false,
    isBypass: true,
    user: {
      id: 'user-1',
      name: 'Test User',
      email: 'user@example.com',
      roles,
    },
    token: 'jwt-token',
    roles,
    activeRole: roles[0] ?? 'Viewer',
    login: vi.fn(),
    logout: vi.fn(),
    hasRole: (role) => roles.includes(role) || roles.includes('Admin'),
    isAdmin: roles.includes('Admin'),
    isOperator: roles.includes('Admin') || roles.includes('Operator'),
    isViewer: true,
  }
}

function renderPanel(
  roles: AuthState['roles'] = ['Admin'],
  props: { initialRunId?: string | null; onInitialRunHandled?: () => void } = {}
) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthContext.Provider value={createMockAuth(roles)}>
        <RemediationsPanel {...props} />
      </AuthContext.Provider>
    </QueryClientProvider>
  )
}

beforeEach(() => {
  vi.clearAllMocks()
  fetchScriptRuns.mockResolvedValue(makePaged([makeSummary()]))
  fetchScriptRun.mockResolvedValue(makeDetail())
})

// ---------------------------------------------------------------------------
// Queue rendering
// ---------------------------------------------------------------------------

describe('RemediationsPanel queue', () => {
  it('renders staged runs with status, MCP badge, and host counts', async () => {
    renderPanel()

    expect(await screen.findByTestId('remediations-panel')).toBeInTheDocument()
    const row = await screen.findByTestId(`remediation-row-${RUN_ID}`)
    expect(within(row).getByText('Patch openssl on Linux fleet')).toBeInTheDocument()
    expect(within(row).getByText('PendingApproval')).toBeInTheDocument()
    expect(within(row).getByText('MCP')).toBeInTheDocument()
    expect(within(row).getByTestId(`host-counts-${RUN_ID}`)).toHaveTextContent('0/3 ok')
  })

  it('shows the pending-approval metric', async () => {
    renderPanel()
    // Wait for the list query to resolve so the metric reflects real data.
    await screen.findByTestId(`remediation-row-${RUN_ID}`)
    expect(screen.getByText(/Pending Approval/)).toBeInTheDocument()
    expect(screen.getByText('Needs review')).toBeInTheDocument()
  })

  it('filters the queue by status', async () => {
    fetchScriptRuns.mockResolvedValue(makePaged([makeSummary()], 0))

    renderPanel()
    await screen.findByTestId(`remediation-row-${RUN_ID}`)

    fireEvent.change(screen.getByTestId('remediation-status-filter'), {
      target: { value: 'Completed' },
    })

    await waitFor(() => {
      expect(fetchScriptRuns).toHaveBeenCalledWith(
        expect.objectContaining({ status: 'Completed' }),
        expect.anything()
      )
    })
  })

  it('surfaces list load errors visibly', async () => {
    fetchScriptRuns.mockRejectedValue(new ApiError('boom', 500))

    renderPanel()
    const banner = await screen.findByTestId('remediations-list-error')
    expect(banner).toHaveTextContent('Server error (500)')
  })
})

// ---------------------------------------------------------------------------
// Detail sheet
// ---------------------------------------------------------------------------

describe('RemediationsPanel detail sheet', () => {
  it('opens the detail with the immutable script body and full digest', async () => {
    renderPanel()
    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))

    expect(await screen.findByTestId('detail-script-body')).toHaveTextContent('apt-get install -y openssl')
    expect(screen.getByTestId('detail-sha-full')).toHaveTextContent(RUN_SHA)
    expect(screen.getByTestId('detail-title')).toHaveTextContent('Patch openssl on Linux fleet')
  })

  it('surfaces the load error banner instead of "Run not found" when the detail fetch fails', async () => {
    // Review blocker #1: the error banner used to live inside the truthy
    // `detail && run` branch, so a 403/500/network failure on first load fell
    // through to the misleading "Run not found." placeholder.
    fetchScriptRun.mockRejectedValue(new ApiError('forbidden', 403))

    renderPanel()
    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))

    const banner = await screen.findByTestId('detail-load-error')
    expect(banner).toHaveTextContent('Forbidden (403)')
    expect(screen.queryByText('Run not found.')).not.toBeInTheDocument()
  })

  it('auto-opens the deep-linked run exactly once', async () => {
    const onHandled = vi.fn()
    renderPanel(['Admin'], { initialRunId: RUN_ID, onInitialRunHandled: onHandled })

    expect(await screen.findByTestId('detail-script-body')).toBeInTheDocument()
    await waitFor(() => expect(onHandled).toHaveBeenCalledTimes(1))
  })

  it('renders per-host rows with preview tabs, truncation banner, and archive download', async () => {
    const detail = makeDetail({
      run: { status: 'CompletedWithErrors', succeededHosts: 1, failedHosts: 1, pendingHosts: 0 },
      hosts: [
        {
          ...makeDetail().hosts[0],
          status: 'Succeeded',
          exitCode: 0,
          durationMs: 4200,
          stdout: 'remediation output line\n',
          stdoutTruncated: true,
          stdoutTotalBytes: 1_048_576,
          logArchiveStatus: 'Uploaded',
          logArchiveProvider: 'S3',
          stdoutArchiveKey: `${RUN_ID}/11111111-1111-1111-1111-111111111111/stdout.log.gz`,
        },
      ],
    })
    fetchScriptRun.mockResolvedValue(detail)

    renderPanel()
    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))

    // Expand the host row.
    fireEvent.click(await screen.findByTestId('host-row-11111111-1111-1111-1111-111111111111'))

    expect(screen.getByTestId('host-preview-11111111-1111-1111-1111-111111111111-stdout')).toHaveTextContent('remediation output line')
    expect(screen.getByTestId('truncation-banner')).toHaveTextContent('1.0 MiB total')
    expect(screen.getByTestId('view-full-log-11111111-1111-1111-1111-111111111111')).toBeInTheDocument()
    expect(screen.getByTestId('download-log-11111111-1111-1111-1111-111111111111')).toBeInTheDocument()

    // stderr tab switch.
    fireEvent.click(screen.getByRole('tab', { name: 'stderr' }))
    expect(screen.getByTestId('host-preview-11111111-1111-1111-1111-111111111111-stderr')).toBeInTheDocument()
  })

  it('fetches the full log through the authenticated client and downloads the archive', async () => {
    const detail = makeDetail({
      run: { status: 'Completed', succeededHosts: 1, failedHosts: 0, pendingHosts: 0 },
      hosts: [
        {
          ...makeDetail().hosts[0],
          status: 'Succeeded',
          exitCode: 0,
          logArchiveStatus: 'Uploaded',
          logArchiveProvider: 'S3',
          stdoutArchiveKey: `${RUN_ID}/11111111-1111-1111-1111-111111111111/stdout.log.gz`,
        },
      ],
    })
    fetchScriptRun.mockResolvedValue(detail)
    fetchScriptHostFullLog.mockResolvedValue('FULL LOG CONTENT\nline two\n')
    downloadScriptHostFullLog.mockResolvedValue(undefined)

    renderPanel()
    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))
    fireEvent.click(await screen.findByTestId('host-row-11111111-1111-1111-1111-111111111111'))

    // View Full Log: authenticated fetch -> dialog with the decompressed content.
    fireEvent.click(screen.getByTestId('view-full-log-11111111-1111-1111-1111-111111111111'))
    expect(await screen.findByTestId('full-log-content')).toHaveTextContent('FULL LOG CONTENT')
    expect(fetchScriptHostFullLog).toHaveBeenCalledWith(
      RUN_ID,
      '11111111-1111-1111-1111-111111111111',
      'stdout'
    )

    // Close the viewer (scoped: the detail sheet also has a Close button), then
    // download the .log.gz through the authenticated client.
    const fullLogDialog = screen.getByTestId('full-log-content').closest('[role="dialog"]') as HTMLElement
    fireEvent.click(within(fullLogDialog).getByRole('button', { name: /close/i }))

    fireEvent.click(screen.getByTestId('download-log-11111111-1111-1111-1111-111111111111'))
    await waitFor(() => {
      expect(downloadScriptHostFullLog).toHaveBeenCalledWith(
        RUN_ID,
        '11111111-1111-1111-1111-111111111111',
        'stdout',
        'linux-01-stdout.log.gz'
      )
    })
  })
})

// ---------------------------------------------------------------------------
// Approve flow
// ---------------------------------------------------------------------------

describe('RemediationsPanel approve', () => {
  it('approves with the exact staged digest after confirmation', async () => {
    approveScriptRun.mockResolvedValue(makeDetail({ run: { status: 'Approved' } }))

    renderPanel()
    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))
    fireEvent.click(await screen.findByTestId('approve-run-button'))

    // Confirmation dialog shows target count + digest.
    const dialog = screen.getByTestId('confirm-approve-button').closest('[role="dialog"]') as HTMLElement
    expect(dialog).toHaveTextContent('3 host(s)')
    expect(dialog).toHaveTextContent(RUN_SHA)

    fireEvent.click(screen.getByTestId('confirm-approve-button'))

    await waitFor(() => {
      expect(approveScriptRun).toHaveBeenCalledWith(RUN_ID, RUN_SHA)
    })
  })

  it('shows a visible error banner when approval conflicts (409)', async () => {
    approveScriptRun.mockRejectedValue(new ApiError('SHA-256 mismatch', 409))

    renderPanel()
    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))
    fireEvent.click(await screen.findByTestId('approve-run-button'))
    fireEvent.click(screen.getByTestId('confirm-approve-button'))

    const error = await screen.findByTestId('approve-dialog-error')
    expect(error).toHaveTextContent('Conflict (409)')
    expect(error).toHaveTextContent('SHA-256 mismatch')
  })

  it('blocks Operator approval of elevated runs (Admin required)', async () => {
    // Mock BEFORE render: the deep-linked detail fetch must observe the elevated fixture.
    fetchScriptRun.mockResolvedValue(makeDetail({ run: { runElevated: true, status: 'PendingApproval' } }))

    renderPanel(['Operator'], { initialRunId: RUN_ID })

    const approveButton = await screen.findByTestId('approve-run-button')
    await waitFor(() => expect(approveButton).toBeDisabled())
    expect(screen.getByTestId('approve-role-note')).toHaveTextContent('Admin role required for elevated runs')
  })
})

// ---------------------------------------------------------------------------
// Cancel + retry flows
// ---------------------------------------------------------------------------

describe('RemediationsPanel cancel and retry', () => {
  it('cancels with an optional reason', async () => {
    cancelScriptRun.mockResolvedValue(makeDetail({ run: { status: 'Cancelled' } }))

    renderPanel()
    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))
    fireEvent.click(await screen.findByTestId('cancel-run-button'))

    fireEvent.change(screen.getByTestId('cancel-reason-input'), {
      target: { value: 'maintenance window closed' },
    })
    fireEvent.click(screen.getByTestId('confirm-cancel-button'))

    await waitFor(() => {
      expect(cancelScriptRun).toHaveBeenCalledWith(RUN_ID, 'maintenance window closed')
    })
  })

  it('stages a retry child run targeting failed hosts', async () => {
    const retryResponse: StageScriptRunResponse = {
      run: makeDetail({ run: { id: 'child-run-id', title: 'Patch openssl (retry)', parentRunId: RUN_ID } }),
      secretWarnings: [],
      approvalNotice: 'approve me',
      serviceIdentityNotice: 'service identity',
    }
    retryFailedScriptHosts.mockResolvedValue(retryResponse)

    renderPanel()
    fetchScriptRun.mockResolvedValue(
      makeDetail({
        run: { status: 'CompletedWithErrors', failedHosts: 1, pendingHosts: 0 },
        hosts: [
          {
            ...makeDetail().hosts[0],
            status: 'Failed',
            exitCode: 1,
            errorMessage: 'script exited non-zero',
          },
        ],
      })
    )

    fireEvent.click(await screen.findByTestId(`remediation-row-${RUN_ID}`))
    fireEvent.click(await screen.findByTestId('retry-failed-button'))

    const dialog = screen.getByTestId('confirm-retry-button').closest('[role="dialog"]') as HTMLElement
    expect(dialog).toHaveTextContent('linux-01')

    fireEvent.click(screen.getByTestId('confirm-retry-button'))

    await waitFor(() => {
      expect(retryFailedScriptHosts).toHaveBeenCalledWith(RUN_ID)
    })

    // Navigates to the newly staged child run.
    await waitFor(() => {
      expect(fetchScriptRun).toHaveBeenCalledWith('child-run-id', expect.anything())
    })
  })
})

// ---------------------------------------------------------------------------
// Stage dialog
// ---------------------------------------------------------------------------

describe('RemediationsPanel stage script', () => {
  it('validates required fields before staging', async () => {
    renderPanel()

    fireEvent.click(await screen.findByTestId('stage-script-button'))

    // Submit with empty title/body → visible validation error, no API call.
    fireEvent.click(screen.getByTestId('stage-submit'))
    expect(await screen.findByTestId('stage-form-error')).toHaveTextContent('Title is required')
    expect(stageScriptRun).not.toHaveBeenCalled()
  })

  it('stages a run and opens the new detail', async () => {
    const stageResponse: StageScriptRunResponse = {
      run: makeDetail({ run: { id: 'new-run-id', title: 'Fresh run' } }),
      secretWarnings: [],
      approvalNotice: 'approval needed',
      serviceIdentityNotice: 'service identity notice',
    }
    stageScriptRun.mockResolvedValue(stageResponse)

    renderPanel()
    fireEvent.click(await screen.findByTestId('stage-script-button'))

    fireEvent.change(screen.getByTestId('stage-title-input'), { target: { value: 'Fresh run' } })
    fireEvent.change(screen.getByTestId('stage-script-body'), { target: { value: 'echo hi' } })
    fireEvent.click(screen.getByTestId('stage-submit'))

    await waitFor(() => {
      expect(stageScriptRun).toHaveBeenCalledWith(
        expect.objectContaining({ title: 'Fresh run', scriptBody: 'echo hi', osType: 'linux', shell: 'sh' })
      )
    })

    // The new run's detail sheet opens.
    await waitFor(() => {
      expect(fetchScriptRun).toHaveBeenCalledWith('new-run-id', expect.anything())
    })
  })
})