import { getActiveAuthMode } from '../features/auth/authConfig'

export const API_KEY_STORAGE_KEY = 'cp_api_key'

export function getApiKey(): string {
  if (typeof window === 'undefined') return ''
  return (
    localStorage.getItem(API_KEY_STORAGE_KEY) ||
    import.meta.env.VITE_API_KEY ||
    ''
  )
}

export function setApiKey(key: string): void {
  if (typeof window === 'undefined') return
  if (!key || !key.trim()) {
    localStorage.removeItem(API_KEY_STORAGE_KEY)
  } else {
    localStorage.setItem(API_KEY_STORAGE_KEY, key.trim())
  }
}

let getAuthTokenFn: (() => string | null) | null = null

export function setAuthTokenProvider(fn: (() => string | null) | null): void {
  getAuthTokenFn = fn
}

export function getAuthToken(): string | null {
  return getAuthTokenFn ? getAuthTokenFn() : null
}

export function getSignalRAccessToken(explicitToken?: string | null): string {
  if (explicitToken) return explicitToken
  const authMode = getActiveAuthMode()
  if (authMode === 'oidc') {
    return getAuthToken() || ''
  }
  return getApiKey() || ''
}

export interface ApiErrorResponse {
  message?: string
  errorMessage?: string
  error?: string
  title?: string
  detail?: string
  errors?: Record<string, string[]>
  status?: number
}

export class ApiError extends Error {
  status: number
  errors?: Record<string, string[]>
  /**
   * Raw parsed error body (when JSON), for endpoints that return structured
   * conflict payloads (e.g. Authentik 409 requiresProtectedConfirmation flows).
   * Shape varies per endpoint; consumers narrow with a cast.
   */
  responseBody?: unknown

  constructor(
    message: string,
    status: number,
    errors?: Record<string, string[]>,
    responseBody?: unknown
  ) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.errors = errors
    this.responseBody = responseBody
  }
}

/**
 * Performs an authenticated fetch applying the same auth headers as
 * {@link apiClient} (OIDC `Authorization: Bearer` or API-key
 * `X-ControlPlane-Key`). Returns the raw Response for non-JSON payloads
 * (text logs, gzipped downloads) and throws {@link ApiError} on non-OK
 * responses. Callers own the returned body stream.
 *
 * NOTE: plain `<a href>`/`window.open` navigations to API endpoints do NOT
 * carry these headers and 401 whenever AUTH_BYPASS=false — always route
 * API payloads through this helper.
 */
export async function apiFetchRaw(
  endpoint: string,
  options: RequestInit = {}
): Promise<Response> {
  const url = buildApiUrl(endpoint)
  const headers = buildAuthHeaders(options)

  const response = await fetch(url, {
    ...options,
    headers,
  })

  if (!response.ok) {
    await throwApiError(response)
  }

  return response
}

export async function apiClient<T>(
  endpoint: string,
  options: RequestInit = {}
): Promise<T> {
  const url = buildApiUrl(endpoint)

  const headers = buildAuthHeaders(options)

  if (!headers.has('Content-Type') && !(options.body instanceof FormData)) {
    headers.set('Content-Type', 'application/json')
  }

  const response = await fetch(url, {
    ...options,
    headers,
  })

  if (!response.ok) {
    await throwApiError(response)
  }

  if (response.status === 204) {
    return null as unknown as T
  }

  return response.json()
}

function buildApiUrl(endpoint: string): string {
  const baseUrl = import.meta.env.VITE_API_URL || ''
  const cleanEndpoint = endpoint.startsWith('/') ? endpoint : `/${endpoint}`
  return `${baseUrl}${cleanEndpoint}`
}

function buildAuthHeaders(options: RequestInit): Headers {
  const headers = new Headers(options.headers || {})

  const authMode = getActiveAuthMode()

  if (authMode === 'oidc') {
    const token = getAuthTokenFn ? getAuthTokenFn() : null
    if (token && !headers.has('Authorization')) {
      headers.set('Authorization', `Bearer ${token}`)
    }
  } else {
    // API Key Mode
    const apiKey = getApiKey()
    if (apiKey && !headers.has('X-ControlPlane-Key')) {
      headers.set('X-ControlPlane-Key', apiKey)
    }
  }

  return headers
}

async function throwApiError(response: Response): Promise<never> {
  let errorData: ApiErrorResponse = {}
  try {
    errorData = await response.json()
  } catch {
    errorData = { message: response.statusText }
  }

  const message =
    errorData.errorMessage ||
    errorData.message ||
    errorData.detail ||
    errorData.error ||
    (errorData.errors
      ? Object.values(errorData.errors).flat().join(' ')
      : errorData.title || `HTTP error ${response.status}`)

  throw new ApiError(message, response.status, errorData.errors, errorData)
}
