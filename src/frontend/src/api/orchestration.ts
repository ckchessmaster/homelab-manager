import { apiClient } from './client'

// ---------------------------------------------------------------------------
// Global Orchestration Settings — typed REST client (contract: /api/v1/orchestration)
// RBAC: GET requires Viewer; PUT requires Admin.
// ---------------------------------------------------------------------------

export interface OrchestrationSettingsDto {
  upgradeTimeoutMinutes: number
  minUpgradeTimeoutMinutes: number
  maxUpgradeTimeoutMinutes: number
}

export interface UpdateOrchestrationSettingsRequest {
  upgradeTimeoutMinutes: number
}

export async function fetchOrchestrationSettings(): Promise<OrchestrationSettingsDto> {
  return apiClient<OrchestrationSettingsDto>('/api/v1/orchestration/settings')
}

export async function updateOrchestrationSettings(
  request: UpdateOrchestrationSettingsRequest
): Promise<OrchestrationSettingsDto> {
  return apiClient<OrchestrationSettingsDto>('/api/v1/orchestration/settings', {
    method: 'PUT',
    body: JSON.stringify(request),
  })
}