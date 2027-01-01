import type { Page, Route } from '@playwright/test'
import type {
  ScriptRunDetailDto,
  ScriptRunHostDto,
  ScriptRunSummaryDto,
} from '../../src/api/remediations'

/**
 * Stateful mock of the remediation script-run API for Playwright E2E flows:
 * list/detail/pending-count reads plus approve (with SHA-256 verification →
 * 409 on mismatch), cancel, retry-failed (child run), and stage mutations.
 * State lives in the page's route closure, so each test starts clean.
 */

export const E2E_RUN_PENDING_ID = 'aaaaaaa1-0000-0000-0000-000000000001'
export const E2E_RUN_RUNNING_ID = 'aaaaaaa2-0000-0000-0000-000000000002'
export const E2E_RUN_COMPLETED_ID = 'aaaaaaa3-0000-0000-0000-000000000003'

export const E2E_RUN_PENDING_SHA = 'c'.repeat(64)
export const E2E_RUN_RUNNING_SHA = 'd'.repeat(64)
export const E2E_RUN_COMPLETED_SHA = 'f'.repeat(64)

function makeHost(overrides: Partial<ScriptRunHostDto> = {}): ScriptRunHostDto {
  return {
    id: 'hostrow-e2e',
    hostId: '11111111-1111-1111-1111-111111111111',
    hostnameSnapshot: 'linux-01',
    osTypeSnapshot: 'linux',
    isCanary: false,
    executionOrder: 0,
    status: 'Pending',
    exitCode: null,
    durationMs: null,
    agentJobId: 'job-e2e',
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
    ...overrides,
  }
}

interface MutableRun {
  summary: ScriptRunSummaryDto
  scriptBody: string
  hosts: ScriptRunHostDto[]
}

function seedRuns(): MutableRun[] {
  return [
    {
      summary: {
        id: E2E_RUN_PENDING_ID,
        title: 'Patch openssl on Linux fleet',
        description: null,
        osType: 'linux',
        shell: 'sh',
        scriptSha256: E2E_RUN_PENDING_SHA,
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
        linkedCveIds: ['CVE-2026-50001'],
        createdAt: new Date(Date.now() - 600_000).toISOString(),
        startedAt: null,
        completedAt: null,
      },
      scriptBody: 'echo remediation-start\napt-get update -y\napt-get install -y openssl\n',
      hosts: [
        makeHost({
          id: 'hostrow-pending-canary',
          hostId: '33333333-3333-3333-3333-333333333333',
          hostnameSnapshot: 'linux-canary',
          isCanary: true,
          executionOrder: 0,
          status: 'Pending',
        }),
        makeHost({
          id: 'hostrow-pending-ok',
          hostId: '44444444-4444-4444-4444-444444444444',
          hostnameSnapshot: 'linux-ok',
          executionOrder: 1,
          status: 'Pending',
        }),
        makeHost({
          id: 'hostrow-pending-third',
          hostId: '55555555-5555-5555-5555-555555555555',
          hostnameSnapshot: 'linux-third',
          executionOrder: 2,
          status: 'Pending',
        }),
      ],
    },
    {
      summary: {
        id: E2E_RUN_COMPLETED_ID,
        title: 'Kernel parameter hardening (finished)',
        description: null,
        osType: 'linux',
        shell: 'sh',
        scriptSha256: E2E_RUN_COMPLETED_SHA,
        runElevated: false,
        status: 'CompletedWithErrors',
        totalHosts: 2,
        succeededHosts: 1,
        failedHosts: 1,
        pendingHosts: 0,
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
        approvedBy: 'ops@example.com',
        approvedAt: new Date(Date.now() - 7200_000).toISOString(),
        cancelledBy: null,
        cancelledAt: null,
        cancelReason: null,
        linkedFindingIds: [],
        linkedCveIds: [],
        createdAt: new Date(Date.now() - 86_400_000).toISOString(),
        startedAt: new Date(Date.now() - 86_000_000).toISOString(),
        completedAt: new Date(Date.now() - 85_000_000).toISOString(),
      },
      scriptBody: 'sysctl -w kernel.randomize_va_space=2\n',
      hosts: [
        makeHost({
          id: 'hostrow-completed-ok',
          hostId: 'aaaaaaaa-0000-0000-0000-0000000000aa',
          hostnameSnapshot: 'linux-ok-2',
          isCanary: true,
          executionOrder: 0,
          status: 'Succeeded',
          exitCode: 0,
          durationMs: 3100,
        }),
        makeHost({
          id: 'hostrow-completed-failed',
          hostId: 'bbbbbbbb-0000-0000-0000-0000000000bb',
          hostnameSnapshot: 'linux-failed-2',
          executionOrder: 1,
          status: 'Failed',
          exitCode: 1,
          durationMs: 1700,
          errorMessage: 'sysctl: permission denied',
        }),
      ],
    },
    {
      summary: {
        id: E2E_RUN_RUNNING_ID,
        title: 'Windows hardening (GPO refresh)',
        description: null,
        osType: 'windows',
        shell: 'powershell',
        scriptSha256: E2E_RUN_RUNNING_SHA,
        runElevated: true,
        status: 'Running',
        totalHosts: 2,
        succeededHosts: 1,
        failedHosts: 0,
        pendingHosts: 0,
        runningHosts: 1,
        offlineHosts: 0,
        authFailedHosts: 0,
        timedOutHosts: 0,
        cancelledHosts: 0,
        timeoutSeconds: 600,
        maxConcurrency: 2,
        canaryFirst: false,
        canaryHostId: null,
        stopOnFailureThreshold: 2,
        triggerPostScan: true,
        parentRunId: null,
        createdBy: 'ops@example.com',
        approvedBy: 'ops@example.com',
        approvedAt: new Date(Date.now() - 300_000).toISOString(),
        cancelledBy: null,
        cancelledAt: null,
        cancelReason: null,
        linkedFindingIds: [],
        linkedCveIds: [],
        createdAt: new Date(Date.now() - 900_000).toISOString(),
        startedAt: new Date(Date.now() - 240_000).toISOString(),
        completedAt: null,
      },
      scriptBody: 'Update-GroupPolicy\nWrite-Output "hardening complete"\n',
      hosts: [
        makeHost({
          id: 'hostrow-running-done',
          hostId: '66666666-6666-6666-6666-666666666666',
          hostnameSnapshot: 'win-tita-01',
          osTypeSnapshot: 'windows',
          executionOrder: 0,
          status: 'Succeeded',
          exitCode: 0,
          durationMs: 41_000,
          stdout: 'hardening complete\n',
          stdoutTotalBytes: 19,
          logArchiveStatus: 'Uploaded',
          logArchiveProvider: 'S3',
          stdoutArchiveKey: `${E2E_RUN_RUNNING_ID}/66666666-6666-6666-6666-666666666666/stdout.log.gz`,
          postScanTriggered: true,
          postScanRunId: '77777777-7777-7777-7777-777777777777',
        }),
        makeHost({
          id: 'hostrow-running-active',
          hostId: '88888888-8888-8888-8888-888888888888',
          hostnameSnapshot: 'win-edge-02',
          osTypeSnapshot: 'windows',
          executionOrder: 1,
          status: 'Running',
          stdout: 'applying policy... \n' + 'x'.repeat(200),
          stdoutTruncated: true,
          stdoutTotalBytes: 1_048_576,
          lastHeartbeatAt: new Date(Date.now() - 5_000).toISOString(),
          startedAt: new Date(Date.now() - 120_000).toISOString(),
        }),
      ],
    },
  ]
}

function toDetail(run: MutableRun): ScriptRunDetailDto {
  return { run: run.summary, scriptBody: run.scriptBody, hosts: run.hosts }
}

function json(body: unknown, status = 200) {
  return {
    status,
    contentType: 'application/json',
    body: JSON.stringify(body),
  }
}

export async function mockRemediationsApi(page: Page) {
  const runs = seedRuns()

  const findRun = (runId: string) => runs.find((r) => r.summary.id === runId)

  // Pending-approval count (registered before the generic detail route).
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/remediations\/pending-count/, async (route) => {
    await route.fulfill(json({
      pendingApprovalCount: runs.filter((r) => r.summary.status === 'PendingApproval').length,
    }))
  })

  // Stage a new run (Operator UI flow).
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/remediations$/, async (route) => {
    if (route.request().method() !== 'POST') {
      await route.fulfill({ status: 405, body: '' })
      return
    }

    const body = route.request().postDataJSON() as Record<string, unknown>
    const runId = crypto.randomUUID()
    const newRun: MutableRun = {
      summary: {
        id: runId,
        title: String(body.title ?? 'Untitled'),
        description: (body.description as string) ?? null,
        osType: (body.osType as 'linux' | 'windows') ?? 'linux',
        shell: (body.shell as 'sh' | 'powershell') ?? 'sh',
        scriptSha256: 'e'.repeat(64),
        runElevated: Boolean(body.runElevated),
        status: 'PendingApproval',
        totalHosts: 1,
        succeededHosts: 0,
        failedHosts: 0,
        pendingHosts: 1,
        runningHosts: 0,
        offlineHosts: 0,
        authFailedHosts: 0,
        timedOutHosts: 0,
        cancelledHosts: 0,
        timeoutSeconds: Number(body.timeoutSeconds ?? 300),
        maxConcurrency: Number(body.maxConcurrency ?? 1),
        canaryFirst: Boolean(body.canaryFirst ?? true),
        canaryHostId: null,
        stopOnFailureThreshold: Number(body.stopOnFailureThreshold ?? 1),
        triggerPostScan: Boolean(body.triggerPostScan),
        parentRunId: null,
        createdBy: 'ops@example.com',
        approvedBy: null,
        approvedAt: null,
        cancelledBy: null,
        cancelledAt: null,
        cancelReason: null,
        linkedFindingIds: [],
        linkedCveIds: [],
        createdAt: new Date().toISOString(),
        startedAt: null,
        completedAt: null,
      },
      scriptBody: String(body.scriptBody ?? ''),
      hosts: [
        makeHost({
          id: `hostrow-staged-${runId}`,
          hostId: '99999999-9999-9999-9999-999999999999',
          hostnameSnapshot: 'linux-staged',
          osTypeSnapshot: String(body.osType ?? 'linux'),
          isCanary: true,
        }),
      ],
    }
    runs.unshift(newRun)
    await route.fulfill(json({
      run: toDetail(newRun),
      secretWarnings: [],
      approvalNotice: `This run will NOT execute until a human approves it with the exact SHA-256 digest '${newRun.summary.scriptSha256}'.`,
      serviceIdentityNotice: 'v1 executes every remediation script under the controlplane-agent service account.',
    }, 201))
  })

  // Run detail (GET) — GUID-shaped path only, so it can never shadow the
  // pending-count or action routes regardless of registration order.
  const GUID = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
  await page.route(new RegExp(`^https?://[^/]+/api/v1/security/remediations/${GUID}(\\?.*)?$`), async (route) => {
    const url = route.request().url()
    const runId = new URL(url).pathname.split('/').slice(-1)[0]
    const run = findRun(runId)

    if (!run) {
      await route.fulfill(json({ message: `Script run '${runId}' not found.` }, 404))
      return
    }

    if (route.request().method() !== 'GET') {
      await route.fulfill({ status: 405, body: '' })
      return
    }

    await route.fulfill(json(toDetail(run)))
  })

  // Action endpoints: approve / cancel / retry-failed (GUID + action segment —
  // disjoint from the detail regex, so registration order cannot shadow them).
  const registerRunAction = (
    action: 'approve' | 'cancel' | 'retry-failed',
    handler: (run: MutableRun, body: Record<string, unknown> | null, route: Route) => Promise<void>
  ) => {
    page.route(new RegExp(`^https?://[^/]+/api/v1/security/remediations/${GUID}/${action}(\\?.*)?$`), async (route) => {
      const runId = new URL(route.request().url()).pathname.split('/').filter(Boolean).slice(-2)[0]
      const run = findRun(runId)
      if (!run) {
        await route.fulfill(json({ message: `Script run '${runId}' not found.` }, 404))
        return
      }

      const body = route.request().postDataJSON() as Record<string, unknown> | null
      await handler(run, body, route)
    })
  }

  registerRunAction('approve', async (run, body, route) => {
    const expected = String(body?.expectedSha256 ?? '')
    if (expected !== run.summary.scriptSha256) {
      await route.fulfill(json({ message: 'SHA-256 mismatch: approval digest does not match the staged digest.' }, 409))
      return
    }

    run.summary.status = 'Approved'
    run.summary.approvedBy = 'ops@example.com'
    run.summary.approvedAt = new Date().toISOString()
    await route.fulfill(json(toDetail(run), 202))
  })

  registerRunAction('cancel', async (run, body, route) => {
    run.summary.status = 'Cancelled'
    run.summary.cancelledBy = 'ops@example.com'
    run.summary.cancelledAt = new Date().toISOString()
    run.summary.cancelReason = (body?.reason as string) ?? null
    for (const host of run.hosts) {
      if (host.status === 'Pending' || host.status === 'Running') {
        host.status = 'Cancelled'
      }
    }

    await route.fulfill(json(toDetail(run)))
  })

  registerRunAction('retry-failed', async (run, _body, route) => {
    const retryable = run.hosts.filter((h) => ['Failed', 'TimedOut', 'Offline', 'AuthFailed'].includes(h.status))
    if (retryable.length === 0) {
      await route.fulfill(json({ message: 'No retryable hosts.' }, 409))
      return
    }

    const childId = crypto.randomUUID()
    const child: MutableRun = {
      summary: {
        ...run.summary,
        id: childId,
        title: `${run.summary.title} (retry)`,
        parentRunId: run.summary.id,
        status: 'PendingApproval',
        approvedBy: null,
        approvedAt: null,
        cancelledBy: null,
        cancelledAt: null,
        cancelReason: null,
        totalHosts: retryable.length,
        succeededHosts: 0,
        failedHosts: 0,
        pendingHosts: retryable.length,
        runningHosts: 0,
        createdAt: new Date().toISOString(),
        startedAt: null,
        completedAt: null,
      },
      scriptBody: run.scriptBody,
      hosts: retryable.map((h, index) => ({
        ...h,
        id: `${h.id}-retry`,
        status: 'Pending' as const,
        exitCode: null,
        durationMs: null,
        errorMessage: null,
        executionOrder: index,
      })),
    }
    runs.unshift(child)
    await route.fulfill(json({
      run: toDetail(child),
      secretWarnings: [],
      approvalNotice: 'Child run requires fresh approval.',
      serviceIdentityNotice: 'v1 executes under the agent service account.',
    }, 201))
  })

  // Run list (GET) with status/osType filters.
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/remediations(\?.*)?$/, async (route) => {
    const url = new URL(route.request().url())
    const statusFilter = url.searchParams.get('status')
    const osFilter = url.searchParams.get('osType')

    const filtered = runs.filter((r) =>
      (!statusFilter || r.summary.status === statusFilter) &&
      (!osFilter || r.summary.osType === osFilter)
    )

    await route.fulfill(json({
      items: filtered.map((r) => r.summary),
      totalCount: filtered.length,
      page: 1,
      pageSize: 25,
      pendingApprovalCount: runs.filter((r) => r.summary.status === 'PendingApproval').length,
    }))
  })

  // Full-log stream (inline text view).
  await page.route(/^https?:\/\/[^/]+\/api\/v1\/security\/remediations\/[^/]+\/hosts\/[^/]+\/logs\/(stdout|stderr)/, async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'text/plain; charset=utf-8',
      body: 'full log content (decompressed)\n',
    })
  })
}