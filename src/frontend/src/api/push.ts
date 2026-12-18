import { apiClient } from './client'

export interface VapidPublicKeyResponse {
  enabled: boolean
  publicKey: string
}

export interface PushSubscriptionDto {
  id: string
  userId: string
  userName: string
  deviceLabel: string
  endpoint: string
  notifyWorkflowApproval: boolean
  notifyWorkflowFailed: boolean
  notifyHostOffline: boolean
  notifyWorkflowCompleted: boolean
  notifySecurityAlerts: boolean
  createdAt: string
  lastUsedAt?: string | null
  failureCount: number
}

export interface UpsertPushSubscriptionRequest {
  endpoint: string
  p256dh: string
  auth: string
  deviceLabel?: string
  notifyWorkflowApproval?: boolean
  notifyWorkflowFailed?: boolean
  notifyHostOffline?: boolean
  notifyWorkflowCompleted?: boolean
  notifySecurityAlerts?: boolean
}

export interface UpdatePushPreferencesRequest {
  deviceLabel?: string
  notifyWorkflowApproval: boolean
  notifyWorkflowFailed: boolean
  notifyHostOffline: boolean
  notifyWorkflowCompleted: boolean
  notifySecurityAlerts: boolean
}

export interface SendTestPushResponse {
  delivered: boolean
  statusCode: number
  message: string
}

export function fetchVapidPublicKey(): Promise<VapidPublicKeyResponse> {
  return apiClient<VapidPublicKeyResponse>('/api/v1/push/vapid-public-key')
}

export function listPushSubscriptions(): Promise<PushSubscriptionDto[]> {
  return apiClient<PushSubscriptionDto[]>('/api/v1/push/subscriptions')
}

export function upsertPushSubscription(
  payload: UpsertPushSubscriptionRequest
): Promise<PushSubscriptionDto> {
  return apiClient<PushSubscriptionDto>('/api/v1/push/subscriptions', {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}

export function updatePushSubscriptionPreferences(
  id: string,
  payload: UpdatePushPreferencesRequest
): Promise<PushSubscriptionDto> {
  return apiClient<PushSubscriptionDto>(`/api/v1/push/subscriptions/${id}/preferences`, {
    method: 'PUT',
    body: JSON.stringify(payload),
  })
}

export function deletePushSubscription(id: string): Promise<void> {
  return apiClient<void>(`/api/v1/push/subscriptions/${id}`, {
    method: 'DELETE',
  })
}

export function sendTestPushNotification(id: string): Promise<SendTestPushResponse> {
  return apiClient<SendTestPushResponse>(`/api/v1/push/subscriptions/${id}/test`, {
    method: 'POST',
  })
}
