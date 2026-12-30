import { apiClient } from './client'

const BASE = '/api/v1/security/authentik'

/** Placeholder the backend uses for masked secrets; sending it back means "keep existing". */
export const AUTHENTIK_MASKED_PLACEHOLDER = '••••••••'

export type AuthentikRuleType = 'public_allowlist' | 'external_app' | 'protected_app'

export const AUTHENTIK_RULE_TYPES: { value: AuthentikRuleType; label: string }[] = [
  { value: 'public_allowlist', label: 'Public allowlist' },
  { value: 'external_app', label: 'External app' },
  { value: 'protected_app', label: 'Protected app' },
]

// ---------------------------------------------------------------------------
// DTOs (camelCase per ASP.NET defaults; raw Authentik API records keep their
// snake_case JsonPropertyName attributes)
// ---------------------------------------------------------------------------

/** Authentik 2024.10+ redirect_uris object schema. */
export interface AuthentikRedirectUriItem {
  url: string
  matching_mode: string
  redirect_uri_type: string
}

export interface AuthentikConfigDto {
  configured: boolean
  baseUrl: string
  issuerUrlTemplate: string
  allowSelfSignedCert: boolean
  allowWildcardRedirectUris: boolean
  hasReadToken: boolean
  hasWriteToken: boolean
  readTokenMasked: string | null
  writeTokenMasked: string | null
  defaultAuthFlowId: string | null
  defaultInvalFlowId: string | null
  defaultSigningKeyId: string | null
  defaultScopeMappings: string[]
  syncIntervalMinutes: number
  certWarnDays: number
  certCriticalDays: number
  failedLoginThreshold: number
  lastReadTokenCheckAt: string | null
  lastWriteTokenCheckAt: string | null
  updatedAt: string | null
}

export interface SaveAuthentikConfigRequest {
  baseUrl: string
  issuerUrlTemplate?: string
  allowSelfSignedCert: boolean
  readToken?: string
  syncIntervalMinutes?: number
  certWarnDays?: number
  certCriticalDays?: number
  failedLoginThreshold?: number
}

export interface AuthentikDefaultsPatchRequest {
  writeToken?: string
  defaultAuthFlowId?: string | null
  defaultInvalFlowId?: string | null
  defaultSigningKeyId?: string | null
  defaultScopeMappings?: string[]
  allowWildcardRedirectUris?: boolean
}

export interface AuthentikTestConnectionRequest {
  baseUrl: string
  token: string
  allowSelfSignedCert: boolean
}

export interface AuthentikTestConnectionResult {
  ok: boolean
  message: string
  appCount?: number | null
}

export interface AuthentikOutpostSummary {
  pk: string
  name: string
  type: string | null
  status: string
}

export interface AuthentikCertSummary {
  pk: string
  name: string
  certExpiry: string | null
  daysRemaining: number | null
  /** 'ok' | 'warning' | 'critical' | 'info' */
  severity: string
}

export interface AuthentikEventMetrics {
  failedLogins24h: number
  threshold: number
  spikeDetected: boolean
  windowStart: string
}

export interface AuthentikHealthDto {
  configured: boolean
  lastSyncAt: string | null
  lastSyncStatus: string | null
  lastError: string | null
  appCount: number
  providerCount: number
  outposts: AuthentikOutpostSummary[]
  certificates: AuthentikCertSummary[]
  events: AuthentikEventMetrics | null
  driftCount: number
}

export interface AuthentikAppDto {
  appSlug: string
  appPk: string
  name: string
  launchUrl: string | null
  description: string | null
  iconUrl: string | null
  providerPk: string | null
  providerType: string | null
  clientId: string | null
  clientType: string | null
  redirectUris: AuthentikRedirectUriItem[]
  signingKeyName: string | null
  scopeNames: string[]
  boundGroups: string[]
  isProtected: boolean
  syncedAt: string
}

export interface AuthentikProviderDto {
  providerPk: string
  providerType: string | null
  appSlug: string | null
  appName: string | null
  clientId: string | null
  clientType: string | null
  redirectUris: AuthentikRedirectUriItem[]
  signingKeyName: string | null
  isProtected: boolean
}

// Raw Authentik API records (snake_case JSON)

export interface AuthentikGroupRaw {
  pk: string
  name: string
  is_superuser: boolean
}

export interface AuthentikFlowRaw {
  pk: string
  slug: string
  name: string
  designation: string | null
}

export interface AuthentikCertKeypairRaw {
  pk: string
  name: string
  cert_expiry: string | null
  cert_subject: string | null
  fingerprint_sha256: string | null
}

export interface AuthentikScopeMappingRaw {
  pk: string
  name: string
  scope_name: string | null
}

export interface AuthentikDefaultsOptionsDto {
  flows: AuthentikFlowRaw[]
  signingKeys: AuthentikCertKeypairRaw[]
  scopeMappings: AuthentikScopeMappingRaw[]
}

// Drift

/** Unified drift finding row (NetworkDriftFindings table, source = 'authentik'). */
export interface NetworkDriftFindingDto {
  id: string
  source: string
  category: string
  /** 'critical' | 'warning' | 'info' */
  severity: string
  hostname: string | null
  zoneId: string | null
  zoneName: string | null
  appSlug: string | null
  providerPk: string | null
  recordType: string | null
  currentTarget: string | null
  expectedTarget: string | null
  proxied: boolean | null
  evidence: string
  recommendation: string
  firstSeenAt: string
  lastSeenAt: string
}

export interface AuthentikDriftRuleDto {
  id: number
  ruleType: AuthentikRuleType
  matchPattern: string
  reason: string | null
  createdBy: string | null
  createdAt: string
}

export interface CreateAuthentikDriftRuleRequest {
  ruleType: AuthentikRuleType
  matchPattern: string
  reason?: string
}

// Sync

export interface AuthentikSyncStartedDto {
  status: 'started'
  workflowId: string
}

export interface AuthentikSnapshotDto {
  capturedAt: string
  trigger: string
  status: string
  errorMessage?: string | null
  appCount: number
  providerCount: number
}

export type SyncAuthentikResult = AuthentikSyncStartedDto | AuthentikSnapshotDto

export function isSyncStarted(result: SyncAuthentikResult): result is AuthentikSyncStartedDto {
  return 'workflowId' in result
}

// OIDC onboarding wizard

export type OidcClientType = 'confidential' | 'public'

export interface OidcAppPreviewRequest {
  name: string
  slug?: string
  launchUrl?: string
  description?: string
  iconUrl?: string
  redirectUris: string[]
  allowedGroupIds: string[]
  clientType: OidcClientType
  includeGroupsScope?: boolean
}

export interface OidcAppPreviewResponse {
  valid: boolean
  errors: string[]
  warnings: string[]
  slug: string
  providerName: string
  issuerUrl: string
  providerPayload: unknown
  applicationPayload: unknown
  policyBindingPayloads: unknown[]
}

export interface OidcAppCreateResult {
  success: boolean
  appSlug?: string | null
  providerPk?: number | null
  clientId?: string | null
  /** ONE-TIME display for confidential clients; never stored by ControlPlane. */
  clientSecret?: string | null
  issuerUrl?: string | null
  error?: string | null
  failedStep?: string | null
  rollbackStatus?: string | null
  orphanedResources: string[]
  secretHandoffNote?: string | null
}

// Redirect URI editing

export interface UpdateRedirectUrisRequest {
  redirectUris: string[]
  confirmProtectedApp?: boolean
}

export interface UpdateRedirectUrisResult {
  success: boolean
  requiresProtectedConfirmation: boolean
  appSlug?: string | null
  warning?: string | null
  errors: string[]
  redirectUris: AuthentikRedirectUriItem[]
}

// ---------------------------------------------------------------------------
// API functions
// ---------------------------------------------------------------------------

export const fetchAuthentikConfig = () =>
  apiClient<AuthentikConfigDto>(`${BASE}/config`)

export const saveAuthentikConfig = (request: SaveAuthentikConfigRequest) =>
  apiClient<{ saved: boolean }>(`${BASE}/config`, {
    method: 'POST',
    body: JSON.stringify(request),
  })

export const patchAuthentikDefaults = (request: AuthentikDefaultsPatchRequest) =>
  apiClient<{ saved: boolean }>(`${BASE}/config/defaults`, {
    method: 'PATCH',
    body: JSON.stringify(request),
  })

export const deleteAuthentikConfig = () =>
  apiClient<{ removed: boolean }>(`${BASE}/config`, { method: 'DELETE' })

export const testAuthentikReadToken = (request: AuthentikTestConnectionRequest) =>
  apiClient<AuthentikTestConnectionResult>(`${BASE}/config/test-read`, {
    method: 'POST',
    body: JSON.stringify(request),
  })

export const testAuthentikWriteToken = (request: AuthentikTestConnectionRequest) =>
  apiClient<AuthentikTestConnectionResult>(`${BASE}/config/test-write`, {
    method: 'POST',
    body: JSON.stringify(request),
  })

export const fetchAuthentikDefaultsOptions = () =>
  apiClient<AuthentikDefaultsOptionsDto>(`${BASE}/defaults/options`)

export const fetchAuthentikHealth = () =>
  apiClient<AuthentikHealthDto>(`${BASE}/health`)

/**
 * POST /sync returns 202 { status: 'started', workflowId } when Temporal is
 * enabled, or 200 with the inline AuthentikSnapshotDto result otherwise.
 */
export const syncAuthentik = () =>
  apiClient<SyncAuthentikResult>(`${BASE}/sync`, { method: 'POST' })

export const fetchAuthentikApps = () =>
  apiClient<AuthentikAppDto[]>(`${BASE}/apps`)

export const fetchAuthentikProviders = () =>
  apiClient<AuthentikProviderDto[]>(`${BASE}/providers`)

export const fetchAuthentikGroups = () =>
  apiClient<AuthentikGroupRaw[]>(`${BASE}/groups`)

export const fetchAuthentikDriftFindings = () =>
  apiClient<NetworkDriftFindingDto[]>(`${BASE}/drift-findings`)

export const fetchAuthentikDriftRules = () =>
  apiClient<AuthentikDriftRuleDto[]>(`${BASE}/rules`)

export const createAuthentikDriftRule = (request: CreateAuthentikDriftRuleRequest) =>
  apiClient<AuthentikDriftRuleDto>(`${BASE}/rules`, {
    method: 'POST',
    body: JSON.stringify(request),
  })

export const deleteAuthentikDriftRule = (id: number, confirmRemoveProtected = false) => {
  const suffix = confirmRemoveProtected ? '?confirmRemoveProtected=true' : ''
  return apiClient<{ deleted: boolean }>(`${BASE}/rules/${id}${suffix}`, { method: 'DELETE' })
}

export const previewOidcApp = (request: OidcAppPreviewRequest) =>
  apiClient<OidcAppPreviewResponse>(`${BASE}/oidc-apps/preview`, {
    method: 'POST',
    body: JSON.stringify(request),
  })

export const createOidcApp = (request: OidcAppPreviewRequest) =>
  apiClient<OidcAppCreateResult>(`${BASE}/oidc-apps`, {
    method: 'POST',
    body: JSON.stringify(request),
  })

export const updateProviderRedirectUris = (
  providerPk: string,
  request: UpdateRedirectUrisRequest
) =>
  apiClient<UpdateRedirectUrisResult>(
    `${BASE}/providers/${encodeURIComponent(providerPk)}/redirect-uris`,
    {
      method: 'PATCH',
      body: JSON.stringify(request),
    }
  )