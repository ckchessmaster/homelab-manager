import { act, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { PwaProvider } from './PwaContext'
import { usePwa } from './usePwa'
import { OfflineBanner } from './OfflineBanner'
import { PwaUpdateToast } from './PwaUpdateToast'

function PwaProbe() {
  const { isOnline, isStandalone, isIos, canPromptInstall, promptInstall } = usePwa()
  return (
    <div>
      <span data-testid="online">{String(isOnline)}</span>
      <span data-testid="standalone">{String(isStandalone)}</span>
      <span data-testid="ios">{String(isIos)}</span>
      <span data-testid="can-install">{String(canPromptInstall)}</span>
      <button type="button" onClick={() => void promptInstall()}>
        Trigger Install
      </button>
    </div>
  )
}

describe('PwaProvider & usePwa', () => {
  const originalMatchMedia = window.matchMedia
  const originalUserAgent = navigator.userAgent

  afterEach(() => {
    window.matchMedia = originalMatchMedia
    Object.defineProperty(navigator, 'userAgent', { value: originalUserAgent, configurable: true })
    Object.defineProperty(navigator, 'onLine', { value: true, configurable: true })
    vi.restoreAllMocks()
  })

  it('detects standalone display mode and iOS user agent', () => {
    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: query === '(display-mode: standalone)',
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }))
    Object.defineProperty(navigator, 'userAgent', {
      value: 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X)',
      configurable: true,
    })

    render(
      <PwaProvider>
        <PwaProbe />
      </PwaProvider>
    )

    expect(screen.getByTestId('standalone')).toHaveTextContent('true')
    expect(screen.getByTestId('ios')).toHaveTextContent('true')
  })

  it('captures beforeinstallprompt and triggers promptInstall', async () => {
    render(
      <PwaProvider>
        <PwaProbe />
      </PwaProvider>
    )

    expect(screen.getByTestId('can-install')).toHaveTextContent('false')

    const promptMock = vi.fn().mockResolvedValue(undefined)
    const event = new Event('beforeinstallprompt') as Event & {
      prompt: () => Promise<void>
      userChoice: Promise<{ outcome: 'accepted' | 'dismissed'; platform: string }>
    }
    event.prompt = promptMock
    event.userChoice = Promise.resolve({ outcome: 'accepted', platform: 'android' })

    act(() => {
      window.dispatchEvent(event)
    })

    expect(screen.getByTestId('can-install')).toHaveTextContent('true')

    await act(async () => {
      screen.getByRole('button', { name: 'Trigger Install' }).click()
    })

    expect(promptMock).toHaveBeenCalledTimes(1)
  })

  it('toggles OfflineBanner on offline and online window events', () => {
    render(
      <PwaProvider>
        <OfflineBanner />
      </PwaProvider>
    )

    expect(screen.queryByText(/Offline — ControlPlane API unreachable/i)).not.toBeInTheDocument()

    act(() => {
      window.dispatchEvent(new Event('offline'))
    })

    expect(screen.getByText(/Offline — ControlPlane API unreachable/i)).toBeInTheDocument()

    act(() => {
      window.dispatchEvent(new Event('online'))
    })

    expect(screen.queryByText(/Offline — ControlPlane API unreachable/i)).not.toBeInTheDocument()
  })

  it('renders PwaUpdateToast when waiting service worker exists and posts SKIP_WAITING on reload', async () => {
    const postMessageMock = vi.fn()
    const fakeRegistration = {
      waiting: { postMessage: postMessageMock },
      installing: null,
      addEventListener: vi.fn(),
      update: vi.fn().mockResolvedValue(undefined),
    }

    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {
        controller: {},
        register: vi.fn().mockResolvedValue(fakeRegistration),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      },
    })

    render(
      <PwaProvider>
        <PwaUpdateToast />
      </PwaProvider>
    )

    await waitFor(() => {
      expect(screen.getByText('New version available')).toBeInTheDocument()
    })

    screen.getByRole('button', { name: 'Reload' }).click()
    expect(postMessageMock).toHaveBeenCalledWith({ type: 'SKIP_WAITING' })
  })
})
