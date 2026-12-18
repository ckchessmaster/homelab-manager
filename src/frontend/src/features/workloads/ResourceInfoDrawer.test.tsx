import { fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import * as workloadsApi from '../../api/workloads'
import { ResourceInfoDrawer } from './ResourceInfoDrawer'

vi.mock('../../api/workloads', async () => {
  const actual = await vi.importActual<typeof import('../../api/workloads')>(
    '../../api/workloads'
  )
  return {
    ...actual,
    describeKubernetesResource: vi.fn(),
  }
})

describe('ResourceInfoDrawer', () => {
  let queryClient: QueryClient

  beforeEach(() => {
    queryClient = new QueryClient({
      defaultOptions: {
        queries: { retry: false },
      },
    })
    vi.clearAllMocks()
  })

  function renderDrawer(target: workloadsApi.ResourceInspectTarget) {
    return render(
      <QueryClientProvider client={queryClient}>
        <ResourceInfoDrawer target={target} isOpen={true} onClose={vi.fn()} />
      </QueryClientProvider>
    )
  }

  it('renders conditions, sections, events filtering, and masked secret YAML notice', async () => {
    vi.mocked(workloadsApi.describeKubernetesResource).mockResolvedValue({
      clusterId: 'k8s-1',
      kind: 'Secret',
      apiVersion: 'v1',
      name: 'db-creds',
      namespace: 'apps',
      isClusterScoped: false,
      uid: 'sec-123',
      creationTimestamp: new Date().toISOString(),
      statusSummary: 'Opaque',
      statusSeverity: 'Healthy',
      labels: { app: 'postgres' },
      annotations: {},
      ownerReferences: [],
      conditions: [
        {
          type: 'Ready',
          status: 'False',
          reason: 'SyncPending',
          message: 'Waiting for controller sync',
        },
      ],
      sections: [
        {
          title: 'Secret Summary (Values Redacted)',
          items: [{ key: 'password', value: '<REDACTED: 12 bytes>' }],
        },
      ],
      events: [
        {
          name: 'ev-warn',
          namespace: 'apps',
          type: 'Warning',
          reason: 'FailedSync',
          message: 'Unable to sync secret',
          involvedObjectKind: 'Secret',
          involvedObjectName: 'db-creds',
          count: 2,
          lastTimestamp: new Date().toISOString(),
        },
        {
          name: 'ev-norm',
          namespace: 'apps',
          type: 'Normal',
          reason: 'Created',
          message: 'Secret created',
          involvedObjectKind: 'Secret',
          involvedObjectName: 'db-creds',
          count: 1,
          lastTimestamp: new Date().toISOString(),
        },
      ],
      liveYaml: 'kind: Secret\ndata:\n  password: <REDACTED: 12 bytes>',
      secretsMasked: true,
    })

    renderDrawer({
      clusterId: 'k8s-1',
      kind: 'Secret',
      name: 'db-creds',
      namespaceName: 'apps',
    })

    expect(await screen.findByText('Waiting for controller sync')).toBeInTheDocument()
    expect(screen.getByText('db-creds')).toBeInTheDocument()
    expect(screen.getByText('<REDACTED: 12 bytes>')).toBeInTheDocument()

    // Events tab filtering
    fireEvent.click(screen.getByRole('button', { name: /Events \(2\)/i }))
    expect(screen.getByText('FailedSync')).toBeInTheDocument()
    expect(screen.getByText('Created')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /^Warning$/i }))
    expect(screen.getByText('FailedSync')).toBeInTheDocument()
    expect(screen.queryByText('Created')).not.toBeInTheDocument()

    // Live YAML tab + masked secret notice
    fireEvent.click(screen.getByRole('button', { name: /Live YAML/i }))
    expect(screen.getByText(/Secret data values are masked/i)).toBeInTheDocument()
    expect(screen.getByText(/password: <REDACTED: 12 bytes>/i)).toBeInTheDocument()
  })

  it('supports drill-down into related pods and Back navigation', async () => {
    vi.mocked(workloadsApi.describeKubernetesResource)
      .mockResolvedValueOnce({
        clusterId: 'k8s-1',
        kind: 'PersistentVolumeClaim',
        apiVersion: 'v1',
        name: 'data-pvc',
        namespace: 'apps',
        isClusterScoped: false,
        statusSummary: 'Pending',
        statusSeverity: 'Warning',
        labels: {},
        annotations: {},
        ownerReferences: [],
        conditions: [],
        sections: [],
        relatedPods: [
          {
            name: 'db-0',
            namespace: 'apps',
            phase: 'Pending',
            effectiveStatus: 'ContainerCreating',
            statusMessage: 'Waiting for PVC data-pvc',
            restartCount: 0,
            isReady: false,
          },
        ],
        events: [],
        liveYaml: 'kind: PersistentVolumeClaim',
      })
      .mockResolvedValueOnce({
        clusterId: 'k8s-1',
        kind: 'Pod',
        apiVersion: 'v1',
        name: 'db-0',
        namespace: 'apps',
        isClusterScoped: false,
        statusSummary: 'ContainerCreating',
        statusSeverity: 'Warning',
        labels: {},
        annotations: {},
        ownerReferences: [],
        conditions: [],
        sections: [],
        events: [],
        liveYaml: 'kind: Pod\nmetadata:\n  name: db-0',
      })

    renderDrawer({
      clusterId: 'k8s-1',
      kind: 'PersistentVolumeClaim',
      name: 'data-pvc',
      namespaceName: 'apps',
    })

    const podLink = await screen.findByRole('button', { name: 'db-0' })
    fireEvent.click(podLink)

    expect(await screen.findByRole('button', { name: /Back/i })).toBeInTheDocument()
    expect(await screen.findByText('ContainerCreating')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /Back/i }))
    expect(await screen.findByText('data-pvc')).toBeInTheDocument()
  })
})
