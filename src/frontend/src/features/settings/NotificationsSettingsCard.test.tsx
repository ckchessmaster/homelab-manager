import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { NotificationsSettingsCard } from './NotificationsSettingsCard'
import { PwaProvider } from '../pwa/PwaContext'
import * as pushApi from '../../api/push'

vi.mock('../../api/push', () => ({
  fetchVapidPublicKey: vi.fn(),
  listPushSubscriptions: vi.fn(),
  upsertPushSubscription: vi.fn(),
  updatePushSubscriptionPreferences: vi.fn(),
  deletePushSubscription: vi.fn(),
  sendTestPushNotification: vi.fn(),
}))

function renderCard() {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  })
  return render(
    <QueryClientProvider client={qc}>
      <PwaProvider>
        <NotificationsSettingsCard />
      </PwaProvider>
    </QueryClientProvider>
  )
}

describe('NotificationsSettingsCard', () => {
  const originalUserAgent = navigator.userAgent
  const originalMatchMedia = window.matchMedia
  const originalNotification = window.Notification
  const originalPushManager = (window as { PushManager?: unknown }).PushManager

  beforeEach(() => {
    vi.mocked(pushApi.fetchVapidPublicKey).mockResolvedValue({
      enabled: true,
      publicKey: 'BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4',
    })
    vi.mocked(pushApi.listPushSubscriptions).mockResolvedValue([])
  })

  afterEach(() => {
    Object.defineProperty(navigator, 'userAgent', { value: originalUserAgent, configurable: true })
    window.matchMedia = originalMatchMedia
    if (originalNotification) {
      Object.defineProperty(window, 'Notification', { value: originalNotification, configurable: true })
    }
    if (originalPushManager) {
      Object.defineProperty(window, 'PushManager', { value: originalPushManager, configurable: true })
    }
    vi.clearAllMocks()
  })

  it('shows iOS Home Screen installation notice when in iOS Safari browser mode', async () => {
    Object.defineProperty(navigator, 'userAgent', {
      value: 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X)',
      configurable: true,
    })
    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: false,
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }))

    renderCard()

    expect(await screen.findByText(/Install to Home Screen to unlock iOS Push Alerts/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'View iOS Steps' })).toBeInTheDocument()
  })

  it('subscribes current device, toggles preferences, and sends test notification', async () => {
    const endpoint = 'https://fcm.googleapis.com/fcm/send/sub-123'
    const fakeBrowserSub = {
      endpoint,
      toJSON: () => ({
        endpoint,
        keys: {
          p256dh: 'BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4',
          auth: 'BTBZMqHH6r4Tts7J_aSIgg',
        },
      }),
      getKey: vi.fn(),
      unsubscribe: vi.fn().mockResolvedValue(true),
    }

    let currentBrowserSub: typeof fakeBrowserSub | null = null
    const fakeRegistration = {
      waiting: null,
      installing: null,
      addEventListener: vi.fn(),
      update: vi.fn().mockResolvedValue(undefined),
      pushManager: {
        getSubscription: vi.fn().mockImplementation(async () => currentBrowserSub),
        subscribe: vi.fn().mockImplementation(async () => {
          currentBrowserSub = fakeBrowserSub
          return fakeBrowserSub
        }),
      },
    }

    Object.defineProperty(window, 'Notification', {
      configurable: true,
      value: {
        permission: 'default',
        requestPermission: vi.fn().mockResolvedValue('granted'),
      },
    })
    Object.defineProperty(window, 'PushManager', {
      configurable: true,
      value: function PushManager() {},
    })
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {
        controller: null,
        register: vi.fn().mockResolvedValue(fakeRegistration),
        getRegistration: vi.fn().mockResolvedValue(fakeRegistration),
        ready: Promise.resolve(fakeRegistration),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      },
    })

    const savedDto: pushApi.PushSubscriptionDto = {
      id: 'sub-guid-1',
      userId: 'api-key-admin',
      userName: 'API Key Admin',
      deviceLabel: 'Linux (Chrome)',
      endpoint,
      notifyWorkflowApproval: true,
      notifyWorkflowFailed: true,
      notifyHostOffline: true,
      notifyWorkflowCompleted: false,
      notifySecurityAlerts: true,
      createdAt: '2026-12-04T00:00:00Z',
      lastUsedAt: null,
      failureCount: 0,
    }

    vi.mocked(pushApi.upsertPushSubscription).mockImplementation(async () => {
      vi.mocked(pushApi.listPushSubscriptions).mockResolvedValue([savedDto])
      return savedDto
    })
    vi.mocked(pushApi.updatePushSubscriptionPreferences).mockResolvedValue({
      ...savedDto,
      notifyWorkflowCompleted: true,
    })
    vi.mocked(pushApi.sendTestPushNotification).mockResolvedValue({
      delivered: true,
      statusCode: 201,
      message: 'Test notification delivered to push service.',
    })

    renderCard()

    const enableBtn = await screen.findByRole('button', { name: /Enable Push on This Device/i })
    fireEvent.click(enableBtn)

    await waitFor(() => {
      expect(pushApi.upsertPushSubscription).toHaveBeenCalledTimes(1)
    })

    const completedSwitch = await screen.findByRole('switch', { name: /Workflow Completions/i })
    fireEvent.click(completedSwitch)

    await waitFor(() => {
      expect(pushApi.updatePushSubscriptionPreferences).toHaveBeenCalledWith(
        'sub-guid-1',
        expect.objectContaining({ notifyWorkflowCompleted: true })
      )
    })

    const securitySwitch = await screen.findByRole('switch', {
      name: /Critical Security Findings/i,
    })
    fireEvent.click(securitySwitch)

    await waitFor(() => {
      expect(pushApi.updatePushSubscriptionPreferences).toHaveBeenCalledWith(
        'sub-guid-1',
        expect.objectContaining({ notifySecurityAlerts: false })
      )
    })

    const sendTestBtn = screen.getByRole('button', { name: /Send Test/i })
    fireEvent.click(sendTestBtn)

    expect(await screen.findByText('Test notification delivered to push service.')).toBeInTheDocument()
  })
})
