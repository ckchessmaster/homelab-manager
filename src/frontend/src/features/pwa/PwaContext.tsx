import {
  createContext,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from 'react'

export interface BeforeInstallPromptEvent extends Event {
  readonly platforms: string[]
  readonly userChoice: Promise<{
    outcome: 'accepted' | 'dismissed'
    platform: string
  }>
  prompt(): Promise<void>
}

export interface PwaContextValue {
  isOnline: boolean
  isStandalone: boolean
  isIos: boolean
  canPromptInstall: boolean
  promptInstall: () => Promise<boolean>
  updateAvailable: boolean
  applyUpdate: () => void
  dismissUpdate: () => void
  checkForUpdates: () => Promise<boolean>
  swRegistration: ServiceWorkerRegistration | null
  installModalOpen: boolean
  openInstallModal: () => void
  closeInstallModal: () => void
  subscribeNavigate: (listener: (url: string) => void) => () => void
}

export const PwaContext = createContext<PwaContextValue | null>(null)

export function detectStandalone(): boolean {
  if (typeof window === 'undefined') return false
  const mq =
    typeof window.matchMedia === 'function'
      ? window.matchMedia('(display-mode: standalone)').matches
      : false
  const nav = window.navigator as Navigator & { standalone?: boolean }
  return mq || Boolean(nav.standalone)
}

export function detectIos(): boolean {
  if (typeof navigator === 'undefined') return false
  const ua = navigator.userAgent || ''
  const isAppleMobile = /iPhone|iPad|iPod/i.test(ua)
  const isIpadOs =
    navigator.platform === 'MacIntel' &&
    typeof navigator.maxTouchPoints === 'number' &&
    navigator.maxTouchPoints > 1
  return isAppleMobile || isIpadOs
}

export function PwaProvider({ children }: { children: ReactNode }) {
  const [isOnline, setIsOnline] = useState<boolean>(() =>
    typeof navigator !== 'undefined' ? navigator.onLine : true
  )
  const [isStandalone, setIsStandalone] = useState<boolean>(() => detectStandalone())
  const [isIos] = useState<boolean>(() => detectIos())
  const [deferredPrompt, setDeferredPrompt] = useState<BeforeInstallPromptEvent | null>(null)
  const [updateAvailable, setUpdateAvailable] = useState(false)
  const [waitingWorker, setWaitingWorker] = useState<ServiceWorker | null>(null)
  const [swRegistration, setSwRegistration] = useState<ServiceWorkerRegistration | null>(null)
  const [installModalOpen, setInstallModalOpen] = useState(false)

  const navigateListenersRef = useRef<Set<(url: string) => void>>(new Set())
  const refreshingRef = useRef(false)

  const subscribeNavigate = useCallback((listener: (url: string) => void) => {
    navigateListenersRef.current.add(listener)
    return () => {
      navigateListenersRef.current.delete(listener)
    }
  }, [])

  // Online / Offline listeners
  useEffect(() => {
    const handleOnline = () => setIsOnline(true)
    const handleOffline = () => setIsOnline(false)

    window.addEventListener('online', handleOnline)
    window.addEventListener('offline', handleOffline)
    return () => {
      window.removeEventListener('online', handleOnline)
      window.removeEventListener('offline', handleOffline)
    }
  }, [])

  // Display mode listener
  useEffect(() => {
    if (typeof window.matchMedia !== 'function') return
    const mediaQuery = window.matchMedia('(display-mode: standalone)')
    const handleChange = () => setIsStandalone(detectStandalone())

    if (typeof mediaQuery.addEventListener === 'function') {
      mediaQuery.addEventListener('change', handleChange)
      return () => mediaQuery.removeEventListener('change', handleChange)
    }
    return undefined
  }, [])

  // Install prompt & appinstalled listeners
  useEffect(() => {
    const handleBeforeInstallPrompt = (event: Event) => {
      event.preventDefault()
      setDeferredPrompt(event as BeforeInstallPromptEvent)
    }

    const handleAppInstalled = () => {
      setDeferredPrompt(null)
      setInstallModalOpen(false)
      setIsStandalone(true)
    }

    window.addEventListener('beforeinstallprompt', handleBeforeInstallPrompt)
    window.addEventListener('appinstalled', handleAppInstalled)
    return () => {
      window.removeEventListener('beforeinstallprompt', handleBeforeInstallPrompt)
      window.removeEventListener('appinstalled', handleAppInstalled)
    }
  }, [])

  // Service Worker registration, update lifecycle, and CP_NAVIGATE messages
  useEffect(() => {
    if (typeof navigator === 'undefined' || !('serviceWorker' in navigator)) {
      return
    }

    let isMounted = true
    let registrationRef: ServiceWorkerRegistration | null = null

    const handleControllerChange = () => {
      if (refreshingRef.current) return
      refreshingRef.current = true
      window.location.reload()
    }

    const handleSwMessage = (event: MessageEvent) => {
      const data = event.data as { type?: string; url?: string } | undefined
      if (data?.type === 'CP_NAVIGATE' && data.url) {
        for (const listener of navigateListenersRef.current) {
          listener(data.url)
        }
      }
    }

    navigator.serviceWorker.addEventListener('controllerchange', handleControllerChange)
    navigator.serviceWorker.addEventListener('message', handleSwMessage)

    const registerSw = async () => {
      try {
        const reg = await navigator.serviceWorker.register('/sw.js', { scope: '/' })
        if (!isMounted) return
        registrationRef = reg
        setSwRegistration(reg)

        if (reg.waiting && navigator.serviceWorker.controller) {
          setWaitingWorker(reg.waiting)
          setUpdateAvailable(true)
        }

        reg.addEventListener('updatefound', () => {
          const installing = reg.installing
          if (!installing) return
          installing.addEventListener('statechange', () => {
            if (installing.state === 'installed' && navigator.serviceWorker.controller) {
              setWaitingWorker(reg.waiting || installing)
              setUpdateAvailable(true)
            }
          })
        })
      } catch (err) {
        console.warn('[ControlPlane PWA] Service Worker registration failed:', err)
      }
    }

    void registerSw()

    return () => {
      isMounted = false
      navigator.serviceWorker.removeEventListener('controllerchange', handleControllerChange)
      navigator.serviceWorker.removeEventListener('message', handleSwMessage)
      void registrationRef
    }
  }, [])

  const promptInstall = useCallback(async (): Promise<boolean> => {
    if (!deferredPrompt) {
      setInstallModalOpen(true)
      return false
    }

    try {
      await deferredPrompt.prompt()
      const choice = await deferredPrompt.userChoice
      setDeferredPrompt(null)
      if (choice.outcome === 'accepted') {
        setInstallModalOpen(false)
        return true
      }
    } catch (err) {
      console.warn('[ControlPlane PWA] Install prompt failed:', err)
    }
    return false
  }, [deferredPrompt])

  const applyUpdate = useCallback(() => {
    const target = waitingWorker || swRegistration?.waiting
    if (target) {
      target.postMessage({ type: 'SKIP_WAITING' })
    } else {
      window.location.reload()
    }
  }, [waitingWorker, swRegistration])

  const dismissUpdate = useCallback(() => {
    setUpdateAvailable(false)
  }, [])

  const checkForUpdates = useCallback(async (): Promise<boolean> => {
    if (!swRegistration) return false
    try {
      await swRegistration.update()
      if (swRegistration.waiting) {
        setWaitingWorker(swRegistration.waiting)
        setUpdateAvailable(true)
        return true
      }
      return Boolean(swRegistration.installing)
    } catch {
      return false
    }
  }, [swRegistration])

  const openInstallModal = useCallback(() => setInstallModalOpen(true), [])
  const closeInstallModal = useCallback(() => setInstallModalOpen(false), [])

  const value = useMemo<PwaContextValue>(
    () => ({
      isOnline,
      isStandalone,
      isIos,
      canPromptInstall: Boolean(deferredPrompt),
      promptInstall,
      updateAvailable,
      applyUpdate,
      dismissUpdate,
      checkForUpdates,
      swRegistration,
      installModalOpen,
      openInstallModal,
      closeInstallModal,
      subscribeNavigate,
    }),
    [
      isOnline,
      isStandalone,
      isIos,
      deferredPrompt,
      promptInstall,
      updateAvailable,
      applyUpdate,
      dismissUpdate,
      checkForUpdates,
      swRegistration,
      installModalOpen,
      openInstallModal,
      closeInstallModal,
      subscribeNavigate,
    ]
  )

  return <PwaContext.Provider value={value}>{children}</PwaContext.Provider>
}
