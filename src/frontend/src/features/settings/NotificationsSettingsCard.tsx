import { useCallback, useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  Bell,
  BellOff,
  CheckCircle2,
  Download,
  RefreshCw,
  Send,
  Smartphone,
  Trash2,
  AlertTriangle,
  Info,
} from 'lucide-react'
import {
  deletePushSubscription,
  fetchVapidPublicKey,
  listPushSubscriptions,
  sendTestPushNotification,
  updatePushSubscriptionPreferences,
  upsertPushSubscription,
  type PushSubscriptionDto,
  type SendTestPushResponse,
} from '../../api/push'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { usePwa } from '../pwa/usePwa'

export function urlBase64ToUint8Array(base64String: string): Uint8Array<ArrayBuffer> {
  const padding = '='.repeat((4 - (base64String.length % 4)) % 4)
  const base64 = (base64String + padding).replace(/-/g, '+').replace(/_/g, '/')
  const rawData = window.atob(base64)
  const buffer = new ArrayBuffer(rawData.length)
  const outputArray = new Uint8Array(buffer)
  for (let i = 0; i < rawData.length; i++) {
    outputArray[i] = rawData.charCodeAt(i)
  }
  return outputArray
}

function arrayBufferToBase64Url(buffer: ArrayBuffer | null): string {
  if (!buffer) return ''
  const bytes = new Uint8Array(buffer)
  let binary = ''
  for (let i = 0; i < bytes.byteLength; i++) {
    binary += String.fromCharCode(bytes[i])
  }
  return window
    .btoa(binary)
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/g, '')
}

function inferDeviceLabel(): string {
  if (typeof navigator === 'undefined') return 'Mobile Device'
  const ua = navigator.userAgent || ''
  const os = /iPhone/i.test(ua)
    ? 'iPhone'
    : /iPad/i.test(ua)
    ? 'iPad'
    : /Android/i.test(ua)
    ? 'Android'
    : /Mac/i.test(ua)
    ? 'macOS'
    : /Windows/i.test(ua)
    ? 'Windows'
    : /Linux/i.test(ua)
    ? 'Linux'
    : 'Device'

  const browser = /CriOS|Chrome/i.test(ua) && !/Edg/i.test(ua)
    ? 'Chrome'
    : /Safari/i.test(ua) && !/Chrome|CriOS/i.test(ua)
    ? 'Safari'
    : /Firefox/i.test(ua)
    ? 'Firefox'
    : /Edg/i.test(ua)
    ? 'Edge'
    : 'PWA'

  return `${os} (${browser})`
}

interface EventPrefMeta {
  key:
    | 'notifyWorkflowApproval'
    | 'notifyWorkflowFailed'
    | 'notifyHostOffline'
    | 'notifyWorkflowCompleted'
    | 'notifySecurityAlerts'
  label: string
  description: string
}

const EVENT_PREFS: EventPrefMeta[] = [
  {
    key: 'notifyWorkflowApproval',
    label: 'Workflow Reboot Approvals',
    description: 'Urgent alert when a rolling upgrade pauses at an operator approval gate.',
  },
  {
    key: 'notifyWorkflowFailed',
    label: 'Workflow Failures & Rollbacks',
    description: 'Alert when an upgrade pipeline fails or automatically rolls back.',
  },
  {
    key: 'notifyHostOffline',
    label: 'Unexpected Host Offline',
    description: 'Alert if a node agent stops sending heartbeats (>60s) outside planned reboots.',
  },
  {
    key: 'notifyWorkflowCompleted',
    label: 'Workflow Completions',
    description: 'Confirmation notification when an update workflow finishes cleanly.',
  },
  {
    key: 'notifySecurityAlerts',
    label: 'Critical Security Findings',
    description: 'Push alert when the security audit engine detects a new Critical or High severity vulnerability.',
  },
]

export function NotificationsSettingsCard() {
  const queryClient = useQueryClient()
  const {
    isStandalone,
    isIos,
    canPromptInstall,
    promptInstall,
    openInstallModal,
    checkForUpdates,
    swRegistration,
  } = usePwa()

  const [updateCheckStatus, setUpdateCheckStatus] = useState<string | null>(null)
  const [isCheckingUpdates, setIsCheckingUpdates] = useState(false)
  const [currentEndpoint, setCurrentEndpoint] = useState<string | null>(null)
  const [permissionState, setPermissionState] = useState<NotificationPermission>(() =>
    typeof window !== 'undefined' && 'Notification' in window ? Notification.permission : 'default'
  )
  const [actionError, setActionError] = useState<string | null>(null)
  const [testResults, setTestResults] = useState<Record<string, SendTestPushResponse>>({})
  const [testingId, setTestingId] = useState<string | null>(null)

  const isPushSupported =
    typeof window !== 'undefined' &&
    'Notification' in window &&
    'PushManager' in window &&
    'serviceWorker' in navigator

  const { data: vapidInfo } = useQuery({
    queryKey: ['push', 'vapid-public-key'],
    queryFn: fetchVapidPublicKey,
    staleTime: 60000,
  })

  const { data: subscriptions = [], isLoading: isLoadingSubs } = useQuery({
    queryKey: ['push', 'subscriptions'],
    queryFn: listPushSubscriptions,
  })

  const syncCurrentSubscription = useCallback(async () => {
    if (!isPushSupported) return
    try {
      const reg = swRegistration || (await navigator.serviceWorker.getRegistration('/'))
      const sub = await reg?.pushManager.getSubscription()
      setCurrentEndpoint(sub?.endpoint ?? null)
    } catch {
      setCurrentEndpoint(null)
    }
  }, [isPushSupported, swRegistration])

  useEffect(() => {
    void syncCurrentSubscription()
  }, [syncCurrentSubscription])

  const activeDeviceSubscription: PushSubscriptionDto | undefined = currentEndpoint
    ? subscriptions.find((s) => s.endpoint === currentEndpoint)
    : undefined

  const subscribeMutation = useMutation({
    mutationFn: async () => {
      setActionError(null)
      if (!isPushSupported) {
        throw new Error('Web Push is not supported in this browser.')
      }

      const keyData = vapidInfo || (await fetchVapidPublicKey())
      if (!keyData.enabled || !keyData.publicKey) {
        throw new Error('Push notifications are disabled on the ControlPlane server.')
      }

      const permission = await Notification.requestPermission()
      setPermissionState(permission)
      if (permission !== 'granted') {
        throw new Error('Notification permission was not granted.')
      }

      const reg = swRegistration || (await navigator.serviceWorker.ready)
      let browserSub = await reg.pushManager.getSubscription()
      if (!browserSub) {
        browserSub = await reg.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: urlBase64ToUint8Array(keyData.publicKey),
        })
      }

      const json = browserSub.toJSON()
      const p256dh = json.keys?.p256dh || arrayBufferToBase64Url(browserSub.getKey('p256dh'))
      const auth = json.keys?.auth || arrayBufferToBase64Url(browserSub.getKey('auth'))

      if (!p256dh || !auth) {
        throw new Error('Browser did not return Web Push encryption keys.')
      }

      const saved = await upsertPushSubscription({
        endpoint: browserSub.endpoint,
        p256dh,
        auth,
        deviceLabel: inferDeviceLabel(),
      })

      setCurrentEndpoint(saved.endpoint)
      return saved
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['push', 'subscriptions'] })
    },
    onError: (err) => {
      setActionError(err instanceof Error ? err.message : 'Failed to enable push notifications.')
    },
  })

  const unsubscribeThisDeviceMutation = useMutation({
    mutationFn: async () => {
      setActionError(null)
      const reg = swRegistration || (await navigator.serviceWorker.getRegistration('/'))
      const browserSub = await reg?.pushManager.getSubscription()
      const endpoint = browserSub?.endpoint || currentEndpoint

      if (browserSub) {
        await browserSub.unsubscribe()
      }

      const matching = subscriptions.find((s) => s.endpoint === endpoint)
      if (matching) {
        await deletePushSubscription(matching.id)
      }
      setCurrentEndpoint(null)
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['push', 'subscriptions'] })
    },
    onError: (err) => {
      setActionError(err instanceof Error ? err.message : 'Failed to disable push notifications.')
    },
  })

  const updatePrefMutation = useMutation({
    mutationFn: async ({
      sub,
      key,
      nextValue,
    }: {
      sub: PushSubscriptionDto
      key: EventPrefMeta['key']
      nextValue: boolean
    }) => {
      return updatePushSubscriptionPreferences(sub.id, {
        deviceLabel: sub.deviceLabel,
        notifyWorkflowApproval:
          key === 'notifyWorkflowApproval' ? nextValue : sub.notifyWorkflowApproval,
        notifyWorkflowFailed:
          key === 'notifyWorkflowFailed' ? nextValue : sub.notifyWorkflowFailed,
        notifyHostOffline:
          key === 'notifyHostOffline' ? nextValue : sub.notifyHostOffline,
        notifyWorkflowCompleted:
          key === 'notifyWorkflowCompleted' ? nextValue : sub.notifyWorkflowCompleted,
        notifySecurityAlerts:
          key === 'notifySecurityAlerts' ? nextValue : (sub.notifySecurityAlerts ?? true),
      })
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['push', 'subscriptions'] })
    },
    onError: (err) => {
      setActionError(err instanceof Error ? err.message : 'Failed to update preferences.')
    },
  })

  const deleteDeviceMutation = useMutation({
    mutationFn: async (sub: PushSubscriptionDto) => {
      if (sub.endpoint === currentEndpoint && isPushSupported) {
        const reg = swRegistration || (await navigator.serviceWorker.getRegistration('/'))
        const browserSub = await reg?.pushManager.getSubscription()
        if (browserSub && browserSub.endpoint === sub.endpoint) {
          await browserSub.unsubscribe()
        }
        setCurrentEndpoint(null)
      }
      await deletePushSubscription(sub.id)
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['push', 'subscriptions'] })
    },
  })

  const handleSendTest = async (id: string) => {
    setTestingId(id)
    setActionError(null)
    try {
      const result = await sendTestPushNotification(id)
      setTestResults((prev) => ({ ...prev, [id]: result }))
      queryClient.invalidateQueries({ queryKey: ['push', 'subscriptions'] })
    } catch (err) {
      setActionError(err instanceof Error ? err.message : 'Failed to send test notification.')
    } finally {
      setTestingId(null)
    }
  }

  const handleCheckUpdates = async () => {
    setIsCheckingUpdates(true)
    setUpdateCheckStatus(null)
    try {
      const found = await checkForUpdates()
      setUpdateCheckStatus(
        found
          ? 'Update detected — use the Reload prompt to apply.'
          : 'You are running the latest version.'
      )
    } finally {
      setIsCheckingUpdates(false)
    }
  }

  const isIosBrowserNotStandalone = isIos && !isStandalone

  return (
    <div className="max-w-4xl mx-auto space-y-6">
      {/* Mobile App (PWA) Status Card */}
      <div className="p-5 sm:p-6 bg-zinc-900 border border-zinc-800 rounded-xl space-y-4">
        <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
          <div className="space-y-1">
            <h3 className="text-base font-semibold text-zinc-100 flex items-center gap-2">
              <Smartphone className="h-5 w-5 text-sky-400" />
              Mobile App (PWA)
            </h3>
            <p className="text-xs text-zinc-400">
              Install ControlPlane on your phone&apos;s home screen for full-screen access, app shortcuts, and lock-screen push alerts.
            </p>
          </div>
          <Badge variant={isStandalone ? 'success' : 'info'} dot>
            {isStandalone ? 'Standalone Installed' : 'Browser Mode'}
          </Badge>
        </div>

        <div className="flex flex-wrap items-center gap-3 pt-1">
          {!isStandalone && (
            <Button
              type="button"
              onClick={() => {
                if (canPromptInstall) {
                  void promptInstall()
                } else {
                  openInstallModal()
                }
              }}
              className="min-h-[44px] bg-sky-500 hover:bg-sky-400 text-zinc-950 font-semibold"
            >
              <Download className="h-4 w-4" />
              <span>Install ControlPlane</span>
            </Button>
          )}

          <Button
            type="button"
            variant="outline"
            onClick={() => void handleCheckUpdates()}
            isLoading={isCheckingUpdates}
            className="min-h-[44px]"
          >
            <RefreshCw className="h-4 w-4" />
            <span>Check for Updates</span>
          </Button>

          {updateCheckStatus && (
            <span className="text-xs text-zinc-400">{updateCheckStatus}</span>
          )}
        </div>
      </div>

      {/* Push Notifications Card */}
      <div className="p-5 sm:p-6 bg-zinc-900 border border-zinc-800 rounded-xl space-y-5">
        <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
          <div className="space-y-1">
            <h3 className="text-base font-semibold text-zinc-100 flex items-center gap-2">
              <Bell className="h-5 w-5 text-sky-400" />
              Push Notifications
            </h3>
            <p className="text-xs text-zinc-400">
              Receive real-time Web Push alerts for workflow reboot approvals, failures, and unexpected node disconnects.
            </p>
          </div>

          <Badge variant={activeDeviceSubscription ? 'success' : 'default'} dot>
            {activeDeviceSubscription ? 'Subscribed on Device' : 'Not Subscribed'}
          </Badge>
        </div>

        {isIosBrowserNotStandalone && (
          <div className="p-4 rounded-xl bg-sky-500/10 border border-sky-500/30 flex flex-col sm:flex-row sm:items-center justify-between gap-3">
            <div className="flex items-start gap-3">
              <Info className="h-5 w-5 text-sky-400 shrink-0 mt-0.5" />
              <div className="space-y-1 text-xs">
                <p className="font-semibold text-sky-200">Install to Home Screen to unlock iOS Push Alerts</p>
                <p className="text-zinc-300">
                  Apple Safari requires web apps to be added to the Home Screen (iOS 16.4+) before Web Push notifications can be enabled.
                </p>
              </div>
            </div>
            <Button
              type="button"
              size="sm"
              onClick={openInstallModal}
              className="min-h-[44px] bg-sky-500 hover:bg-sky-400 text-zinc-950 font-semibold shrink-0"
            >
              View iOS Steps
            </Button>
          </div>
        )}

        {!isIosBrowserNotStandalone && !isPushSupported && (
          <div className="p-4 rounded-xl bg-zinc-950/60 border border-zinc-800 flex items-start gap-3 text-xs text-zinc-400">
            <AlertTriangle className="h-4 w-4 text-amber-400 shrink-0 mt-0.5" />
            <span>
              This browser or connection context does not expose PushManager. Make sure ControlPlane is served over HTTPS (or localhost).
            </span>
          </div>
        )}

        {vapidInfo && !vapidInfo.enabled && (
          <div className="p-4 rounded-xl bg-amber-500/10 border border-amber-500/30 flex items-start gap-3 text-xs text-amber-300">
            <AlertTriangle className="h-4 w-4 text-amber-400 shrink-0 mt-0.5" />
            <span>Web Push notifications are currently disabled by server configuration (<code>Push:Enabled=false</code>).</span>
          </div>
        )}

        {permissionState === 'denied' && (
          <div className="p-4 rounded-xl bg-rose-500/10 border border-rose-500/30 flex items-start gap-3 text-xs text-rose-300">
            <BellOff className="h-4 w-4 text-rose-400 shrink-0 mt-0.5" />
            <span>
              Notification permission is blocked in your browser/OS settings. Allow notifications for this site in browser or device Settings, then reload.
            </span>
          </div>
        )}

        {actionError && (
          <div className="p-3 rounded-lg bg-rose-500/10 border border-rose-500/30 text-xs text-rose-300">
            {actionError}
          </div>
        )}

        {/* Primary Subscribe / Unsubscribe Action */}
        {isPushSupported && !isIosBrowserNotStandalone && vapidInfo?.enabled !== false && (
          <div className="flex flex-wrap items-center gap-3">
            {!activeDeviceSubscription ? (
              <Button
                type="button"
                onClick={() => subscribeMutation.mutate()}
                isLoading={subscribeMutation.isPending}
                className="min-h-[44px] bg-sky-500 hover:bg-sky-400 text-zinc-950 font-semibold"
              >
                <Bell className="h-4 w-4" />
                <span>Enable Push on This Device</span>
              </Button>
            ) : (
              <Button
                type="button"
                variant="outline"
                onClick={() => unsubscribeThisDeviceMutation.mutate()}
                isLoading={unsubscribeThisDeviceMutation.isPending}
                className="min-h-[44px]"
              >
                <BellOff className="h-4 w-4" />
                <span>Disable Push on This Device</span>
              </Button>
            )}
          </div>
        )}

        {/* Per-Device Event Preference Toggles */}
        {activeDeviceSubscription && (
          <div className="space-y-2 pt-2 border-t border-zinc-800">
            <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
              Event Preferences ({activeDeviceSubscription.deviceLabel})
            </h4>
            <div className="divide-y divide-zinc-800/80 rounded-xl bg-zinc-950/60 border border-zinc-800">
              {EVENT_PREFS.map((pref) => {
                // notifySecurityAlerts may be absent on subscriptions created
                // before the security audit engine shipped; default to enabled.
                const enabled = activeDeviceSubscription[pref.key] ?? true
                return (
                  <div
                    key={pref.key}
                    className="flex items-center justify-between gap-4 px-4 py-3 min-h-[56px]"
                  >
                    <div className="min-w-0">
                      <div className="text-xs font-medium text-zinc-100">{pref.label}</div>
                      <div className="text-[11px] text-zinc-400">{pref.description}</div>
                    </div>
                    <button
                      type="button"
                      role="switch"
                      aria-checked={enabled}
                      aria-label={pref.label}
                      disabled={updatePrefMutation.isPending}
                      onClick={() =>
                        updatePrefMutation.mutate({
                          sub: activeDeviceSubscription,
                          key: pref.key,
                          nextValue: !enabled,
                        })
                      }
                      className={`relative inline-flex h-7 w-12 min-w-[48px] min-h-[44px] items-center justify-center shrink-0 cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sky-500 rounded-lg`}
                    >
                      <span
                        className={`relative inline-flex h-6 w-11 items-center rounded-full transition-colors ${
                          enabled ? 'bg-sky-500' : 'bg-zinc-700'
                        }`}
                      >
                        <span
                          className={`inline-block h-4 w-4 transform rounded-full bg-white transition-transform ${
                            enabled ? 'translate-x-6' : 'translate-x-1'
                          }`}
                        />
                      </span>
                    </button>
                  </div>
                )
              })}
            </div>
          </div>
        )}

        {/* Subscribed Devices List */}
        <div className="space-y-3 pt-2 border-t border-zinc-800">
          <div className="flex items-center justify-between">
            <h4 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
              Registered Devices ({subscriptions.length})
            </h4>
          </div>

          {isLoadingSubs ? (
            <div className="text-xs text-zinc-500 py-3">Loading registered devices...</div>
          ) : subscriptions.length === 0 ? (
            <div className="p-4 rounded-xl bg-zinc-950/60 border border-dashed border-zinc-800 text-xs text-zinc-500">
              No devices registered for push notifications yet.
            </div>
          ) : (
            <div className="space-y-2.5">
              {subscriptions.map((sub) => {
                const isThisDevice = sub.endpoint === currentEndpoint
                const testResult = testResults[sub.id]
                return (
                  <div
                    key={sub.id}
                    className="p-3.5 rounded-xl bg-zinc-950/60 border border-zinc-800 flex flex-col sm:flex-row sm:items-center justify-between gap-3"
                  >
                    <div className="min-w-0 space-y-1">
                      <div className="flex items-center gap-2 flex-wrap">
                        <span className="text-xs font-semibold text-zinc-100">{sub.deviceLabel}</span>
                        {isThisDevice && (
                          <Badge variant="info" className="text-[10px] py-0 px-2">
                            This Device
                          </Badge>
                        )}
                        {sub.failureCount > 0 && (
                          <Badge variant="warning" className="text-[10px] py-0 px-2">
                            {sub.failureCount} failures
                          </Badge>
                        )}
                      </div>
                      <p className="text-[11px] text-zinc-500 truncate font-mono">
                        {sub.lastUsedAt
                          ? `Last notified ${new Date(sub.lastUsedAt).toLocaleString()}`
                          : `Registered ${new Date(sub.createdAt).toLocaleDateString()}`}
                      </p>
                      {testResult && (
                        <p
                          className={`text-[11px] flex items-center gap-1 ${
                            testResult.delivered ? 'text-emerald-400' : 'text-rose-400'
                          }`}
                        >
                          <CheckCircle2 className="h-3 w-3 shrink-0" />
                          <span>{testResult.message}</span>
                        </p>
                      )}
                    </div>

                    <div className="flex items-center gap-2 shrink-0">
                      <Button
                        type="button"
                        variant="secondary"
                        size="sm"
                        isLoading={testingId === sub.id}
                        onClick={() => void handleSendTest(sub.id)}
                        className="min-h-[44px] sm:min-h-[34px]"
                      >
                        <Send className="h-3.5 w-3.5" />
                        <span>Send Test</span>
                      </Button>
                      <Button
                        type="button"
                        variant="ghost"
                        size="icon"
                        aria-label={`Remove ${sub.deviceLabel}`}
                        disabled={deleteDeviceMutation.isPending}
                        onClick={() => deleteDeviceMutation.mutate(sub)}
                        className="min-h-[44px] min-w-[44px] sm:min-h-[34px] sm:min-w-[34px] text-zinc-400 hover:text-rose-400"
                      >
                        <Trash2 className="h-4 w-4" />
                      </Button>
                    </div>
                  </div>
                )
              })}
            </div>
          )}
        </div>
      </div>
    </div>
  )
}
