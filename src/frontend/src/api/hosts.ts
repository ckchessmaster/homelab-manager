import { apiClient } from './client'
import type { HostAuthHealthDto } from './agents'

export interface ProxmoxTarget {
  node: string
  vmid: number
  instanceId?: string | null
  /**
   * Live guest power status from the Proxmox VE cluster snapshot
   * ('running' | 'stopped' | 'paused' | ...). Populated for managed
   * Proxmox guests even when `vitals` is null (stopped guests have no
   * telemetry), so the UI can offer power actions on offline guests.
   */
  status?: string | null
}

export interface IdracTarget {
  ipAddress: string
}

export interface UnifiPortTarget {
  switchMac: string
  portNumber: number
}

export interface AgentState {
  installed: boolean
  version?: string | null
  lastSeenAt?: string | null
  pendingReboot: boolean
  upgradablePackagesCount: number
  isOnline?: boolean
}

export interface KubernetesTarget {
  clusterId?: string | null
  nodeName?: string | null
}

export interface HypervisorHostSummary {
  hostId: string
  hostname: string
  friendlyName?: string | null
  nodeName?: string | null
}

export interface HostedVmSummary {
  hostId: string
  hostname: string
  friendlyName?: string | null
  vmid: number
  targetType: string
  isOnline: boolean
  vitals?: HostVitals | null
}

export type HardwareHealthStatus = 'Ok' | 'Warning' | 'Critical' | 'Unknown'

export interface HostGpuVitals {
  index: number
  name: string
  vendor?: string | null
  utilizationPct?: number | null
  memoryUsedMB?: number | null
  memoryTotalMB?: number | null
  temperatureCelsius?: number | null
  powerDrawWatts?: number | null
}

export interface HostVitals {
  cpuUsagePct?: number | null
  memoryUsagePct?: number | null
  diskFreePct?: number | null
  temperatureCelsius?: number | null
  powerWatts?: number | null
  uptimeSeconds?: number | null
  powerState?: string | null
  healthStatus?: string | null
  source?: string | null
  hardwareHealth?: HardwareHealthStatus | null
  hardwareAlerts?: string[] | null
  gpuUsagePct?: number | null
  gpuMemoryUsagePct?: number | null
  gpuTemperatureCelsius?: number | null
  gpus?: HostGpuVitals[] | null
}

export interface Host {
  id: string
  hostname: string
  friendlyName?: string | null
  ipAddress: string
  osFamily: string
  targetType: string
  proxmox?: ProxmoxTarget | null
  proxmoxInstanceId?: string | null
  kubernetes?: KubernetesTarget | null
  k8sClusterId?: string | null
  k8sNodeName?: string | null
  idrac?: IdracTarget | null
  idracIp?: string | null
  networkPort?: UnifiPortTarget | null
  agent: AgentState
  createdAt: string
  updatedAt: string
  hypervisor?: HypervisorHostSummary | null
  hostedVms?: HostedVmSummary[] | null
  vitals?: HostVitals | null
  detectedIps?: string[] | null
  hardwareHealth?: HardwareHealthStatus | null
  hardwareAlerts?: string[] | null
  windowsLicense?: WindowsLicenseSummary | null
}

export interface CreateHostPayload {
  hostname: string
  friendlyName?: string
  ipAddress: string
  osFamily: string
  targetType: string
  proxmoxNode?: string
  proxmoxVmid?: number
  proxmoxInstanceId?: string
  k8sClusterId?: string
  k8sNodeName?: string
  idracIp?: string
  unifiSwitchMac?: string
  unifiSwitchPort?: number
}

export interface UpdateHostPayload {
  hostname?: string
  friendlyName?: string
  ipAddress?: string
  osFamily?: string
  targetType?: string
  proxmoxNode?: string
  proxmoxVmid?: number
  proxmoxInstanceId?: string
  k8sClusterId?: string
  k8sNodeName?: string
  idracIp?: string
  unifiSwitchMac?: string
  unifiSwitchPort?: number
  pendingReboot?: boolean
}

export interface HostFilterParams {
  osFamily?: string
  targetType?: string
  pendingReboot?: boolean
  hasUpdates?: boolean
  search?: string
}

export interface ProxmoxProbePayload {
  baseUrl: string
  apiTokenId: string
  apiTokenSecret: string
  allowSelfSignedCert?: boolean
}

export interface ProxmoxNodeSummary {
  node: string
  status: string
  cpu?: number | null
  maxCpu?: number | null
  memory?: number | null
  maxMemory?: number | null
  uptime?: number | null
}

export interface ProxmoxProbeResult {
  success: boolean
  version?: string | null
  release?: string | null
  repoid?: string | null
  nodes?: ProxmoxNodeSummary[] | null
  errorMessage?: string | null
}

export async function fetchHosts(params?: HostFilterParams): Promise<Host[]> {
  const query = new URLSearchParams()
  if (params?.osFamily) query.set('osFamily', params.osFamily)
  if (params?.targetType) query.set('targetType', params.targetType)
  if (params?.pendingReboot !== undefined) query.set('pendingReboot', String(params.pendingReboot))
  if (params?.hasUpdates !== undefined) query.set('hasUpdates', String(params.hasUpdates))
  if (params?.search) query.set('search', params.search)

  const queryString = query.toString()
  const endpoint = `/api/v1/hosts${queryString ? `?${queryString}` : ''}`
  return apiClient<Host[]>(endpoint)
}

export async function fetchHostById(id: string): Promise<Host> {
  return apiClient<Host>(`/api/v1/hosts/${id}`)
}

export async function createHost(payload: CreateHostPayload): Promise<Host> {
  return apiClient<Host>('/api/v1/hosts', {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}

export async function updateHost(id: string, payload: UpdateHostPayload): Promise<Host> {
  return apiClient<Host>(`/api/v1/hosts/${id}`, {
    method: 'PUT',
    body: JSON.stringify(payload),
  })
}

export async function deleteHost(id: string): Promise<void> {
  return apiClient<void>(`/api/v1/hosts/${id}`, {
    method: 'DELETE',
  })
}

export interface ProxmoxInstanceDto {
  id: string
  name: string
  baseUrl: string
  apiTokenId: string
  apiTokenSecretMasked: string
  hasSecret: boolean
  allowSelfSignedCert: boolean
  taskPollTimeoutSeconds: number
  taskPollIntervalMilliseconds: number
  updatedAt?: string | null
}

export interface SaveProxmoxInstancePayload {
  id?: string
  name: string
  baseUrl: string
  apiTokenId: string
  apiTokenSecret?: string
  allowSelfSignedCert?: boolean
  taskPollTimeoutSeconds?: number
  taskPollIntervalMilliseconds?: number
}

export async function probeProxmox(payload: ProxmoxProbePayload): Promise<ProxmoxProbeResult> {
  return apiClient<ProxmoxProbeResult>('/api/v1/adapters/proxmox/test-connection', {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}

export async function fetchProxmoxInstances(): Promise<ProxmoxInstanceDto[]> {
  return apiClient<ProxmoxInstanceDto[]>('/api/v1/adapters/proxmox/instances')
}

export async function fetchProxmoxInstance(id: string): Promise<ProxmoxInstanceDto> {
  return apiClient<ProxmoxInstanceDto>(`/api/v1/adapters/proxmox/instances/${encodeURIComponent(id)}`)
}

export async function saveProxmoxInstance(payload: SaveProxmoxInstancePayload): Promise<ProxmoxInstanceDto> {
  return apiClient<ProxmoxInstanceDto>('/api/v1/adapters/proxmox/instances', {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}

export async function deleteProxmoxInstance(id: string): Promise<{ success: boolean; id: string }> {
  return apiClient<{ success: boolean; id: string }>(`/api/v1/adapters/proxmox/instances/${encodeURIComponent(id)}`, {
    method: 'DELETE',
  })
}

export async function testProxmoxInstanceConnection(id: string): Promise<ProxmoxProbeResult> {
  return apiClient<ProxmoxProbeResult>(`/api/v1/adapters/proxmox/instances/${encodeURIComponent(id)}/test-connection`, {
    method: 'POST',
  })
}

// ---------------------------------------------------------------------------
// Proxmox VE guest power management (QEMU VMs & LXC containers)
// ---------------------------------------------------------------------------

export type ProxmoxPowerAction = 'start' | 'shutdown' | 'reboot' | 'stop' | 'reset'

export interface ProxmoxPowerActionResponse {
  hostId: string
  hostname: string
  node: string
  vmid: number
  vmType: string
  action: string
  upid: string
  initiatedBy: string
  message: string
}

export interface ProxmoxTaskStatusDto {
  upid: string
  node: string
  status: string
  exitStatus?: string | null
  isStopped: boolean
  isSuccess: boolean
  hasWarnings: boolean
  type?: string | null
  user?: string | null
  startTime?: number | null
}

/** True for managed Proxmox VE guests (QEMU VMs & LXC), never physical hypervisor nodes. */
export function isProxmoxGuest(h: Host): boolean {
  return Boolean(
    h.proxmox &&
      h.proxmox.vmid > 0 &&
      h.targetType !== 'proxmox_node' &&
      h.targetType !== 'hypervisor'
  )
}

/** True when the managed Proxmox guest is an LXC container (hard reset is QEMU-only). */
export function isProxmoxLxc(h: Host): boolean {
  return h.targetType?.toLowerCase() === 'proxmox_lxc'
}

/** True when the guest's live Proxmox status indicates it is powered off. */
export function isProxmoxGuestStopped(h: Host): boolean {
  return isProxmoxGuest(h) && h.proxmox?.status?.toLowerCase() === 'stopped'
}

export async function executeProxmoxPowerAction(
  hostId: string,
  action: ProxmoxPowerAction
): Promise<ProxmoxPowerActionResponse> {
  return apiClient<ProxmoxPowerActionResponse>(`/api/v1/hosts/${hostId}/proxmox/power`, {
    method: 'POST',
    body: JSON.stringify({ action }),
  })
}

export async function fetchProxmoxTaskStatus(
  hostId: string,
  upid: string,
  signal?: AbortSignal
): Promise<ProxmoxTaskStatusDto> {
  return apiClient<ProxmoxTaskStatusDto>(
    `/api/v1/hosts/${hostId}/proxmox/tasks/${encodeURIComponent(upid)}`,
    { signal }
  )
}

export type AdoptionStepStatus = 'Pending' | 'Running' | 'Completed' | 'Failed'

export interface AdoptionStepEvent {
  stepKey: string
  stepTitle: string
  status: AdoptionStepStatus
  message?: string | null
  timestamp: string
}

export interface AdoptNodePayload {
  hostId?: string | null
  hostname?: string | null
  targetHost: string
  port?: number
  username?: string
  password?: string | null
  privateKey?: string | null
  hubUrl?: string | null
  insecure?: boolean
}

export interface NodeAdoptionResponse {
  hostId: string
  success: boolean
  message: string
  steps: AdoptionStepEvent[]
}

export interface BatchAdoptHostItem {
  hostId: string
  targetHost: string
  hostname?: string
}

export interface BatchAdoptNodesPayload {
  hosts: BatchAdoptHostItem[]
  port?: number
  username?: string
  password?: string | null
  privateKey?: string | null
  hubUrl?: string | null
  insecure?: boolean
}

export interface BatchAdoptItemResult {
  hostId: string
  hostname: string
  success: boolean
  message: string
}

export interface BatchAdoptNodesResponse {
  totalRequested: number
  succeededCount: number
  failedCount: number
  results: BatchAdoptItemResult[]
}

export async function adoptNode(payload: AdoptNodePayload): Promise<NodeAdoptionResponse> {
  const endpoint = payload.hostId ? `/api/v1/hosts/${payload.hostId}/adopt` : '/api/v1/hosts/adopt'
  return apiClient<NodeAdoptionResponse>(endpoint, {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}

export async function adoptNodesBatch(payload: BatchAdoptNodesPayload): Promise<BatchAdoptNodesResponse> {
  return apiClient<BatchAdoptNodesResponse>('/api/v1/hosts/adopt-batch', {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}


export interface CorrelatedVm {
  vmid: number
  name: string
  type: string
  status: string
  hostId?: string | null
  hostname?: string | null
  ipAddress?: string | null
  isAgentOnline: boolean
  k8sClusterId?: string | null
  k8sNodeName?: string | null
}

export interface CorrelatedHypervisor {
  hostId?: string | null
  hostname: string
  friendlyName?: string | null
  proxmoxNode: string
  instanceId?: string | null
  isOnline: boolean
}

export interface CorrelatedKubernetes {
  clusterId: string
  nodeName: string
  roles: string[]
  isReady: boolean
  runningPodsCount: number
}

export interface HostCorrelation {
  hostId: string
  hostname: string
  isHypervisor: boolean
  hypervisorNode?: string | null
  hostedVms: CorrelatedVm[]
  isVm: boolean
  hypervisor?: CorrelatedHypervisor | null
  isKubernetesNode: boolean
  kubernetes?: CorrelatedKubernetes | null
}

export interface KubernetesClusterImpact {
  clusterId: string
  nodeName: string
  isControlPlane: boolean
  isOnlyControlPlane: boolean
  totalNodes: number
  readyNodes: number
  runningPodsCount: number
  quorumAtRisk: boolean
  summary: string
}

export interface HostRebootImpact {
  hostId: string
  hostname: string
  isHypervisor: boolean
  hypervisorNode?: string | null
  affectedRunningVms: CorrelatedVm[]
  isKubernetesNode: boolean
  kubernetesImpact?: KubernetesClusterImpact | null
  hasWarnings: boolean
  requiresConfirmation: boolean
  warningMessages: string[]
}

export interface RebootHostResponse {
  jobId: string
  hostId: string
  pipelineId?: string
  status: string
  message: string
}

export interface SyncCorrelationResult {
  success: boolean
  correlatedKubernetesNodes: number
  correlatedProxmoxHosts: number
  totalHostsUpdated: number
  messages: string[]
}

export async function syncHostCorrelations(): Promise<SyncCorrelationResult> {
  return apiClient<SyncCorrelationResult>('/api/v1/hosts/sync-correlation', {
    method: 'POST',
  })
}

export async function fetchHostRebootImpact(id: string): Promise<HostRebootImpact> {
  return apiClient<HostRebootImpact>(`/api/v1/hosts/${id}/reboot-impact`)
}

export async function fetchHostCorrelation(id: string): Promise<HostCorrelation> {
  return apiClient<HostCorrelation>(`/api/v1/hosts/${id}/correlation`)
}

export async function rebootHost(hostId: string, pipelineId?: string, force = false): Promise<RebootHostResponse> {
  return apiClient<RebootHostResponse>(`/api/v1/hosts/${hostId}/reboot`, {
    method: 'POST',
    body: JSON.stringify({ pipelineId, force }),
  })
}

export async function fetchHostVitals(hostId: string): Promise<HostVitals> {
  return apiClient<HostVitals>(`/api/v1/hosts/${hostId}/vitals`)
}

export function isBaremetalHost(h: Host): boolean {
  const isPhysicalTarget =
    h.targetType === 'baremetal' ||
    h.targetType === 'physical' ||
    h.targetType === 'proxmox_node' ||
    h.targetType === 'hypervisor'
  const isNotGuestVm = !h.proxmox || h.proxmox.vmid <= 0
  return isPhysicalTarget && isNotGuestVm
}

export function isProxmoxHost(h: Host): boolean {
  return Boolean(h.proxmox || h.targetType?.startsWith('proxmox') || h.proxmoxInstanceId)
}

export function isKubernetesHost(h: Host): boolean {
  return Boolean(
    h.kubernetes?.clusterId ||
    h.kubernetes?.nodeName ||
    h.k8sClusterId ||
    h.k8sNodeName ||
    h.targetType?.includes('k8s') ||
    h.targetType?.includes('kubernetes')
  )
}

export interface PhysicalDisk {
  deviceId: string
  name?: string | null
  model?: string | null
  serialNumber?: string | null
  mediaType: string
  sizeBytes: number
  status: HardwareHealthStatus
  wearOutPercentage?: number | null
  temperatureCelsius?: number | null
  slotLocation?: string | null
  smartHealthStatus?: string | null
  attributes?: Record<string, string> | null
}

export interface StorageController {
  id: string
  name: string
  status: HardwareHealthStatus
  model?: string | null
  firmwareVersion?: string | null
  batteryBackupHealthy?: boolean | null
}

export interface PowerSupply {
  id: string
  name?: string | null
  status: HardwareHealthStatus
  inputWatts?: number | null
  outputWatts?: number | null
  lineInputVoltage?: number | null
  redundancyHealthy: boolean
}

export interface MemoryModule {
  slotLocation: string
  sizeBytes: number
  speedMhz?: string | null
  status: HardwareHealthStatus
  correctableEccErrors?: number | null
  uncorrectableEccErrors?: number | null
}

export interface ZfsPoolHealth {
  poolName: string
  state: string
  sizeBytes: number
  allocatedBytes: number
  freeBytes: number
  fragmentation?: string | null
  healthDetails?: string | null
}

export interface GpuDevice {
  deviceId: string
  name: string
  vendor?: string | null
  pciBusId?: string | null
  driver?: string | null
  driverVersion?: string | null
  serialNumber?: string | null
  vramTotalMB?: number | null
  vramUsedMB?: number | null
  utilizationPct?: number | null
  temperatureCelsius?: number | null
  powerDrawWatts?: number | null
  powerLimitWatts?: number | null
  fanSpeedPct?: number | null
  status: HardwareHealthStatus
  isPassthrough?: boolean
  slotLocation?: string | null
  source?: string | null
  attributes?: Record<string, string> | null
}

export interface HostHardwareInventory {
  hostId: string
  collectedAt: string
  overallHealth: HardwareHealthStatus
  healthAlerts: string[]
  disks: PhysicalDisk[]
  controllers: StorageController[]
  powerSupplies: PowerSupply[]
  memoryModules: MemoryModule[]
  zfsPools?: ZfsPoolHealth[] | null
  source?: string | null
  gpus?: GpuDevice[] | null
}

export interface HardwareThresholds {
  minSsdWearOutPct: number
  criticalSsdWearOutPct: number
  maxDiskTemperatureCelsius: number
  criticalDiskTemperatureCelsius: number
  alertOnPsuRedundancyLost: boolean
  alertOnEccErrors: boolean
  maxGpuTemperatureCelsius?: number
  criticalGpuTemperatureCelsius?: number
}

export async function fetchHostHardware(hostId: string, forceRefresh = false): Promise<HostHardwareInventory> {
  const query = forceRefresh ? '?forceRefresh=true' : ''
  return apiClient<HostHardwareInventory>(`/api/v1/hosts/${hostId}/hardware${query}`)
}

export async function triggerHardwareScan(hostId: string): Promise<HostHardwareInventory> {
  return apiClient<HostHardwareInventory>(`/api/v1/hosts/${hostId}/hardware/scan`, {
    method: 'POST',
  })
}

export async function fetchHardwareThresholds(): Promise<HardwareThresholds> {
  return apiClient<HardwareThresholds>('/api/v1/system/settings/hardware-thresholds')
}

export async function updateHardwareThresholds(thresholds: HardwareThresholds): Promise<HardwareThresholds> {
  return apiClient<HardwareThresholds>('/api/v1/system/settings/hardware-thresholds', {
    method: 'PUT',
    body: JSON.stringify(thresholds),
  })
}

export interface WindowsLicenseSummary {
  isEvaluation: boolean
  edition: string
  description?: string | null
  licenseStatus: string
  gracePeriodMinutes: number
  daysRemaining: number
  hoursRemaining: number
  expirationDate?: string | null
  /**
   * Null when Windows CIM did not report a rearm count (property null, or the
   * SoftwareLicensingService query failed). Distinct from a verified 0, which
   * means the evaluation rearm budget is exhausted.
   */
  rearmsRemaining: number | null
  error?: string | null
  partialProductKey?: string | null
  isExpiringSoon: boolean
  isCritical: boolean
  collectedAt: string
}

export interface RearmWindowsLicenseResponse {
  success: boolean
  message: string
  jobId?: string | null
  rearmsRemaining?: number | null
  daysRemaining?: number | null
}

export async function getWindowsLicense(hostId: string, refresh = false): Promise<WindowsLicenseSummary | null> {
  const query = refresh ? '?refresh=true' : ''
  return apiClient<WindowsLicenseSummary | null>(`/api/v1/hosts/${hostId}/windows-license${query}`)
}

export async function rearmWindowsLicense(hostId: string, rebootAfter = false): Promise<RearmWindowsLicenseResponse> {
  return apiClient<RearmWindowsLicenseResponse>(`/api/v1/hosts/${hostId}/windows-license/rearm`, {
    method: 'POST',
    body: JSON.stringify({ rebootAfter }),
  })
}

// ---------------------------------------------------------------------------
// Host auth health + token lifecycle (Viewer reads; Admin mutations)
// ---------------------------------------------------------------------------

/** Single-host auth health: the fleet DTO plus a remediation hint. */
export interface HostAuthHealthDetailDto extends HostAuthHealthDto {
  /** Server-suggested remediation when a mismatch/stale token is detected. */
  remediation: string | null
  /**
   * Live agent WebSocket session connect time (from AgentConnectionManager at
   * request time). Strictly increases when the agent reconnects — used to
   * verify reconnection for hosts already on HostToken before a re-migration.
   */
  agentConnectedAt?: string | null
  /**
   * Live agent WS session id — the agent generates a fresh one per session,
   * so a change proves the agent actually reconnected after token staging.
   */
  agentSessionId?: string | null
}

export async function fetchHostAuthHealth(
  hostId: string,
  signal?: AbortSignal
): Promise<HostAuthHealthDetailDto> {
  return apiClient<HostAuthHealthDetailDto>(`/api/v1/hosts/${hostId}/auth-health`, { signal })
}

export interface RotateHostAuthTokenRequest {
  /** Revoke the previously issued token immediately after rotation. */
  revokeExisting?: boolean
}

export interface RotateHostAuthTokenResponse {
  /** ONE-TIME secret — displayed once at rotation time, never retrievable later. */
  token: string
  tokenPrefix: string
  issuedAt: string
  /** Ready-to-run Windows installer/service command embedding the new token. */
  windowsCommand: string
  /** Ready-to-run Linux installer/service command embedding the new token. */
  linuxCommand: string
}

/** Rotates the host token (Admin). Response is served with Cache-Control: no-store. */
export async function rotateHostAuthToken(
  hostId: string,
  revokeExisting = false
): Promise<RotateHostAuthTokenResponse> {
  return apiClient<RotateHostAuthTokenResponse>(
    `/api/v1/hosts/${hostId}/auth-token/rotate`,
    {
      method: 'POST',
      body: JSON.stringify({ revokeExisting } satisfies RotateHostAuthTokenRequest),
    }
  )
}

export interface RevokeHostAuthTokenResponse {
  revoked: boolean
  message: string
}

/** Revokes the host's current token (Admin); the agent must re-adopt afterwards. */
export async function revokeHostAuthToken(hostId: string): Promise<RevokeHostAuthTokenResponse> {
  return apiClient<RevokeHostAuthTokenResponse>(
    `/api/v1/hosts/${hostId}/auth-token/revoke`,
    { method: 'POST' }
  )
}

export interface EnrollHostTokenViaAgentRequest {
  /** Revoke the previously issued token immediately after enrollment. */
  revokeExisting?: boolean
  /** Acknowledge that the raw token will be sent over a legacy GUID WebSocket session. */
  acknowledgeLegacyWsRisk?: boolean
}

export interface EnrollHostTokenViaAgentResponse {
  enrolled: boolean
  staged: boolean
  tokenPrefix: string
  issuedAt: string
  previousTokenRetained: boolean
  message: string
}

/** Enrolls a fresh token remotely via the agent WebSocket (Admin). Raw token is NEVER returned. */
export async function enrollHostTokenViaAgent(
  hostId: string,
  request: EnrollHostTokenViaAgentRequest
): Promise<EnrollHostTokenViaAgentResponse> {
  return apiClient<EnrollHostTokenViaAgentResponse>(
    `/api/v1/hosts/${hostId}/auth-token/enroll-via-agent`,
    {
      method: 'POST',
      body: JSON.stringify(request),
    }
  )
}

export interface ReAdoptHostResponse {
  hostId: string
  reAdopted: boolean
  /** Human-readable, ordered remediation steps executed server-side. */
  steps: string[]
  message: string
}

/**
 * Body for POST /api/v1/hosts/{hostId}/re-adopt — mirrors the backend
 * `AdoptNodeRequest` record. The endpoint requires a reachable `targetHost`
 * plus SSH/WinRM credentials (password and/or private key); the server
 * injects a freshly minted per-host token during the adoption run.
 */
export interface ReAdoptHostRequest {
  hostId?: string
  hostname?: string | null
  /** REQUIRED — IP or hostname reachable over SSH/WinRM. */
  targetHost: string
  /** SSH/WinRM port (defaults to 22 server-side). */
  port?: number
  /** SSH username (defaults to "root" server-side). */
  username?: string
  password?: string | null
  privateKey?: string | null
  /** Agent hub WebSocket URL (e.g. wss://controlplane.example.com/agent-hub). */
  hubUrl?: string | null
  /** Allow self-signed TLS certificates (defaults to false server-side). */
  insecure?: boolean
}

/**
 * Re-runs host adoption over SSH/WinRM to repair a stale/revoked agent
 * identity (Admin). The full AdoptNodeRequest-shaped body is REQUIRED —
 * the backend rejects a bodyless call with 400.
 */
export async function reAdoptHost(
  hostId: string,
  request: ReAdoptHostRequest
): Promise<ReAdoptHostResponse> {
  return apiClient<ReAdoptHostResponse>(`/api/v1/hosts/${hostId}/re-adopt`, {
    method: 'POST',
    body: JSON.stringify({ ...request, hostId: request.hostId ?? hostId }),
  })
}


