import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import {
  fetchSecuritySummary,
  fetchSecurityFindings,
  fetchSecurityAssetSummaries,
  fetchSecurityScans,
  triggerSecurityScan,
  updateSecurityFindingStatus,
  fetchSecurityAuditSettings,
  updateSecurityAuditSettings,
  buildSecurityAssetIndex,
  lookupK8sAssetSummary,
  type SecuritySummaryDto,
  type SecurityAssetSummaryDto,
} from './security'
import { ApiError } from './client'

function mockFetchOnce(payload: unknown, init?: { ok?: boolean; status?: number }) {
  const fetchMock = vi.fn().mockResolvedValue({
    ok: init?.ok ?? true,
    status: init?.status ?? 200,
    statusText: 'OK',
    json: async () => payload,
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const SUMMARY: SecuritySummaryDto = {
  criticalCount: 2,
  highCount: 5,
  mediumCount: 9,
  lowCount: 3,
  unknownCount: 0,
  totalOpen: 19,
  newSinceLastScan: 1,
  affectedAssets: 4,
  fixAvailableCount: 7,
  lastScan: null,
}

describe('api/security client', () => {
  beforeEach(() => {
    vi.unstubAllGlobals()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('fetchSecuritySummary calls GET /api/v1/security/summary', async () => {
    const fetchMock = mockFetchOnce(SUMMARY)
    const result = await fetchSecuritySummary()

    expect(fetchMock).toHaveBeenCalledTimes(1)
    const [url, options] = fetchMock.mock.calls[0]
    expect(url).toBe('/api/v1/security/summary')
    expect(options?.method).toBeUndefined()
    expect(result).toEqual(SUMMARY)
  })

  it('fetchSecurityFindings serializes all filter params', async () => {
    const fetchMock = mockFetchOnce({ items: [], totalCount: 0, page: 2, pageSize: 50 })

    await fetchSecurityFindings({
      assetType: 'host',
      severity: ['Critical', 'High'],
      status: 'Open',
      search: 'openssl',
      fixAvailable: true,
      page: 2,
      pageSize: 50,
    })

    const [url] = fetchMock.mock.calls[0]
    expect(url).toContain('/api/v1/security/findings?')
    const query = new URL(String(url), 'http://localhost').searchParams
    expect(query.get('assetType')).toBe('host')
    expect(query.get('severity')).toBe('Critical,High')
    expect(query.get('status')).toBe('Open')
    expect(query.get('search')).toBe('openssl')
    expect(query.get('fixAvailable')).toBe('true')
    expect(query.get('page')).toBe('2')
    expect(query.get('pageSize')).toBe('50')
  })

  it('fetchSecurityFindings omits unset params and accepts a severity string', async () => {
    const fetchMock = mockFetchOnce({ items: [], totalCount: 0, page: 1, pageSize: 50 })

    await fetchSecurityFindings({ severity: 'Critical,High' })

    const [url] = fetchMock.mock.calls[0]
    expect(url).toBe('/api/v1/security/findings?severity=Critical%2CHigh')
  })

  it('fetchSecurityAssetSummaries filters by asset type when provided', async () => {
    const fetchMock = mockFetchOnce({ assets: [] })

    await fetchSecurityAssetSummaries('workload')
    expect(fetchMock.mock.calls[0][0]).toBe('/api/v1/security/asset-summaries?assetType=workload')

    await fetchSecurityAssetSummaries()
    expect(fetchMock.mock.calls[1][0]).toBe('/api/v1/security/asset-summaries')
  })

  it('fetchSecurityScans passes the take parameter', async () => {
    const fetchMock = mockFetchOnce([])

    await fetchSecurityScans(5)
    expect(fetchMock.mock.calls[0][0]).toBe('/api/v1/security/scans?take=5')

    await fetchSecurityScans()
    expect(fetchMock.mock.calls[1][0]).toBe('/api/v1/security/scans?take=10')
  })

  it('triggerSecurityScan POSTs the requested scope', async () => {
    const fetchMock = mockFetchOnce({ run: { id: 'scan-1' }, message: 'Scan queued' })

    await triggerSecurityScan('hosts')

    const [url, options] = fetchMock.mock.calls[0]
    expect(url).toBe('/api/v1/security/scan')
    expect(options?.method).toBe('POST')
    expect(JSON.parse(String(options?.body))).toEqual({ scope: 'hosts' })
  })

  it('triggerSecurityScan defaults to scope "all"', async () => {
    const fetchMock = mockFetchOnce({ run: { id: 'scan-1' }, message: 'Scan queued' })

    await triggerSecurityScan()
    expect(JSON.parse(String(fetchMock.mock.calls[0][1]?.body))).toEqual({ scope: 'all' })
  })

  it('updateSecurityFindingStatus PATCHes the finding status', async () => {
    const fetchMock = mockFetchOnce({ id: 'f1', status: 'Resolved' })

    await updateSecurityFindingStatus('f1', 'Resolved')

    const [url, options] = fetchMock.mock.calls[0]
    expect(url).toBe('/api/v1/security/findings/f1')
    expect(options?.method).toBe('PATCH')
    expect(JSON.parse(String(options?.body))).toEqual({ status: 'Resolved' })
  })

  it('GET/PUT security audit settings hit /api/v1/security/settings', async () => {
    const settings = {
      enabled: true,
      intervalHours: 24,
      notifyCriticalHigh: true,
      minSeverityToReport: 'Low' as const,
    }
    const fetchMock = mockFetchOnce(settings)

    await fetchSecurityAuditSettings()
    expect(fetchMock.mock.calls[0][0]).toBe('/api/v1/security/settings')

    await updateSecurityAuditSettings({ intervalHours: 12 })
    const [putUrl, putOptions] = fetchMock.mock.calls[1]
    expect(putUrl).toBe('/api/v1/security/settings')
    expect(putOptions?.method).toBe('PUT')
    expect(JSON.parse(String(putOptions?.body))).toEqual({ intervalHours: 12 })
  })

  it('throws ApiError with server message on non-2xx responses (e.g. 409 scan conflict)', async () => {
    mockFetchOnce({ message: 'A scan is already running' }, { ok: false, status: 409 })

    await expect(triggerSecurityScan()).rejects.toThrow(ApiError)
    await expect(triggerSecurityScan()).rejects.toThrow('A scan is already running')
  })

  it('buildSecurityAssetIndex indexes assets by assetId', () => {
    const assets: SecurityAssetSummaryDto[] = [
      {
        assetType: 'host',
        assetId: 'host-1',
        assetName: 'node-01',
        criticalCount: 1,
        highCount: 0,
        mediumCount: 0,
        lowCount: 0,
        totalOpen: 1,
        fixAvailableCount: 1,
        lastScanAt: null,
      },
    ]
    const index = buildSecurityAssetIndex(assets)
    expect(index.get('host-1')?.assetName).toBe('node-01')
    expect(buildSecurityAssetIndex(undefined).size).toBe(0)
  })

  it('lookupK8sAssetSummary resolves composite cluster/namespace/name ids', () => {
    const assets: SecurityAssetSummaryDto[] = [
      {
        assetType: 'workload',
        assetId: 'cluster-a/default/nginx',
        assetName: 'nginx',
        criticalCount: 0,
        highCount: 2,
        mediumCount: 0,
        lowCount: 0,
        totalOpen: 2,
        fixAvailableCount: 0,
        lastScanAt: null,
      },
    ]
    const index = buildSecurityAssetIndex(assets)

    expect(
      lookupK8sAssetSummary(index, 'workload', {
        clusterId: 'cluster-a',
        namespace: 'default',
        name: 'nginx',
      })?.highCount
    ).toBe(2)

    // Namespace/name fallback resolves when the backend keys assets that way
    const shortKeyIndex = buildSecurityAssetIndex([
      { ...assets[0], assetId: 'default/nginx' },
    ])
    expect(
      lookupK8sAssetSummary(shortKeyIndex, 'workload', { namespace: 'default', name: 'nginx' })
        ?.highCount
    ).toBe(2)

    // Wrong asset type or unknown asset resolves to undefined
    expect(
      lookupK8sAssetSummary(index, 'helm_release', { namespace: 'default', name: 'nginx' })
    ).toBeUndefined()
    expect(
      lookupK8sAssetSummary(index, 'workload', {
        clusterId: 'cluster-a',
        namespace: 'default',
        name: 'missing',
      })
    ).toBeUndefined()
  })
})